using AiDiagnostics.Runtime;
using ComfyUiRocmLauncher.Core.Models;

namespace ComfyUiRocmLauncher.Core.Services;

/// <summary>用目标 venv 的 PyTorch 枚举 ROCm 设备，或执行更新后的 SDK 和 GPU 验收。</summary>
public static class RocmRuntimeService
{
    private static readonly Lazy<string> Probe = new(() =>
    {
        using var stream = typeof(RocmRuntimeService).Assembly.GetManifestResourceStream(
            "ComfyUiRocmLauncher.Core.Resources.rocm-probe.py")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    public static Task<int> ListDevicesAsync(TaskRunner runner, AppConfig config, Action<string>? onOutput = null) =>
        RunAsync(runner, config, string.Empty, onOutput);

    internal static Task<int> VerifyAsync(TaskRunner runner, AppConfig config, ArchInfo arch, Action<string>? onOutput) =>
        RunAsync(runner, config, $" {CommandLine.Quote(arch.Arch!)} {(arch.IsLegacy ? "legacy" : "multiarch")}", onOutput);

    private static Task<int> RunAsync(TaskRunner runner, AppConfig config, string args, Action<string>? onOutput)
    {
        // 尊重用户的 GPU 可见性环境变量；-I 禁止用户站点和 PYTHONPATH 污染验证。
        var env = LaunchEnvBuilder.Build(config, null, out _);
        return runner.Run(config.PythonExe, $"-I -B -u -X utf8 -c {CommandLine.Quote(Probe.Value)}{args}",
            PathHelpers.ExistingDirOrCurrent(config.ComfyUiDir), onOutput, env);
    }
}
