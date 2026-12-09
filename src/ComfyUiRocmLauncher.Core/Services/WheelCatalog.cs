using ComfyUiRocmLauncher.Core.Models;

namespace ComfyUiRocmLauncher.Core.Services;

/// <summary>
/// 专用轮子的默认清单（SRS FR-8.6）。优先读 exe 同目录的 wheel-catalog.json，
/// 缺失或解析失败时回落到内嵌资源；已编辑的用户清单存于 EnvUpdateSettings。
/// </summary>
public sealed class WheelCatalog
{
    /// <summary>外部清单文件名（与 exe 同目录；随 csproj Content 复制到输出与发布目录）。</summary>
    public const string ExternalFileName = "wheel-catalog.json";

    private static readonly System.Text.Json.JsonSerializerOptions ExternalJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private WheelCatalog(WheelCatalogFile file, bool fromExternal, string? externalError)
    {
        Wheels = file.Wheels;
        Updated = file.Updated;
        Version = file.Version;
        FromExternalFile = fromExternal;
        ExternalError = externalError;
    }

    public IReadOnlyList<WheelCatalogEntry> Wheels { get; }

    public static IReadOnlyList<WheelCatalogEntry> For(EnvUpdateSettings settings) =>
        settings.SpecialWheels ?? Instance.Wheels;

    /// <summary>清单版本标识（内嵌清单随软件发版更新，FR-8.6；外部文件替换时以此比对新旧）。</summary>
    public string Updated { get; }

    public int Version { get; }

    /// <summary>当前清单是否来自外部文件（false = 内嵌资源）。</summary>
    public bool FromExternalFile { get; }

    /// <summary>外部文件存在但解析失败时的原因（供界面提示）；未放置外部文件时为 null。</summary>
    public string? ExternalError { get; }

    /// <summary>进程内单例。</summary>
    public static WheelCatalog Instance { get; } = Load(Path.Combine(AppContext.BaseDirectory, ExternalFileName));

    internal static WheelCatalog Load(string externalPath)
    {
        string? externalError = null;
        try
        {
            using var stream = File.OpenRead(externalPath);
            var file = System.Text.Json.JsonSerializer.Deserialize<WheelCatalogFile>(stream, ExternalJsonOptions);
            if (file?.Wheels is { Count: > 0 })
                return new WheelCatalog(file, fromExternal: true, externalError: null);
            externalError = "清单为空或缺少 wheels";
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            externalError = ex.Message;
        }

        return new WheelCatalog(
            EmbeddedJson.Load<WheelCatalogFile>(typeof(WheelCatalog).Assembly, "Resources.wheel-catalog.json", "wheel-catalog.json"),
            fromExternal: false, externalError);
    }

}
