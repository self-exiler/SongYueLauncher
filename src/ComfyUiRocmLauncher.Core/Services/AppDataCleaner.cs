namespace ComfyUiRocmLauncher.Core.Services;

/// <summary>允许清理的启动器自有 AppData 数据类别（多选）。</summary>
[Flags]
public enum AppDataCleanTargets
{
    None = 0,
    /// <summary>config.json 以及损坏备份 config.broken.*.json、中断写入残留 config.json.*.tmp。</summary>
    Config = 1,
    /// <summary>logs 目录下的日志文件（不跟随 logs 目录本身的符号链接）。</summary>
    Logs = 2,
    /// <summary>qqbot 目录（指令注册表、工作流模板副本、生成图片）。注意不是其他软件的 qq-bot 目录。</summary>
    BotData = 4,
    /// <summary>插件管理页创建的 plugin_backup 目录。</summary>
    PluginBackups = 8,
    All = Config | Logs | BotData | PluginBackups,
}

public sealed record AppDataUsage(long Bytes, int FileCount);

public sealed record AppDataCleanResult(
    long BytesFreed,
    int DeletedFiles,
    int DeletedDirectories,
    bool ConfigDeleted,
    IReadOnlyList<string> FailedPaths)
{
    public bool HasFailures => FailedPaths.Count > 0;
}

/// <summary>
/// 清理 %APPDATA%\ComfyUI ROCm Launcher 下本启动器自有的数据。
/// 安全边界：只按白名单删除子项，绝不删除根目录本身，也绝不动根目录下其他软件遗留的目录
/// （如 our-free-model、tools、qq-bot），绝不触碰用户的 ComfyUI 整合包目录。
/// </summary>
public static class AppDataCleaner
{
    public static AppDataUsage Measure(string rootDirectory, AppDataCleanTargets targets)
    {
        var root = ValidateRoot(rootDirectory);
        long bytes = 0;
        int files = 0;

        if (targets.HasFlag(AppDataCleanTargets.Config) && Directory.Exists(root))
        {
            foreach (var file in SafeEnumerateFiles(root, "config.json")
                .Concat(SafeEnumerateFiles(root, "config.broken.*.json"))
                .Concat(SafeEnumerateFiles(root, "config.json.*.tmp")))
            {
                var size = SafeLength(file);
                if (size < 0) continue;
                bytes += size;
                files++;
            }
        }

        if (targets.HasFlag(AppDataCleanTargets.Logs))
        {
            var logsDir = Path.Combine(root, "logs");
            if (Directory.Exists(logsDir) && !IsReparsePoint(logsDir))
            {
                foreach (var file in SafeEnumerateFiles(logsDir, "*"))
                {
                    if (IsReparsePoint(file)) continue;
                    var size = SafeLength(file);
                    if (size < 0) continue;
                    bytes += size;
                    files++;
                }
            }
        }

        foreach (var dirName in DirectoryTargets(targets))
        {
            var dir = Path.Combine(root, dirName);
            if (Directory.Exists(dir) && !IsReparsePoint(dir))
                AddTreeUsage(dir, ref bytes, ref files);
        }

        return new AppDataUsage(bytes, files);
    }

    public static AppDataCleanResult Clean(string rootDirectory, AppDataCleanTargets targets)
    {
        var root = ValidateRoot(rootDirectory);
        var failed = new List<string>();
        long bytesFreed = 0;
        int deletedFiles = 0;
        int deletedDirectories = 0;

        if (targets.HasFlag(AppDataCleanTargets.Config) && Directory.Exists(root))
        {
            var candidates = SafeEnumerateFiles(root, "config.json")
                .Concat(SafeEnumerateFiles(root, "config.broken.*.json"))
                .Concat(SafeEnumerateFiles(root, "config.json.*.tmp"))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var file in candidates)
            {
                if (!IsSafeChildPath(root, file)) continue;
                var size = Math.Max(0, SafeLength(file));
                try
                {
                    File.Delete(file);
                    deletedFiles++;
                    bytesFreed += size;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed.Add(Path.GetFileName(file));
                }
            }
        }

