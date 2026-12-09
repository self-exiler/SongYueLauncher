using AiDiagnostics.Runtime;
using ComfyUiRocmLauncher.Core.Models;

namespace ComfyUiRocmLauncher.Core.Services;

/// <summary>
/// Python 虚拟环境创建（SRS FR-8.3）：uv venv --python 3.12（版本钉死），随后补装 setuptools / wheel / mpmath。
/// 全程经 TaskRunner；输出流式回 GUI。
/// </summary>
public static class VenvService
{
    internal const string UpdatedEnvironmentsDirectory = ".songyue-envs";

    /// <summary>venv 内 python.exe 路径。</summary>
    public static string VenvPython(string comfyUiDir) =>
        PythonIn(Path.Combine(comfyUiDir, ".venv"));

    internal static string PythonIn(string venvDir) => Path.Combine(venvDir, "Scripts", "python.exe");

    public static bool IsVenvPython(string? pythonExe) =>
        File.Exists(pythonExe) && Path.IsPathFullyQualified(pythonExe!) &&
        string.Equals(Path.GetFileName(pythonExe), "python.exe", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Path.GetFileName(Path.GetDirectoryName(pythonExe)), "Scripts", StringComparison.OrdinalIgnoreCase) &&
        File.Exists(Path.Combine(LaunchEnvBuilder.VenvDirFrom(pythonExe!), "pyvenv.cfg"));

    public static bool IsProjectPython(string comfyUiDir, string pythonExe) => !string.IsNullOrEmpty(comfyUiDir) &&
        (string.Equals(VenvPython(comfyUiDir), pythonExe, StringComparison.OrdinalIgnoreCase) ||
         pythonExe.StartsWith(Path.Combine(comfyUiDir, UpdatedEnvironmentsDirectory) + Path.DirectorySeparatorChar,
             StringComparison.OrdinalIgnoreCase));

    internal static void UseInterpreter(AppConfig config, string python)
    {
        config.CustomEnvVars = RebaseRocmPaths(config, python);
        config.PythonExe = python;
    }

    internal static Dictionary<string, string> RebaseRocmPaths(AppConfig config, string python)
    {
        var env = AppConfig.NormalizeEnvVars(config.CustomEnvVars);
        var previous = LaunchEnvBuilder.VenvDirFrom(config.PythonExe);
        if (previous.Length == 0) return env;
        var current = LaunchEnvBuilder.VenvDirFrom(python);
        foreach (var key in new[] { "MIOPEN_SYSTEM_DB_PATH", "ROCBLAS_TENSILE_DB_PATH", "ROCBLAS_TENSILE_LIBPATH" })
        {
            if (env.TryGetValue(key, out var path) &&
                path.StartsWith(previous + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                env[key] = current + path[previous.Length..];
        }
        return env;
    }

    public static async Task<bool> CreateAsync(TaskRunner runner, AppConfig config, Action<string>? onOutput = null)
    {
        var uv = ToolLocator.ResolveUv(config);
        if (string.IsNullOrWhiteSpace(config.ComfyUiDir))
        {
            onOutput?.Invoke("[错误] 未设置 ComfyUI 目录（主页）");
            return false;
        }

        var dir = Path.GetFullPath(config.ComfyUiDir);
        var python = VenvPython(dir);
        if (IsVenvPython(python))
        {
            UseInterpreter(config, python);
            onOutput?.Invoke($"√ 复用现有 venv：{python}");
            return true;
        }
        if (Directory.Exists(LaunchEnvBuilder.VenvDirFrom(python)))
        {
            onOutput?.Invoke("[错误] 已有 .venv 目录但未找到可用解释器，不会覆盖已有文件");
            return false;
        }

        onOutput?.Invoke("[1/2] uv venv --python 3.12 …");
        var code = await runner.Run(uv, $"venv --python 3.12 {CommandLine.Quote(Path.Combine(dir, ".venv"))}", dir, onOutput)
            .ConfigureAwait(false);
        if (code != 0)
        {
            onOutput?.Invoke($"[错误] 创建 venv 失败（退出码 {code}）");
            return false;
        }

        if (!File.Exists(python))
        {
            onOutput?.Invoke("[错误] uv 返回成功，但未找到 venv 解释器，未继续安装构建工具链");
            return false;
        }
        // venv 一旦创建成功就回填，即使后续命令取消或抛错也不会丢掉已存在的解释器。
        UseInterpreter(config, python);
        onOutput?.Invoke("[2/2] 补装构建工具链 setuptools / wheel / mpmath …");
        var arg = $"pip install setuptools wheel mpmath --python {CommandLine.Quote(python)}";
        if (!string.IsNullOrEmpty(config.EnvUpdate.PypiMirror))
            arg += " " + MirrorPolicy.PypiIndexArg(config.EnvUpdate.PypiMirror).TrimEnd();
        code = await runner.Run(uv, arg, dir, onOutput).ConfigureAwait(false);

        if (code == 0)
        {
            onOutput?.Invoke($"√ venv 就绪：{python}");
        }
        else
        {
            onOutput?.Invoke($"[警告] 构建工具链安装失败（退出码 {code}），venv 已创建；解释器已写入配置，可稍后重试");
        }
        return File.Exists(python);
    }
}
