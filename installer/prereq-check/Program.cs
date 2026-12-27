using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Microsoft.Win32;

namespace PrereqCheck
{
    /// <summary>
    /// 安装前置环境检测器：判断目标机是否已安装 .NET 桌面运行时与 Windows App Runtime。
    ///
    /// 【为什么需要这个独立工具，而不是直接写 Bundle.wxs 的搜索元素】
    ///
    /// 1. Windows App Runtime 没有 Burn 原生可用的检测锚点（真机实测）：
    ///    MSIX 框架包把版本号嵌在注册表键名里，例如
    ///      Microsoft.WindowsAppRuntime.1.8_8000.994.2142.0_x64__8wekyb3d8bbwe
    ///    而 util:RegistrySearch 的 Key 不支持通配符，util:DirectorySearch 的 Path 同样不支持，
    ///    因此无法用 Bundle 搜索命中「任意 1.8 x64 版本」。
    ///    C:\Program Files\WindowsApps 目录枚举被 ACL 拒绝，也不可用。
    ///
    /// 2. netfx:DotNetCoreSearch 存在假阴性（真机实测）：
    ///    它读 HKLM\SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App，
    ///    但该键在部分机器上整个不存在（运行时目录却真实存在）。
    ///    实测机：已装 10.0.8 / 8.0.0 / 5.0.17，sharedfx 键缺失，只有 sharedhost。
    ///    只信注册表会把「已装用户」拦在门外，因此这里做了目录兜底。
    ///
    /// 【退出码契约】（Bundle 以 Vital="yes" 挂载，非 0 即中止安装）
    ///   0 = 环境齐备，继续安装
    ///   1 = 缺少 .NET 桌面运行时
    ///   2 = 缺少 Windows App Runtime
    ///   3 = 两者都缺
    ///   4 = 参数错误
    ///
    /// 【设计原则】只检测、不安装。缺失时弹窗给出官方下载地址，由用户自行下载安装后重跑安装包。
    /// </summary>
    internal static class Program
    {
        // 默认要求：与 ComfyUiRocmLauncher.GUI.csproj 的 TargetFramework net10.0-windows 保持一致。
        // 升级目标框架时同步改这里，或由 build.ps1 通过参数注入。
        private const int DefaultDotNetMajor = 10;
        private const string DefaultWarMinor = "1.8";

        // 官方下载页。刻意用「下载页」而非钉死某个补丁版的直链：
        // 引导安装由用户自己完成，页面永远指向当前可用版本，不会因微软轮换而失效。
        // .NET 的页面按 major 拼装，因此升级目标框架后地址会自动跟着变。
        private static string DotNetDownloadUrl(int major) =>
            "https://dotnet.microsoft.com/download/dotnet/" + major + ".0";

        private const string WarDownloadUrl = "https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads";

        // .NET 运行时安装根目录（x64）。目录兜底用。
        private const string DotNetSharedRoot = @"C:\Program Files\dotnet\shared\Microsoft.WindowsDesktop.App";

        // 64 位注册表视图：32 位进程默认会被重定向到 WOW6432Node，读不到 x64 运行时记录。
        private static readonly RegistryView View64 = RegistryView.Registry64;

        [STAThread]
        private static int Main(string[] args)
        {
            int dotNetMajor = DefaultDotNetMajor;
            string warMinor = DefaultWarMinor;
            bool noUi = false;

            try
            {
                for (int i = 0; i < args.Length; i++)
                {
                    switch (args[i])
                    {
                        case "--dotnet-major":
                            dotNetMajor = int.Parse(args[++i]);
                            break;
                        case "--war-minor":
                            warMinor = args[++i];
                            break;
                        case "--no-ui":
                            noUi = true;
                            break;
                        default:
                            Console.Error.WriteLine("未知参数：" + args[i]);
                            return 4;
                    }
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("参数解析失败：" + ex.Message);
                return 4;
            }

            bool dotNetOk = HasDotNetDesktopRuntime(dotNetMajor);
            bool warOk = HasWindowsAppRuntime(warMinor);

            int code = 0;
            if (!dotNetOk) code |= 1;
            if (!warOk) code |= 2;

            var report = new StringBuilder();
            report.AppendLine(dotNetOk
                ? "[OK] 已安装 .NET 桌面运行时 " + dotNetMajor + ".x"
                : "[缺失] .NET 桌面运行时 " + dotNetMajor + ".x  →  " + DotNetDownloadUrl(dotNetMajor));
            report.AppendLine(warOk
                ? "[OK] 已安装 Windows App Runtime " + warMinor + " (x64)"
                : "[缺失] Windows App Runtime " + warMinor + " (x64)  →  " + WarDownloadUrl);

            Console.Write(report.ToString());

            if (code == 0) return 0;

            if (!noUi)
            {
                ShowMissingDialog(dotNetOk, warOk, dotNetMajor, warMinor);
            }

            return code;
        }

        /// <summary>
        /// 检测 .NET 桌面运行时：注册表优先，目录兜底。
        /// 任一路径命中即视为已安装 —— 宁可放过（应用启动时 apphost 仍会弹官方引导），
        /// 也不要把已装用户拦在门外。
        /// </summary>
        private static bool HasDotNetDesktopRuntime(int requiredMajor)
        {
            // 路径一：注册表（.NET 官方安装器写入，值名即版本号）
            try
            {
                using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, View64))
                using (var key = baseKey.OpenSubKey(
                    @"SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App"))
                {
                    if (key != null)
                    {
                        foreach (var name in key.GetValueNames())
                        {
                            if (TryParseMajor(name, out int major) && major >= requiredMajor)
                            {
                                return true;
                            }
                        }
                    }
                }
            }
            catch (Exception)
            {
                // 注册表读取失败不应导致误判为缺失，继续走目录兜底
            }

