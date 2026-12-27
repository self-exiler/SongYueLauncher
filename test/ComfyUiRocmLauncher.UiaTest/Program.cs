using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Automation;

namespace ComfyUiRocmLauncher.UiaTest;

/// <summary>
/// 设置页（及 AppData 清理）的黑盒 UIA 测试入口。
/// 用法示例：
///   dotnet run --project test/ComfyUiRocmLauncher.UiaTest -- --build
///   dotnet run --project test/ComfyUiRocmLauncher.UiaTest -- --exe &lt;GUI.exe路径&gt; --configuration Release
/// 退出码：0 = 全部通过；1 = 存在失败步骤或运行异常。
/// </summary>
public static class Program
{
    private const string RepoSlnName = "ComfyUiRocmLauncher.sln";
    private const string GitHubUrl = "https://github.com/self-exiler/SongYueLauncher";

    private static readonly List<string> Results = new();
    private static int _failures;

    [STAThread]
    public static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Contains("--help") || args.Contains("-h"))
        {
            PrintHelp();
            return 0;
        }

        ScreenCapture.EnablePerMonitorDpi();
        var options = ParseOptions(args);
        var repoRoot = ResolveRepoRoot(options);
        var configuration = GetOption(options, "--configuration") ?? "Debug";
        var artifactsDir = GetOption(options, "--artifacts")
            ?? Path.Combine(repoRoot, "artifacts", "uia");
        artifactsDir = Path.GetFullPath(artifactsDir);
        Directory.CreateDirectory(artifactsDir);
        var keepData = options.ContainsKey("--keep-data");

        if (options.ContainsKey("--build"))
        {
            Console.WriteLine($"正在构建 GUI ({configuration})…");
            var build = RunProcess("dotnet", $"build \"{Path.Combine(repoRoot, "src", "ComfyUiRocmLauncher.GUI", "ComfyUiRocmLauncher.GUI.csproj")}\" -c {configuration} --nologo -v minimal", repoRoot);
            if (build != 0)
            {
                Console.Error.WriteLine($"GUI 构建失败，退出码 {build}");
                return 1;
            }
        }

        var exePath = GetOption(options, "--exe") ?? LocateGuiExe(repoRoot, configuration);
        if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
        {
            Console.Error.WriteLine("未找到 ComfyUiRocmLauncher.GUI.exe。请先构建 GUI（或加 --build 参数），或通过 --exe 指定路径。");
            return 1;
        }
        Console.WriteLine($"被测程序：{exePath}");
        Console.WriteLine($"截图目录：{artifactsDir}");

        // 真实用户配置保护哨兵：全程不得因本测试被修改
        var realConfig = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ComfyUI ROCm Launcher", "config.json");
        DateTime? realConfigWrite = File.Exists(realConfig) ? File.GetLastWriteTimeUtc(realConfig) : null;

        var tempRoot = Path.Combine(Path.GetTempPath(), "SongYueUiaAppData_" + Guid.NewGuid().ToString("N"));
        var dataDir = Path.Combine(tempRoot, "ComfyUI ROCm Launcher");
        SeedData(dataDir);

        var driver = new UiaDriver { Log = msg => Console.WriteLine("  [uia] " + msg) };
        Process? proc = null;
        AutomationElement? win = null;

        try
        {
            if (options.ContainsKey("--bot-close"))
            {
                Step("QQ 机器人运行中关闭启动器并确认后，应停止机器人并正常退出", () =>
                    RunBotCloseScenario(driver, exePath, tempRoot, artifactsDir, (p, w) =>
                    {
                        proc = p;
                        win = w;
                        _currentWindow = w;
                        _currentArtifactsDir = artifactsDir;
                    }));
                PrintSummary(artifactsDir);
                return _failures == 0 ? 0 : 1;
            }

            // 1a. 主页磁贴窄窗口横向滚动（启动默认停在主页）
            Step("主页功能磁贴在窄窗口下不换行，改为横向滚动", () =>
            {
                (proc, win) = driver.LaunchIsolated(exePath, dataDir);
                driver.Assert(driver.FindByAutomationId(win!, "LanguageButton") is null, "标题栏旧 LanguageButton 应已移除");
                try
                {
                    driver.ResizeWindow(win!, 720, 800);
                    Thread.Sleep(800);
                    string[] tileNames = ["环境与更新", "插件管理", "启动参数", "环境变量", "QQ 机器人", "提示词编写"];
                    var tiles = tileNames.Select(n => driver.FindButton(win!, n)).ToList();
                    if (tiles.Any(t => t is null))
                        throw new InvalidOperationException("窄窗口下未找到全部 6 个主页磁贴按钮");

                    var strip = driver.FindByAutomationId(win!, "FeatureTilesScroller");
                    if (strip?.GetCurrentPattern(ScrollPattern.Pattern) is not ScrollPattern sp)
                        throw new InvalidOperationException("未找到主页磁贴横向 ScrollViewer 或 ScrollPattern");
                    driver.Assert(sp.Current.HorizontallyScrollable, "720 宽度下磁贴横向容器应可横向滚动");

                    // 注意：125% DPI 下坐标为物理像素；横向滚出可视区的磁贴 UIA BoundingRectangle 返回 Infinity。
                    var firstY = tiles[0]!.Current.BoundingRectangle.Y;
                    var lastTile = tiles[^1]!;
                    var lastBefore = lastTile.Current.BoundingRectangle;
                    var windowRight = win!.Current.BoundingRectangle.Right;
                    driver.Assert(double.IsInfinity(lastBefore.X) || lastBefore.Right > windowRight - 40,
                        "滚动前最后一张磁贴应超出右侧可视区");

                    sp.SetScrollPercent(100, -1);
                    Thread.Sleep(800);
                    var lastAfter = lastTile.Current.BoundingRectangle;
                    var onScreenY = tiles
                        .Select(t => t!.Current.BoundingRectangle)
                        .Where(r => !double.IsInfinity(r.X))
                        .Select(r => r.Y)
                        .ToList();
                    var info = $"lastAfter=({lastAfter.X:F0},{lastAfter.Y:F0},{lastAfter.Width:F0}x{lastAfter.Height:F0}), visibleY=[{string.Join(",", onScreenY)}], firstY={firstY:F0}";
                    Console.WriteLine("  [tiles] " + info);
                    driver.Assert(sp.Current.HorizontalScrollPercent > 50 && !double.IsInfinity(lastAfter.X) &&
                                  lastAfter.Right <= win!.Current.BoundingRectangle.Right + 24 &&
                                  Math.Abs(lastAfter.Y - firstY) < 2 && onScreenY.All(y => Math.Abs(y - firstY) < 2),
                        "向右滚动到底后最后一张磁贴应与首张磁贴保持同一行：" + info);

                    ScreenCapture.Capture(win!, Path.Combine(artifactsDir, "00-home-tiles-narrow.png"));
                }
                finally
                {
                    driver.BringToFront(win!); // 恢复 1240×880 后继续设置页测试
                }
            });

            // 1b. 导航与入口
            Step("UIA 通过底部齿轮进入设置页并检查分组", () =>
            {
                driver.OpenSettingsPage(win!, "界面主题");
                driver.Assert(driver.HasElementNamed(win!, "AppData 数据清理"), "AppData 清理卡片标题未显示");

                // 侧栏分组：启动器工具 → 环境变量 → 扩展功能 → QQ 机器人 → 提示词编写 → 设置（齿轮在底部）
                driver.ExpandNavigationPane(win!, "扩展功能");
                var extHeader = driver.FindElementNamed(win!, "扩展功能");
                var qqBotItem = driver.FindElementNamed(win!, "QQ 机器人");
                var promptItem = driver.FindElementNamed(win!, "提示词编写");
                var envVarsItem = driver.FindElementNamed(win!, "环境变量");
                var settingsItem = driver.FindByAutomationId(win!, "SettingsItem");
                if (extHeader is null || qqBotItem is null || promptItem is null || envVarsItem is null || settingsItem is null)
                    throw new InvalidOperationException("缺少「扩展功能」分组标题、「QQ 机器人」、「提示词编写」、「环境变量」或底部设置入口");
                driver.Assert(envVarsItem.Current.BoundingRectangle.Y < extHeader.Current.BoundingRectangle.Y &&
                              extHeader.Current.BoundingRectangle.Y < qqBotItem.Current.BoundingRectangle.Y &&
                              qqBotItem.Current.BoundingRectangle.Y < promptItem.Current.BoundingRectangle.Y &&
                              promptItem.Current.BoundingRectangle.Y < settingsItem.Current.BoundingRectangle.Y,
                    "侧栏顺序应为：环境变量 → 扩展功能 → QQ 机器人 → 提示词编写 → 设置");
            });

            // 2. 版本与 GitHub
            Step("关于卡片显示版本号与 GitHub 地址", () =>
            {
                driver.Assert(driver.HasElementNamed(win!, GitHubUrl), "GitHub URL 文本未显示");
                var versions = driver.GetAllTextValues(win!).Where(t => Regex.IsMatch(t, @"^v\d+\.\d+\.\d+$")).ToList();
                driver.Assert(versions.Count > 0, "未在 UIA 树中找到形如 vX.Y.Z 的版本号文本");
            });

            driver.BringToFront(win!);
            ScreenCapture.Capture(win!, Path.Combine(artifactsDir, "01-settings-default.png"));

            // 3. 深色主题
            Step("UIA 切换深色主题立即生效并落盘", () =>
            {
                driver.SelectComboItem(win!, "ThemeCombo", "深色");
                Thread.Sleep(700);
                driver.Assert(driver.GetComboSelectionName(win!, "ThemeCombo") == "深色", "主题下拉框未选中深色");
                driver.Assert(ReadJsonConfig(dataDir).GetProperty("Theme").GetString() == "dark", "config.json Theme 未保存为 dark");
                driver.BringToFront(win!);
                var cap = ScreenCapture.Capture(win!, Path.Combine(artifactsDir, "02-settings-dark.png"));
                Console.WriteLine($"  [pixel] 深色平均亮度 = {cap.AverageLuminance:F1}");
                driver.Assert(cap.AverageLuminance < 90, $"深色截图亮度应 < 90，实际 {cap.AverageLuminance:F1}");
            });

            // 4. 浅色主题
            Step("UIA 切换浅色主题立即生效并落盘", () =>
            {
                driver.SelectComboItem(win!, "ThemeCombo", "浅色");
                Thread.Sleep(700);
                driver.Assert(driver.GetComboSelectionName(win!, "ThemeCombo") == "浅色", "主题下拉框未选中浅色");
                driver.Assert(ReadJsonConfig(dataDir).GetProperty("Theme").GetString() == "light", "config.json Theme 未保存为 light");
                driver.BringToFront(win!);
                var cap = ScreenCapture.Capture(win!, Path.Combine(artifactsDir, "03-settings-light.png"));
                Console.WriteLine($"  [pixel] 浅色平均亮度 = {cap.AverageLuminance:F1}");
                driver.Assert(cap.AverageLuminance > 180, $"浅色截图亮度应 > 180，实际 {cap.AverageLuminance:F1}");
            });

            // 恢复深色以便验证重启持久化
            driver.SelectComboItem(win!, "ThemeCombo", "深色");
            Thread.Sleep(500);

            // 5. 英文语言 + 重启验证
            Step("UIA 切换 English 语言，重启后界面与深色主题均生效", () =>
            {
                driver.SelectComboItem(win!, "LanguageCombo", "English");
                Thread.Sleep(700);
                driver.Assert(ReadJsonConfig(dataDir).GetProperty("Language").GetString() == "en-US", "Language 未保存为 en-US");
                driver.CloseWindowGracefully(proc!, win!);

                (proc, win) = driver.LaunchIsolated(exePath, dataDir);
                driver.Assert(driver.WaitFor(() => string.Equals(win!.Current.Name, "Songyue Launcher", StringComparison.OrdinalIgnoreCase),
                    TimeSpan.FromSeconds(8), "窗口标题未变为英文"), "英文标题检查失败");
                driver.OpenSettingsPage(win!, "Theme");
                driver.ExpandNavigationPane(win!, "Extension Features");
                driver.Assert(driver.HasElementNamed(win!, "Configuration files (config.json and broken backups)"), "英文配置复选框缺失");
                driver.Assert(driver.GetComboSelectionName(win!, "ThemeCombo") == "Dark", "重启后主题下拉应保持选中 Dark");
                driver.BringToFront(win!);
                var cap = ScreenCapture.Capture(win!, Path.Combine(artifactsDir, "04-settings-en-dark.png"));
                driver.Assert(cap.AverageLuminance < 90, $"重启后应保持深色主题，实际亮度 {cap.AverageLuminance:F1}");
            });

            // 6. AppData 清理（隔离目录内）
            Step("UIA 勾选清理 AppData 四类数据，且不误删同目录外部软件文件夹", () =>
            {
                File.WriteAllText(Path.Combine(dataDir, "logs", "extra_test.log"), new string('X', 4096));
                driver.ClickButton(win!, "Refresh Usage");
                Thread.Sleep(1200);

                driver.SetCheckBoxByName(win!, "Configuration files (config.json and broken backups)", true);
                driver.SetCheckBoxByName(win!, "Runtime logs (files in the logs folder)", true);
                driver.SetCheckBoxByName(win!, "QQ bot data (qqbot folder)", true);
                driver.SetCheckBoxByName(win!, "Plugin backups (plugin_backup folder)", true);
                driver.ScrollPageToBottom(win!);
                driver.BringToFront(win!);
                ScreenCapture.Capture(win!, Path.Combine(artifactsDir, "05-cleanup-checked.png"));

                driver.ClickButton(win!, "Clear Selected Data...");
                driver.Assert(driver.WaitFor(() => driver.FindButton(win!, "Clear Now") is not null, TimeSpan.FromSeconds(6), "确认弹窗未出现"),
                    "清理确认弹窗未出现 Clear Now 按钮");
                driver.Assert(driver.GetAllTextValues(win!).Any(t => t.Contains("Warning: Configuration is included!")), "确认弹窗缺少配置重置警告");
                ScreenCapture.Capture(win!, Path.Combine(artifactsDir, "06-cleanup-confirm-dialog.png"));

                driver.ClickButton(win!, "Clear Now");
                driver.Assert(driver.WaitFor(() =>
                {
                    var texts = driver.GetAllTextValues(win!);
                    return texts.Any(t => t.StartsWith("Cleanup finished")) || texts.Any(t => t.StartsWith("Partially cleaned"));
                }, TimeSpan.FromSeconds(15), "清理结果状态未刷新"), "等待清理完成状态超时");

                var finalStatus = driver.GetAllTextValues(win!).First(t => t.StartsWith("Cleanup finished") || t.StartsWith("Partially cleaned"));
                Console.WriteLine("  [status] " + finalStatus);
                driver.Assert(finalStatus.StartsWith("Cleanup finished"), "期望无文件占用失败：\n" + finalStatus);

                driver.Assert(!File.Exists(Path.Combine(dataDir, "config.json")), "config.json 未被删除");
                driver.Assert(!File.Exists(Path.Combine(dataDir, "config.broken.20260101.json")), "config.broken 备份未被删除");
                driver.Assert(!Directory.EnumerateFiles(Path.Combine(dataDir, "logs"), "*", SearchOption.TopDirectoryOnly).Any(), "logs 目录仍有日志文件");
                driver.Assert(!Directory.Exists(Path.Combine(dataDir, "qqbot")), "qqbot 目录仍存在");
                driver.Assert(!Directory.Exists(Path.Combine(dataDir, "plugin_backup")), "plugin_backup 目录仍存在");

                driver.Assert(File.Exists(Path.Combine(dataDir, "our-free-model", "catalog.json")), "外部 our-free-model 被误删！");
                driver.Assert(File.Exists(Path.Combine(dataDir, "qq-bot", "config.json")), "外部 qq-bot 被误删！");
                driver.Assert(File.Exists(Path.Combine(dataDir, "tools", "our-free-model", "keep.dll")), "外部 tools/our-free-model 被误删！");

                driver.Assert(driver.HasText(win!, "Automatic settings saving paused for this session"), "未显示暂停自动保存警告");
                driver.BringToFront(win!);
                ScreenCapture.Capture(win!, Path.Combine(artifactsDir, "07-cleanup-after.png"));
            });

            // 7. 退出不回写配置 + 下次启动恢复默认
            Step("清除配置后点立即退出不会回写 config.json，再次启动恢复默认设置", () =>
            {
                driver.ScrollPageToBottom(win!);
                driver.ClickButton(win!, "Quit Launcher Now (reopen manually later)");
                driver.Assert(proc!.WaitForExit(15000), "点击立即退出后进程未在 15s 内退出");
                driver.Assert(!File.Exists(Path.Combine(dataDir, "config.json")), "退出时 config.json 被重新写回（抑制保存失效）");

                (proc, win) = driver.LaunchIsolated(exePath, dataDir);
                driver.Assert(driver.WaitFor(() => win!.Current.Name == "松月启动器", TimeSpan.FromSeconds(8), "窗口标题未恢复中文"), "中文默认标题检查失败");
                driver.OpenSettingsPage(win!, "界面主题");
                driver.Assert(driver.GetComboSelectionName(win!, "ThemeCombo") == "跟随系统", "主题默认应为跟随系统");
                driver.Assert(driver.GetComboSelectionName(win!, "LanguageCombo") == "跟随 Windows 显示语言", "语言默认应为跟随 Windows 显示语言");
                driver.BringToFront(win!);
                ScreenCapture.Capture(win!, Path.Combine(artifactsDir, "08-defaults-restored.png"));
                driver.CloseWindowGracefully(proc!, win!);
            });

            // 7b. 提示词编写页（在设置恢复默认中文后、AppData 清理前的顺序无关位置执行）
            Step("提示词编写页：导航、Skill 目录导入持久化、双模式切换与未配置保护", () =>
            {
                // 上一步末尾已关闭窗口，这里启动新的隔离实例
                (proc, win) = driver.LaunchIsolated(exePath, dataDir);
                _currentWindow = win; _currentArtifactsDir = artifactsDir;
                driver.NavigateToPage(win!, "扩展功能", "提示词编写");
                driver.Assert(driver.WaitFor(() => driver.HasElementNamed(win!, "碎片化输入（口语、不成体系均可）") ||
                    driver.HasElementNamed(win!, "Fragmented Input (casual or unstructured is fine)"),
                    TimeSpan.FromSeconds(10), "提示词编写页未加载"), "提示词编写页输入区未出现");

                var dirBox = driver.FindByAutomationId(win!, "SkillDirBox");
                var fragBox = driver.FindByAutomationId(win!, "FragmentBox");
                var imagePanel = driver.FindByAutomationId(win!, "ImagePanel");
                driver.Assert(dirBox is not null && fragBox is not null,
                    "Skill 目录 / 碎片化输入控件缺失");

                // 文字模式下选择图片按钮在 UIA 树中不可见；切到图像反推后可通过滚动在 UIA 树中找到
                driver.Assert(driver.FindButtonInView(win!, "选择图片") is null, "文字模式下「选择图片」按钮不应出现");
                ScrollAllViewersTop(win!, driver);
                driver.SelectRadioByName(win!, "图像反推");
                Thread.Sleep(600);
                var readCombo = driver.FindInViewById(win!, "ReadSkillCombo");
                driver.Assert(readCombo is not null && readCombo.Current.IsEnabled, "切换图像反推后读图 Skill 下拉未启用");
                var pickImageAfter = driver.FindButtonInView(win!, "选择图片");
                driver.Assert(pickImageAfter is not null, "切换图像反推后未找到「选择图片」按钮");
                ScrollAllViewersTop(win!, driver);

                // 外部 Skill 清单目录导入并落盘
                var skillDir = Path.Combine(tempRoot, "external-skills");
                Directory.CreateDirectory(skillDir);
                File.WriteAllText(Path.Combine(skillDir, "manifest.json"), """
                {
                  "schemaVersion": 1,
                  "skills": [
                    {
                      "id": "uia-test-gen", "name": "UIA 测试生图 Skill", "kind": "generation",
                      "groups": [{"id":"subject","labelZh":"主体","labelEn":"Subject"}]
                    }
                  ]
                }
                """);
                var dirEdit = dirBox is not null && dirBox.GetCurrentPattern(ValuePattern.Pattern) is not null
                    ? dirBox
                    : dirBox?.FindFirst(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
                driver.Assert(dirEdit is not null, "Skill 目录输入框未找到");
                ((ValuePattern)dirEdit!.GetCurrentPattern(ValuePattern.Pattern)).SetValue(skillDir);
                Thread.Sleep(300);
                driver.ClickButton(win!, "重新加载");
                Thread.Sleep(1200);

                // ComboBox 未展开时其非选中项不在 UIA 树中：通过下拉选择新增的测试 Skill 并核对选中项
                var selectedSkill = driver.SelectComboItem(win!, "GenerationSkillCombo", "UIA 测试生图 Skill");
                driver.Assert(selectedSkill == "UIA 测试生图 Skill", $"生图 Skill 未成功选中，当前选中为：{selectedSkill}");

                var cfg = ReadJsonConfig(dataDir);
                driver.Assert(cfg.GetProperty("PromptComposer").GetProperty("SkillDirectory").GetString() == skillDir,
                    "SkillDirectory 未持久化到 config.json");

                // 切回文字模式并验证未配置 API 的保护提示（不崩溃、不发请求）
                driver.SelectRadioByName(win!, "文字模式");
                driver.ClickButton(win!, "生成提示词");
                Thread.Sleep(800);
                driver.Assert(driver.HasText(win!, "尚未配置 AI API：请点击「API 设置」。"), "未配置 API 时缺少保护提示");

                driver.BringToFront(win!);
                ScreenCapture.Capture(win!, Path.Combine(artifactsDir, "09-prompt-composer.png"));
            });

            // 7c. 设置页 LLM API 配置卡 + 缓存页面往返可用性
            Step("设置页提供 LLM API 配置卡，且提示词页离开再回来后仍可交互", () =>
            {
                driver.OpenSettingsPage(win!, "LLM API 设置");
                driver.Assert(driver.FindInViewById(win!, "AiBaseUrlBox") is not null &&
                              driver.FindInViewById(win!, "SaveAiApiButton") is not null &&
                              driver.FindInViewById(win!, "TestAiApiButton") is not null,
                    "设置页缺少 BaseUrl / 保存 / 测试连接控件");

                string BaseUrl() => ReadJsonConfig(dataDir).GetProperty("AiApi").GetProperty("BaseUrl").GetString() ?? string.Empty;
                void SetBox(string id, string value)
                {
                    var box = driver.FindInViewById(win!, id)!;
                    var target = box.GetCurrentPattern(ValuePattern.Pattern) is not null ? box :
                        box.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit))!;
                    ((ValuePattern)target.GetCurrentPattern(ValuePattern.Pattern)).SetValue(value);
                    Thread.Sleep(250);
                }
                void ClickSave()
                {
                    var btn = driver.FindButtonInView(win!, "保存 API 配置")!;
                    ((InvokePattern)btn.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
                    Thread.Sleep(600);
                }

                SetBox("AiBaseUrlBox", "not-a-valid-url");
                ClickSave();
                driver.Assert(BaseUrl() == string.Empty, "非法 BaseUrl 不应写入 config.json");

                SetBox("AiBaseUrlBox", "https://api.example.com/v1");
                SetBox("AiApiKeyBox", "uia-dummy-key-12345");
                ClickSave();
                Thread.Sleep(900);
                driver.Assert(BaseUrl() == "https://api.example.com/v1", "有效 BaseUrl 未写入 config.json");
                var cipher = ReadJsonConfig(dataDir).GetProperty("AiApi").GetProperty("ApiKeyCipher").GetString();
                driver.Assert(!string.IsNullOrWhiteSpace(cipher) && !cipher.Contains("uia-dummy-key"), "API Key 未加密或明文落盘");

                driver.BringToFront(win!);
                ScreenCapture.Capture(win!, Path.Combine(artifactsDir, "10-settings-api-card.png"));

                // 往返到提示词页（NavigationCacheMode=Required 缓存实例），确认输入框仍可编辑
                driver.NavigateToPage(win!, "扩展功能", "提示词编写");
                driver.Assert(driver.WaitFor(() => driver.FindByAutomationId(win!, "FragmentBox") is not null,
                    TimeSpan.FromSeconds(8), "返回提示词页后未找到输入框"), "提示词页缓存实例往返失败");
                SetBox("FragmentBox", "缓存页面往返测试输入");
                Thread.Sleep(300);
            });

            // 7d. 环境与更新页平底行改造冒烟验证
            Step("环境与更新页：工具链与轮子标签在 Expander 平底行下正常加载与展示", () =>
            {
                driver.NavigateToPage(win!, "启动器工具", "环境与更新");
                driver.Assert(driver.WaitFor(() => driver.FindInViewById(win!, "GithubMirrorBox") is not null &&
                    driver.FindInViewById(win!, "ArchText") is not null, TimeSpan.FromSeconds(8), "工具链配置行未加载"),
                    "工具链镜像与 GPU 架构行缺失");
                driver.BringToFront(win!);
                ScreenCapture.Capture(win!, Path.Combine(artifactsDir, "11-env-update-tools.png"));

                driver.SelectByName(win!, "Python 轮子");
                Thread.Sleep(800);
                driver.Assert(driver.FindInViewById(win!, "DepsButton") is not null &&
                              driver.FindInViewById(win!, "TorchUpdateButton") is not null, "部署与依赖操作行缺失");
                driver.BringToFront(win!);
                ScreenCapture.Capture(win!, Path.Combine(artifactsDir, "12-env-update-wheels.png"));

                // 下一个用例会启动独立的机器人测试窗口，这里先正常关闭当前共享实例，避免遗留进程
                driver.CloseWindowGracefully(proc!, win!);
            });

            // 7e. QQ 机器人运行中关闭启动器：确认后应停止机器人并干净退出（不得崩溃/卡死）
            Step("QQ 机器人运行中关闭启动器并确认后，应停止机器人并正常退出", () =>
                RunBotCloseScenario(driver, exePath, tempRoot, artifactsDir, (p, w) =>
                {
                    proc = p;
                    win = w;
                    _currentWindow = w;
                    _currentArtifactsDir = artifactsDir;
                }));

            // 8. 真实配置保护校验
            Step("用户真实 AppData config.json 未被测试改动", () =>
            {
                if (realConfigWrite is null)
                    driver.Assert(!File.Exists(realConfig), "测试期间用户真实 config.json 被创建");
                else
                    driver.Assert(File.Exists(realConfig) && File.GetLastWriteTimeUtc(realConfig) == realConfigWrite, "用户真实 config.json 修改时间发生变化！");
            });
        }
        catch (Exception ex)
        {
            _failures++;
            Results.Add($"[FAIL] 未捕获异常：{ex}");
            Console.Error.WriteLine(ex);
        }
        finally
        {
            if (proc is { HasExited: false })
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
            }
            if (!keepData)
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }

        PrintSummary(artifactsDir);
        return _failures == 0 ? 0 : 1;
    }

    private static void ScrollAllViewersTop(AutomationElement window, UiaDriver driver)
    {
        var panes = window.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Pane));
        foreach (AutomationElement el in panes)
        {
            try
            {
                if (el.GetCurrentPattern(ScrollPattern.Pattern) is ScrollPattern sp && sp.Current.VerticallyScrollable)
                    sp.SetScrollPercent(-1, 0);
            }
            catch { }
        }
        Thread.Sleep(400);
    }

    private static string? GetOption(Dictionary<string, string> options, string key) =>
        options.TryGetValue(key, out var value) ? value : null;

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal)) continue;
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                result[arg] = args[++i];
            else
                result[arg] = "true";
        }
        return result;
    }

    private static string ResolveRepoRoot(Dictionary<string, string> options)
    {
        var explicitRoot = GetOption(options, "--repo-root");
        if (!string.IsNullOrWhiteSpace(explicitRoot)) return Path.GetFullPath(explicitRoot);

        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, RepoSlnName))) return dir.FullName;
                dir = dir.Parent!;
            }
        }
        throw new DirectoryNotFoundException($"无法从运行目录定位 {RepoSlnName}，请用 --repo-root 指定仓库根目录");
    }

    private static string? LocateGuiExe(string repoRoot, string configuration)
    {
        var binDir = Path.Combine(repoRoot, "src", "ComfyUiRocmLauncher.GUI", "bin");
        var expected = Path.Combine(binDir, configuration, "net10.0-windows10.0.26100.0", "win-x64", "ComfyUiRocmLauncher.GUI.exe");
        if (File.Exists(expected)) return expected;
        if (!Directory.Exists(binDir)) return null;

        return Directory.EnumerateFiles(binDir, "ComfyUiRocmLauncher.GUI.exe", SearchOption.AllDirectories)
            .OrderByDescending(p => p.Contains(Path.DirectorySeparatorChar + configuration + Path.DirectorySeparatorChar))
            .ThenByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }

    private static int RunProcess(string fileName, string arguments, string workingDirectory)
    {
        var psi = new ProcessStartInfo(fileName, arguments)
        {
            UseShellExecute = false,
            WorkingDirectory = workingDirectory,
        };
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        return p.ExitCode;
    }

    private static JsonElement ReadJsonConfig(string dataDir) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(dataDir, "config.json"))).RootElement.Clone();

    private static void RunBotCloseScenario(
        UiaDriver driver, string exePath, string tempRoot, string artifactsDir,
        Action<Process, AutomationElement> register)
    {
        var botDataDir = Path.Combine(tempRoot, "bot-close-data", "ComfyUI ROCm Launcher");
        Directory.CreateDirectory(Path.Combine(botDataDir, "qqbot", "workflows"));
        Directory.CreateDirectory(Path.Combine(botDataDir, "qqbot", "config"));
        File.WriteAllText(Path.Combine(botDataDir, "qqbot", "workflows", "uia-template.json"), """
                {"1":{"class_type":"CLIPTextEncode","inputs":{"text":"placeholder"}}}
                """);
        File.WriteAllText(Path.Combine(botDataDir, "qqbot", "config", "workflows.json"), """
                {
                  "commands": {
                    "uia": {
                      "displayName": "UIA 测试指令",
                      "template": "workflows/uia-template.json",
                      "patches": [{"path":"1.inputs.text","from":"prompt"}]
                    }
                  }
                }
                """);

        var (proc, win) = driver.LaunchIsolated(exePath, botDataDir);
        register(proc, win);
        driver.NavigateToPage(win, "扩展功能", "QQ 机器人");
        driver.Assert(driver.WaitFor(() => driver.FindInViewById(win, "AppIdBox") is not null,
            TimeSpan.FromSeconds(10), "QQ 机器人页未加载"), "QQ 机器人页未加载");

        void SetBox(string id, string value)
        {
            var box = driver.FindInViewById(win, id)!;
            var target = box.GetCurrentPattern(ValuePattern.Pattern) is not null ? box :
                box.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit))!;
            ((ValuePattern)target.GetCurrentPattern(ValuePattern.Pattern)).SetValue(value);
            Thread.Sleep(250);
        }

        SetBox("AppIdBox", "100000001");
        SetBox("AppSecretBox", "uia-dummy-secret");
        var saveButton = driver.FindButtonInView(win, "保存配置")
            ?? throw new InvalidOperationException("未找到「保存配置」按钮");
        ((InvokePattern)saveButton.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        driver.Assert(driver.WaitFor(() => ReadJsonConfig(botDataDir).GetProperty("QqBot").GetProperty("AppId").GetString() == "100000001",
            TimeSpan.FromSeconds(6), "保存配置未落盘"), "QQ 机器人配置未保存");

        var startButton = driver.FindButton(win, "启动机器人")
            ?? throw new InvalidOperationException("未找到「启动机器人」按钮");
        ((InvokePattern)startButton.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        driver.Assert(driver.WaitFor(() => driver.FindButton(win, "停止机器人") is not null,
            TimeSpan.FromSeconds(10), "机器人未进入运行态"), "机器人未进入运行态（按钮未变为「停止机器人」）");
        driver.BringToFront(win);
        ScreenCapture.Capture(win, Path.Combine(artifactsDir, "13-qqbot-running.png"));

        // 走真实关闭流程：窗口关闭 → 确认框 → 点击「停止机器人并关闭」
        ((WindowPattern)win.GetCurrentPattern(WindowPattern.Pattern)).Close();
        driver.Assert(driver.WaitFor(() => driver.FindButton(win, "停止机器人并关闭") is not null,
            TimeSpan.FromSeconds(8), "关闭确认框未出现"), "机器人运行中关闭时未弹出确认框");
        var confirmButton = driver.FindButton(win, "停止机器人并关闭")!;
        ((InvokePattern)confirmButton.GetCurrentPattern(InvokePattern.Pattern)).Invoke();

        driver.Assert(proc.WaitForExit(15000), "确认关闭后进程未在 15 秒内退出（崩溃或卡死）");
        Console.WriteLine($"  [close] 机器人运行中确认关闭后退出码 = {proc.ExitCode}");
        driver.Assert(proc.ExitCode == 0, $"确认关闭后进程异常退出，退出码 {proc.ExitCode}");
    }

    private static void PrintSummary(string artifactsDir)
    {
        Console.WriteLine("\n================ UIA 测试汇总 ================");
        foreach (var r in Results) Console.WriteLine(r);
        Console.WriteLine($"失败步骤数：{_failures}");
        File.WriteAllText(Path.Combine(artifactsDir, "uia-results.txt"),
            string.Join(Environment.NewLine, Results) + Environment.NewLine + $"Failures: {_failures}" + Environment.NewLine,
            Encoding.UTF8);
    }

    private static void SeedData(string dataDir)
    {
        Write("config.broken.20260101.json", "{\"broken\":true}");
        Write(Path.Combine("logs", "old_comfyui.log"), new string('L', 8192));
        Write(Path.Combine("logs", "old_qqbot.log"), new string('Q', 4096));
        Write(Path.Combine("qqbot", "config", "workflows.json"), "{\"commands\":{}}");
        Write(Path.Combine("qqbot", "output", "sample.png"), new string('P', 16384));
        Write(Path.Combine("plugin_backup", "node1", "file.txt"), new string('B', 2048));
        // 同目录下不属于本软件的目录：用来验证清理白名单绝不越界
        Write(Path.Combine("our-free-model", "catalog.json"), "EXTERNAL-KEEP");
        Write(Path.Combine("qq-bot", "config.json"), "EXTERNAL-KEEP");
        Write(Path.Combine("tools", "our-free-model", "keep.dll"), "EXTERNAL-KEEP");

        void Write(string relativePath, string content)
        {
            var full = Path.Combine(dataDir, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }
    }

    private static AutomationElement? _currentWindow;
    private static string _currentArtifactsDir = string.Empty;

    private static void Step(string name, Action body)
    {
        try
        {
            body();
            Results.Add($"[PASS] {name}");
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            _failures++;
            Results.Add($"[FAIL] {name} -> {ex.Message}");
            Console.WriteLine($"[FAIL] {name} -> {ex}");
            try
            {
                if (_currentWindow is not null && !string.IsNullOrEmpty(_currentArtifactsDir))
                {
                    var path = Path.Combine(_currentArtifactsDir, $"fail-{Results.Count:D2}.png");
                    ScreenCapture.Capture(_currentWindow, path);
                    Console.WriteLine($"[FAIL] 失败截图已保存：{path}");
                }
            }
            catch { /* 失败截图尽力而为 */ }
        }
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
            ComfyUiRocmLauncher 设置页 UIA 自动化测试（黑盒，真实驱动 WinUI 窗口）

            用法：
              dotnet run --project test/ComfyUiRocmLauncher.UiaTest -- [选项]

            选项：
              --build                   测试前先执行 dotnet build GUI 项目（推荐首次运行使用）
              --configuration <cfg>     GUI 构建配置，默认 Debug
              --exe <path>              显式指定 ComfyUiRocmLauncher.GUI.exe 路径
              --artifacts <dir>         截图与结果报告目录，默认 <仓库>/artifacts/uia（已 gitignore）
              --repo-root <dir>         仓库根目录，默认自动向上查找 ComfyUiRocmLauncher.sln
              --keep-data               测试结束后保留临时隔离数据目录（调试用）

            隔离说明：
              通过环境变量 SONGYUE_LAUNCHER_DATA_DIR 给被测进程指定临时数据目录，
              所有配置、日志、清理操作只在临时目录内执行，不触碰真实用户 AppData。
            """);
    }
}
