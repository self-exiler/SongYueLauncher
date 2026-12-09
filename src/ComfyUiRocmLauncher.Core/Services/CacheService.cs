namespace ComfyUiRocmLauncher.Core.Services;

/// <summary>清理 ComfyUI 默认缓存与启动器 AppData 的可丢弃文件（FR-11.3）。</summary>
public static class CacheService
{
    public static (int Cleared, int Failed) ClearProjectCaches(
        string comfyDir, CancellationToken token, Action<string>? onOutput)
    {
        token.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(comfyDir) || !RepoService.IsInstalled(comfyDir)) return (0, 0);

        var cleared = 0;
        var failed = 0;
        foreach (var name in new[] { LaunchEnvBuilder.TritonCacheDirectoryName, LaunchEnvBuilder.TunableOpCacheDirectoryName })
        {
            token.ThrowIfCancellationRequested();
            var path = Path.Combine(comfyDir, name);
            try
            {
                if (!IsCleanupDirectory(path)) continue;
                onOutput?.Invoke($"清理缓存：{path}");
                PathHelpers.DeleteDirectoryTree(path, token);
                cleared++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                onOutput?.Invoke($"[错误] 无法清理缓存 {path}：{ex.Message}");
                failed++;
            }
        }
        return (cleared, failed);
    }

    public static (int Cleared, int Failed) ClearLauncherData(
        ConfigService config, CancellationToken token, Action<string>? onOutput)
    {
        token.ThrowIfCancellationRequested();
        var root = config.RootDirectoryPath;
        if (!Path.IsPathFullyQualified(root)) return (0, 0);
        try
        {
            if (!IsCleanupDirectory(root)) return (0, 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            onOutput?.Invoke($"[错误] 无法清理 {root}：{ex.Message}");
            return (0, 1);
        }

        var cleared = 0;
        var failed = 0;
        // 配置保存与清理可以同时发生：只移除上次会话残留的、足够旧的原子写入临时文件。
        var cutoff = DateTime.UtcNow.AddHours(-1);
        ClearFiles(root, "config.json.*.tmp", file =>
            file.Name.Length == "config.json.".Length + 32 + ".tmp".Length &&
            Guid.TryParseExact(file.Name.AsSpan("config.json.".Length, 32), "N", out _) &&
            file.LastWriteTimeUtc < cutoff);
        ClearFiles(config.LogDirectory, "*.log", file =>
            file.Name.StartsWith("comfyui_", StringComparison.OrdinalIgnoreCase) ||
            file.Name.StartsWith("envtask_", StringComparison.OrdinalIgnoreCase));
        return (cleared, failed);

        void ClearFiles(string directory, string pattern, Func<FileInfo, bool> include)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (!IsCleanupDirectory(directory)) return;
                foreach (var file in new DirectoryInfo(directory).EnumerateFiles(pattern))
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) || !include(file)) continue;
                        file.Delete();
                        cleared++;
                        onOutput?.Invoke($"已清理：{file.FullName}");
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        failed++;
                        onOutput?.Invoke($"[错误] 无法清理 {file.FullName}：{ex.Message}");
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed++;
                onOutput?.Invoke($"[错误] 无法清理 {directory}：{ex.Message}");
            }
        }
    }

    private static bool IsCleanupDirectory(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }

        if (!attributes.HasFlag(FileAttributes.Directory)) return false;
        if (attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("清理目录是符号链接或目录联接，已跳过。");
        return true;
    }
}
