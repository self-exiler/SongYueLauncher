using System.Diagnostics;
using AiDiagnostics.Runtime;
using ComfyUiRocmLauncher.Core.Models;

namespace ComfyUiRocmLauncher.Core.Services;

/// <summary>
/// 外部终端集成：在 Windows Terminal 中打开 ComfyUI 工作目录并激活所选虚拟环境。
/// 用 cmd + activate.bat（PowerShell 执行策略可能拦截 Activate.ps1）。
/// </summary>
public static class TerminalService
{
    public static bool OpenVenvTerminal(AppConfig config, Action<string>? onOutput = null)
    {
        var wt = ToolLocator.FindWindowsTerminal();
        if (wt is null)
        {
            onOutput?.Invoke("[错误] 未找到 Windows Terminal（wt.exe），请从 Microsoft Store 安装后重试");
            return false;
        }
        if (!VenvService.IsVenvPython(config.PythonExe))
        {
            onOutput?.Invoke("[错误] 尚未创建 .venv，请先创建虚拟环境");
            return false;
        }

        var activate = Path.Combine(Path.GetDirectoryName(config.PythonExe)!, "activate.bat");
        if (!File.Exists(activate))
        {
            onOutput?.Invoke($"[错误] 未找到激活脚本：{activate}");
            return false;
        }

        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = wt,
                Arguments = $"-d {CommandLine.Quote(config.ComfyUiDir)} cmd /k call {CommandLine.Quote(activate)}",
                UseShellExecute = false,
            }) ?? throw new InvalidOperationException("Windows Terminal 未能创建进程。");
            return true;
        }
        catch (Exception ex)
        {
            onOutput?.Invoke($"[错误] 启动 Windows Terminal 失败：{ex.Message}");
            return false;
        }
    }
}
