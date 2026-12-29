using System.Text;
using Microsoft.Extensions.AI;

namespace AiPromptComposer.Skills;

/// <summary>技能目录附带的知识文件集合：只读工具 + 注入系统提示词的清单说明。</summary>
public sealed class SkillResourceSet
{
    public required IReadOnlyList<AIFunction> Functions { get; init; }
    public required string SystemPromptSection { get; init; }
}

/// <summary>
/// 技能目录的渐进披露：启动时只把文件清单注入提示词，模型需要时再通过只读工具按行窗口读取。
/// 安全边界：只读取技能文件夹内的文本知识文件，拒绝目录外路径/重解析点/隐藏目录/二进制与脚本程序，
/// 不提供任何执行脚本、写文件或联网能力。
/// </summary>
public static class SkillResourceTools
{
    public const string ListToolName = "list_skill_files";
    public const string ReadToolName = "read_skill_file";

    private const int MaxDepth = 3;
    private const int MaxFiles = 200;
    private const int MaxManifestEntries = 40;
    private const int MaxReadFileBytes = 2 * 1024 * 1024;
    private const int DefaultWindowLines = 120;
    private const int MaxWindowLines = 400;
    private const int MaxReturnChars = 16_000;
    private const int MaxSingleLineChars = 4_000;

    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".svn", ".hg", "node_modules", "__pycache__", ".venv", "venv",
    };

    // 脚本、可执行文件与二进制/媒体资源不参与只读知识读取（更不会执行）。
    private static readonly HashSet<string> BlockedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".py", ".pyw", ".pyc", ".pyo", ".js", ".mjs", ".cjs", ".ts", ".tsx", ".jsx",
        ".sh", ".bash", ".zsh", ".fish", ".ps1", ".psm1", ".psd1", ".bat", ".cmd",
        ".exe", ".dll", ".so", ".dylib", ".bin", ".jar", ".war", ".msi", ".com", ".vbs", ".vbe",
        ".wsf", ".wsh", ".app", ".dmg", ".deb", ".rpm", ".apk", ".class", ".o", ".a", ".lib",
        ".lnk", ".scr", ".reg", ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".ico",
        ".tif", ".tiff", ".svg", ".pdf", ".zip", ".gz", ".bz2", ".xz", ".7z", ".rar", ".tar",
        ".mp3", ".wav", ".flac", ".ogg", ".m4a", ".mp4", ".mkv", ".avi", ".mov", ".webm", ".wmv",
        ".woff", ".woff2", ".ttf", ".otf", ".eot", ".db", ".sqlite", ".sqlite3",
    };

    private sealed record ResourceFile(string RelativePath, string FullPath, long Bytes, int Lines);

    /// <summary>为技能目录构建只读资源工具；目录不存在或没有可读知识文件时返回 null。</summary>
    public static SkillResourceSet? Create(string? skillDirectory)
    {
        if (string.IsNullOrWhiteSpace(skillDirectory)) return null;
        string root;
        try
        {
            root = Path.GetFullPath(skillDirectory);
            if (!Directory.Exists(root)) return null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return null;
        }

        var files = ScanFiles(root);
        if (files.Count == 0) return null;

        var tools = new SkillResourceReader(root, files);
        return new SkillResourceSet
        {
            Functions = [AIFunctionFactory.Create(tools.ListFiles, ListToolName, tools.ListDescription),
                AIFunctionFactory.Create(tools.ReadFile, ReadToolName, tools.ReadDescription)],
            SystemPromptSection = BuildManifest(files),
        };
    }

    private static List<ResourceFile> ScanFiles(string root)
    {
        var result = new List<ResourceFile>();
        var pending = new Stack<(string Dir, string Rel, int Depth)>();
        pending.Push((root, string.Empty, 0));
        while (pending.Count > 0 && result.Count < MaxFiles)
        {
            var (dir, relDir, depth) = pending.Pop();
            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(dir).OrderBy(e => e, StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var entry in entries)
            {
                if (result.Count >= MaxFiles) break;
                var name = Path.GetFileName(entry);
                if (string.IsNullOrEmpty(name) || name.StartsWith('.')) continue;
                try
                {
                    var attrs = File.GetAttributes(entry);
                    if ((attrs & FileAttributes.ReparsePoint) != 0) continue; // 不跟随符号链接/联接
                    var rel = string.IsNullOrEmpty(relDir) ? name : relDir + "/" + name;
                    if ((attrs & FileAttributes.Directory) != 0)
                    {
                        if (depth + 1 < MaxDepth && !SkippedDirectories.Contains(name))
                            pending.Push((entry, rel, depth + 1));
                        continue;
                    }
                    if (name.Equals("SKILL.md", StringComparison.OrdinalIgnoreCase)) continue;
                    if (BlockedExtensions.Contains(Path.GetExtension(name))) continue;
                    var info = new FileInfo(entry);
                    if (info.Length > MaxReadFileBytes) continue;
                    result.Add(new ResourceFile(rel, info.FullName, info.Length, CountLines(info.FullName)));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 跳过不可读条目
                }
            }
        }
        result.Sort((a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
        return result;
    }

    private static int CountLines(string path)
    {
        try
        {
            var count = 1;
            using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var buffer = new char[8192];
            int read;
            while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
            {
                for (var i = 0; i < read; i++)
                    if (buffer[i] == '\n') count++;
            }
            return count;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static string BuildManifest(List<ResourceFile> files)
    {
        var sb = new StringBuilder();
        sb.AppendLine("## 技能附带知识文件（只读）");
        sb.AppendLine("该技能文件夹内附带以下知识文件，可按需调用只读工具读取；它们只能读取，不能执行脚本或程序：");
        foreach (var f in files.Take(MaxManifestEntries))
            sb.AppendLine($"- {f.RelativePath}（{f.Lines} 行，{f.Bytes} 字节）");
        if (files.Count > MaxManifestEntries)
            sb.AppendLine($"- …另有 {files.Count - MaxManifestEntries} 个文件，可调用 {ListToolName} 查看全部");
        sb.AppendLine($"使用方式：需要其中内容时调用 {ReadToolName}（path 为上述相对路径，offset 为起始行号、默认 1，limit 为读取行数、默认 {DefaultWindowLines}）。");
        sb.AppendLine("大文件先用章节标题定位行号再按窗口分段读取，不要臆造未读取的内容。");
        sb.AppendLine("需要读取时直接发起工具调用（function call），不要把工具调用写成正文 JSON；最终结果仍按系统提示词的纯 JSON 契约输出。");
        return sb.ToString().TrimEnd();
    }

    private sealed class SkillResourceReader
    {
        private readonly string _root;
        private readonly string _rootPrefix;
        private readonly IReadOnlyList<ResourceFile> _files;
        private readonly Dictionary<string, ResourceFile> _byPath;

        public SkillResourceReader(string root, IReadOnlyList<ResourceFile> files)
        {
            _root = root;
            _rootPrefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            _files = files;
            _byPath = files.ToDictionary(f => f.RelativePath, StringComparer.OrdinalIgnoreCase);
        }

        public string ListDescription =>
            "列出当前技能文件夹内可读取的知识文件（相对路径、行数、字节数）。只读，仅限该技能目录。";

        public string ReadDescription =>
            $"读取当前技能文件夹内某个知识文件的指定行窗口（offset 为 1 起始行号，默认 1；limit 为行数，默认 {DefaultWindowLines}，最大 {MaxWindowLines}）。只读文本知识文件，不读取或执行脚本/程序。";

        public string ListFiles()
        {
            if (_files.Count == 0) return "（当前技能没有附带可读的知识文件）";
            var sb = new StringBuilder();
            foreach (var f in _files)
                sb.AppendLine($"{f.RelativePath}\t{f.Lines} 行\t{f.Bytes} 字节");
            return sb.ToString().TrimEnd();
        }

        public string ReadFile(string path, int offset = 1, int limit = DefaultWindowLines)
        {
            if (string.IsNullOrWhiteSpace(path)) return "错误：缺少 path 参数，请先调用 list_skill_files 查看可用文件。";
            var requested = path.Trim().Replace('\\', '/');
            if (requested.StartsWith("./", StringComparison.Ordinal)) requested = requested[2..];
            if (requested.StartsWith("/", StringComparison.Ordinal) || Path.IsPathRooted(requested))
                return "错误：path 必须是技能目录内的相对路径。";
            if (requested.Split('/').Any(part => part is ".." or "." or ""))
                return "错误：path 不允许包含 . 或 .. 路径段。";
            if (!_byPath.TryGetValue(requested, out var file))
            {
                // 路径校验先于统一报错，避免通过探测文件名越权读取
                if (!IsInsideRoot(requested)) return "错误：path 超出技能目录范围。";
                return $"错误：未找到可读知识文件「{requested}」。可调用 {ListToolName} 查看可用文件（脚本与二进制文件不在可读范围）。";
            }
            if (!IsInsideRoot(file.RelativePath) || IsInsideSkippedDir(requested))
                return "错误：该路径不允许读取。";
            try
            {
                var info = new FileInfo(file.FullPath);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0) return "错误：该文件是链接，不允许读取。";
                if (info.Length > MaxReadFileBytes) return "错误：文件过大，无法读取。";
                var bytes = File.ReadAllBytes(file.FullPath);
                if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE || bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                    return "错误：该文件是 UTF-16 等二进制文本，不在只读工具支持范围，请转为 UTF-8 文本。";
                if (Array.IndexOf(bytes, (byte)0) >= 0 && bytes.Length > 1)
                    return "错误：该文件是二进制文件，只读工具只支持文本知识文件。";
                var text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n');
                var lines = text.Split('\n');
                var total = lines.Length;
                if (total == 0 || total == 1 && lines[0].Length == 0)
                    return $"文件：{file.RelativePath}（空文件）";
                var start = Math.Clamp(offset, 1, total);
                var count = Math.Clamp(limit <= 0 ? DefaultWindowLines : limit, 1, MaxWindowLines);
                var end = Math.Min(total, start + count - 1);
                var sb = new StringBuilder();
                var chars = 0;
                var last = start - 1;
                for (var n = start; n <= end; n++)
                {
                    var line = lines[n - 1];
                    if (line.Length > MaxSingleLineChars) line = line[..MaxSingleLineChars] + "…";
                    var formatted = $"{n,5} | {line}\n";
                    if (chars + formatted.Length > MaxReturnChars && n > start) break;
                    sb.Append(formatted);
                    chars += formatted.Length;
                    last = n;
                }
                var header = $"文件：{file.RelativePath}（共 {total} 行，显示第 {start}-{last} 行）\n";
                var footer = last < total ? $"\n（后面还有内容，继续读取请用 offset={last + 1}）" : "\n（已读到文件末尾）";
                return header + sb.ToString().TrimEnd('\n') + footer;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return $"错误：读取失败：{ex.Message}";
            }
        }

        private bool IsInsideRoot(string relativePath)
        {
            try
            {
                var full = Path.GetFullPath(Path.Combine(_root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
                return full.StartsWith(_rootPrefix, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return false;
            }
        }

        private static bool IsInsideSkippedDir(string relativePath) =>
            relativePath.Split('/').Any(part => part.StartsWith('.') || SkippedDirectories.Contains(part));
    }
}