        if (targets.HasFlag(AppDataCleanTargets.Logs))
        {
            var logsDir = Path.Combine(root, "logs");
            if (Directory.Exists(logsDir))
            {
                if (IsReparsePoint(logsDir))
                {
                    failed.Add("logs");
                }
                else
                {
                    foreach (var file in SafeEnumerateFiles(logsDir, "*"))
                    {
                        if (!IsSafeChildPath(root, file) || IsReparsePoint(file)) continue;
                        var size = Math.Max(0, SafeLength(file));
                        try
                        {
                            File.Delete(file);
                            deletedFiles++;
                            bytesFreed += size;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            failed.Add($"logs/{Path.GetFileName(file)}");
                        }
                    }
                }
            }
        }

        foreach (var dirName in DirectoryTargets(targets))
        {
            var dir = Path.Combine(root, dirName);
            if (!IsSafeChildPath(root, dir) || !Directory.Exists(dir)) continue;
            if (IsReparsePoint(dir))
            {
                failed.Add(dirName);
                continue;
            }

            var beforeBytes = 0L;
            var beforeFiles = 0;
            AddTreeUsage(dir, ref beforeBytes, ref beforeFiles);
            try
            {
                Directory.Delete(dir, recursive: true);
                deletedDirectories++;
                bytesFreed += beforeBytes;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                var remainBytes = 0L;
                var remainFiles = 0;
                AddTreeUsage(dir, ref remainBytes, ref remainFiles);
                if (remainFiles < beforeFiles) deletedFiles += beforeFiles - remainFiles;
                bytesFreed += Math.Max(0, beforeBytes - remainBytes);
                failed.Add(dirName);
            }
        }

        var configTargeted = targets.HasFlag(AppDataCleanTargets.Config);
        var configGone = configTargeted && !File.Exists(Path.Combine(root, "config.json"));
        return new AppDataCleanResult(bytesFreed, deletedFiles, deletedDirectories, configGone, failed);
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{Math.Max(0, bytes)} B";
        if (bytes < 1024L * 1024) return $"{bytes / 1024.0:0.#} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / 1048576.0:0.#} MB";
        return $"{bytes / 1073741824.0:0.##} GB";
    }

    private static IEnumerable<string> DirectoryTargets(AppDataCleanTargets targets)
    {
        if (targets.HasFlag(AppDataCleanTargets.BotData)) yield return "qqbot";
        if (targets.HasFlag(AppDataCleanTargets.PluginBackups)) yield return "plugin_backup";
    }

    private static string ValidateRoot(string rootDirectory)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
            throw new ArgumentException("数据目录不能为空", nameof(rootDirectory));
        var full = Path.GetFullPath(rootDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var driveRoot = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(driveRoot) ||
            string.Equals(driveRoot.TrimEnd('\\', '/'), full, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"拒绝清理磁盘根目录：{full}", nameof(rootDirectory));
        }
        return full;
    }

    private static bool IsSafeChildPath(string rootFull, string candidateFull)
    {
        var full = Path.GetFullPath(candidateFull);
        var prefix = rootFull + Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    private static IEnumerable<string> SafeEnumerateFiles(string dir, string pattern)
    {
        try { return Directory.EnumerateFiles(dir, pattern, SearchOption.TopDirectoryOnly).ToArray(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
    }

    private static long SafeLength(string file)
    {
        try { return new FileInfo(file).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return -1; }
    }

    /// <summary>迭代统计目录占用，遇到链接/联接点目录只跳过、不跟随。</summary>
    private static void AddTreeUsage(string dir, ref long bytes, ref int files)
    {
        var stack = new Stack<string>();
        stack.Push(dir);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (IsReparsePoint(current)) continue;
            foreach (var sub in SafeEnumerateDirectories(current))
                stack.Push(sub);
            foreach (var file in SafeEnumerateFiles(current, "*"))
            {
                if (IsReparsePoint(file)) continue;
                var size = SafeLength(file);
                if (size < 0) continue;
                bytes += size;
                files++;
            }
        }
    }

    private static IEnumerable<string> SafeEnumerateDirectories(string dir)
    {
        try { return Directory.EnumerateDirectories(dir, "*", SearchOption.TopDirectoryOnly).ToArray(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
    }
}
