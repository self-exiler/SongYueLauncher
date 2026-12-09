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
    public static IReadOnlyList<GalleryPageInfo> Features { get; } =
    [
        new(typeof(EnvUpdatePage), "环境与更新", "检测工具链，安装和更新 Python 依赖。", "\uE896"),
        new(typeof(PluginsPage), "插件管理", "安装、更新和管理自定义节点。", "\uEA86"),
        new(typeof(ArgsPage), "启动参数", "按分组调整参数，预览启动命令。", "\uE756"),
        new(typeof(EnvVarsPage), "环境变量", "查看固定变量，编辑自定义变量。", "\uE90F"),
        new(typeof(QqBotPage), "QQ 机器人", "用 QQ 指令运行 ComfyUI 工作流。", "\uE8BD"),
    ];
    public static GalleryPageInfo Settings { get; } = new(typeof(SettingsPage), "设置", "更改界面语言和主题，清空软件缓存。", "\uE713");
    public static IReadOnlyList<GalleryPageInfo> All { get; } = [Home, .. Features, Settings];
}
