using ComfyUiRocmLauncher.Core.Localization;

namespace ComfyUiRocmLauncher.GUI.Views;

/// <summary>标题栏搜索、导航、主页入口和详情页头共用同一目录。</summary>
public sealed class GalleryPageInfo(Type pageType, string title, string description, string glyph)
{
    public Type PageType { get; } = pageType;
    public string Title => Localizer.T(title);
    public string Description => Localizer.T(description);
    public string Glyph { get; } = glyph;
    public override string ToString() => Title;

    public static GalleryPageInfo Home { get; } = new(typeof(HomePage), "主页", "启动、配置并维护本机的 ComfyUI 环境。", "\uE80F");
    public static GalleryPageInfo Settings { get; } = new(typeof(SettingsPage), "设置", "调整界面主题与语言，查看版本信息并清理本地数据。", "\uE713");
    public static IReadOnlyList<GalleryPageInfo> CoreFeatures { get; } =
        new GalleryPageInfo[]
        {
            new(typeof(EnvUpdatePage), "环境与更新", "检测工具链，安装和更新 Python 依赖。", "\uE896"),
            new(typeof(PluginsPage), "插件管理", "安装、更新和管理自定义节点。", "\uEA86"),
            new(typeof(ArgsPage), "启动参数", "按分组调整参数，预览启动命令。", "\uE756"),
            new(typeof(EnvVarsPage), "环境变量", "查看固定变量，编辑自定义变量。", "\uE90F"),
        };

    public static IReadOnlyList<GalleryPageInfo> ExtensionFeatures { get; } =
        new GalleryPageInfo[]
        {
            new(typeof(QqBotPage), "QQ 机器人", "把 QQ 群与私聊指令接入 ComfyUI 出图。", "\uE77B"),
            new(typeof(PromptComposerPage), "提示词编写", "从碎片文字或图片反推生成体系化的中英文提示词。", "\uE9A6"),
        };

    public static GalleryPageInfo[] Features { get; } = [.. CoreFeatures, .. ExtensionFeatures];
    public static GalleryPageInfo[] All { get; } = [Home, .. Features, Settings];
}