            // 路径二：运行时目录（覆盖「运行时已装但注册表记录缺失」的环境）
            try
            {
                if (Directory.Exists(DotNetSharedRoot))
                {
                    foreach (var dir in Directory.GetDirectories(DotNetSharedRoot))
                    {
                        if (TryParseMajor(Path.GetFileName(dir), out int major) && major >= requiredMajor)
                        {
                            return true;
                        }
                    }
                }
            }
            catch (Exception)
            {
                // 目录不可读时按缺失处理
            }

            return false;
        }

        /// <summary>
        /// 检测 Windows App Runtime 框架包。
        /// 枚举 MSIX 包注册键名，匹配「指定 minor + x64 架构」的框架包。
        /// 只要求存在任意补丁版本：同一 minor 下 Bootstrap 会自动选用最新可用版本。
        /// </summary>
        private static bool HasWindowsAppRuntime(string requiredMinor)
        {
            // 键名形如 Microsoft.WindowsAppRuntime.1.8_8000.994.2142.0_x64__8wekyb3d8bbwe
            var pattern = new Regex(
                @"^Microsoft\.WindowsAppRuntime\." + Regex.Escape(requiredMinor) + @"_.*_x64__8wekyb3d8bbwe$",
                RegexOptions.IgnoreCase);

            // 两个候选位置都查：PackageRepository 是包仓库主记录，
            // AppxAllUserStore\Applications 是按用户注册的记录，不同机器上覆盖情况不同。
            var candidates = new[]
            {
                @"SOFTWARE\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\PackageRepository\Packages",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Appx\AppxAllUserStore\Applications",
            };

            foreach (var path in candidates)
            {
                try
                {
                    using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, View64))
                    using (var key = baseKey.OpenSubKey(path))
                    {
                        if (key == null) continue;

                        foreach (var name in key.GetSubKeyNames())
                        {
                            if (pattern.IsMatch(name)) return true;
                        }
                    }
                }
                catch (Exception)
                {
                    // 单个位置读不到就试下一个
                }
            }

            return false;
        }

        private static bool TryParseMajor(string versionText, out int major)
        {
            major = 0;
            if (string.IsNullOrWhiteSpace(versionText)) return false;

            var parts = versionText.Split('.');
            return parts.Length > 0 && int.TryParse(parts[0], out major);
        }

        private static void ShowMissingDialog(bool dotNetOk, bool warOk, int dotNetMajor, string warMinor)
        {
            var message = new StringBuilder();
            message.AppendLine("安装无法继续：检测到以下运行环境缺失。");
            message.AppendLine();
            message.AppendLine("本安装包为「瘦身版」，不内嵌运行时，需要系统已安装下列组件：");
            message.AppendLine();

            if (!dotNetOk)
            {
                message.AppendLine("  • .NET 桌面运行时 " + dotNetMajor + ".x (x64)");
                message.AppendLine("    " + DotNetDownloadUrl(dotNetMajor));
            }

            if (!warOk)
            {
                message.AppendLine("  • Windows App Runtime " + warMinor + " (x64)");
                message.AppendLine("    " + WarDownloadUrl);
            }

            message.AppendLine();
            message.AppendLine("点击「打开下载页」将在浏览器中打开上述地址，安装完成后请重新运行本安装包。");

            var result = MessageBox.Show(
                message.ToString(),
                "松月启动器 · 环境检测",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button1);

            if (result != DialogResult.Yes) return;

            if (!dotNetOk) OpenUrl(DotNetDownloadUrl(dotNetMajor));
            if (!warOk) OpenUrl(WarDownloadUrl);
        }

        private static void OpenUrl(string url)
        {
            try
            {
                // UseShellExecute 必须为 true，否则 .NET Framework 会把 URL 当作可执行文件路径
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception)
            {
                // 打不开浏览器不影响主流程：地址已经显示在弹窗里，用户可手动复制
            }
        }
    }
}
