using System.Text.Json;
using ComfyUiRocmLauncher.Core.Models;

namespace ComfyUiRocmLauncher.Core.Services;

/// <summary>
/// config.json 读写（SRS 5.1）：%APPDATA%\ComfyUI ROCm Launcher\config.json，原子写入，解析失败时备份重建。
/// </summary>
public sealed class ConfigService
{
    // 配置有多个写入方：UI 防抖、显式凭据提交，以及 torch 更新完成后的后台解释器切换。
    // 锁必须覆盖「构造候选 → 写盘 → 更新当前对象」，否则两个完整快照会互相覆盖，磁盘与内存也会分叉。
    private readonly object _writeGate = new();
    private bool _saveBlocked;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public ConfigService()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ComfyUI ROCm Launcher"))
    {
    }

    public ConfigService(string rootDirectory)
    {
        RootDirectoryPath = rootDirectory;
        ConfigPath = Path.Combine(rootDirectory, "config.json");
        LogDirectory = Path.Combine(rootDirectory, "logs");
    }

    private string ConfigPath { get; }

    /// <summary>配置根目录（日志目录等派生目录的基准）。</summary>
    public string RootDirectoryPath { get; }

    public string LogDirectory { get; }

    public AppConfig Load()
    {
        lock (_writeGate) return LoadCore();
    }

    private AppConfig LoadCore()
    {
        _saveBlocked = false;
        // 读取不需要创建目录；目录不可写也不应阻断以默认配置启动。
        try
        {
            var json = File.ReadAllText(ConfigPath);
            var cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
            return cfg ?? throw new JsonException();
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
        lock (_writeGate) SaveCore(config);
    }

    /// <summary>
    /// 在同一临界区内构造候选、落盘并提交到当前对象。任一步失败都不会修改当前对象。
    /// 候选必须在锁内创建，避免等待锁期间另一个写入方已经更新当前配置。
    /// </summary>
    internal void Commit(AppConfig current, Func<AppConfig> createCandidate, Action applyToCurrent)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(createCandidate);
        ArgumentNullException.ThrowIfNull(applyToCurrent);
        lock (_writeGate)
        {
            SaveCore(createCandidate());
            applyToCurrent();
        }
    }

    private void SaveCore(AppConfig config)
    {
        if (_saveBlocked)
            throw new IOException("原配置读取或备份失败，已阻止覆盖保存。请检查 config.json 的权限或占用后重新启动。");
        Directory.CreateDirectory(RootDirectoryPath);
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

    // 显式保存使用候选配置。写入失败时，当前对象和下一次防抖保存都看不到未提交的密钥。
    public void SaveAiApi(AppConfig current, AiApiSettings value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Commit(current,
            () =>
            {
                var next = current.CopyForCommit();
                next.AiApi = value;
                return next;
            },
            () => current.AiApi = value);
    }

    public void SaveQqBot(AppConfig current, QqBotPreferences value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Commit(current,
            () =>
            {
                var next = current.CopyForCommit();
                next.QqBot = value;
                return next;
            },
            () => current.QqBot = value);
    }

    private bool BackupBroken()
    {
        try
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss") + "." + Guid.NewGuid().ToString("N");
            File.Move(ConfigPath, Path.Combine(RootDirectoryPath, $"config.broken.{stamp}.json"));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 可用默认配置启动，但本次会话不能覆盖尚未保全的旧配置。
            return false;
        }
    }
}
