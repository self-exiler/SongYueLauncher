using System.Text.Json;
using ComfyUiRocmLauncher.Core.Models;

namespace ComfyUiRocmLauncher.Core.Services;

/// <summary>
/// config.json 读写（SRS 5.1）：%APPDATA%\ComfyUI ROCm Launcher\config.json，原子写入，解析失败时备份重建。
/// </summary>
public sealed class ConfigService
{
    private bool _saveBlocked;
    private bool _suppressSaves;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public ConfigService()
        : this(ResolveDefaultRootDirectory())
    {
    }

    /// <summary>
    /// 默认数据根目录：优先读取 SONGYUE_LAUNCHER_DATA_DIR（用于自动化测试隔离与便携模式），
    /// 未设置时返回 %APPDATA%\ComfyUI ROCm Launcher。
    /// </summary>
    public static string ResolveDefaultRootDirectory()
    {
        var overrideDir = Environment.GetEnvironmentVariable("SONGYUE_LAUNCHER_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(overrideDir)) return Path.GetFullPath(overrideDir);
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ComfyUI ROCm Launcher");
    }

    public ConfigService(string rootDirectory)
    {
        RootDirectory = rootDirectory;
        ConfigPath = Path.Combine(rootDirectory, "config.json");
        LogDirectory = Path.Combine(rootDirectory, "logs");
    }

    private string RootDirectory { get; }

    private string ConfigPath { get; }

    /// <summary>配置根目录（日志目录等派生目录的基准）。</summary>
    public string RootDirectoryPath => RootDirectory;

    public string LogDirectory { get; }

    public AppConfig Load()
    {
        _saveBlocked = false;
        // 读取不需要创建目录；目录不可写也不应阻断以默认配置启动。
        try
        {
            var json = File.ReadAllText(ConfigPath);
            var cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
            return cfg ?? new AppConfig();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new AppConfig();
        }
        catch (JsonException)
        {
            _saveBlocked = !BackupBroken();
            return new AppConfig();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 被占用或无权限不代表 JSON 已损坏，保留原文件供下次重试。
            _saveBlocked = true;
            return new AppConfig();
        }
    }

    /// <summary>原子写入：临时文件 + 替换（SRS NFR-3）。</summary>
    public void Save(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (_suppressSaves) return;
        if (_saveBlocked)
            throw new IOException("原配置读取或备份失败，已阻止覆盖保存。请检查 config.json 的权限或占用后重新启动。");
        Directory.CreateDirectory(RootDirectory);
        var json = JsonSerializer.Serialize(config, JsonOptions);
        var temp = ConfigPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, json);
            File.Move(temp, ConfigPath, overwrite: true);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>用户在设置页清除配置后调用：阻止本次会话退出或防抖保存把内存中的旧配置重新写回 config.json。</summary>
    public void SuppressFutureSaves() => _suppressSaves = true;

    public string EnsureLogDirectory()
    {
        Directory.CreateDirectory(LogDirectory);
        return LogDirectory;
    }

    private bool BackupBroken()
    {
        try
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss") + "." + Guid.NewGuid().ToString("N");
            File.Move(ConfigPath, Path.Combine(RootDirectory, $"config.broken.{stamp}.json"));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 可用默认配置启动，但本次会话不能覆盖尚未保全的旧配置。
            return false;
        }
    }
}
