using System.Reflection;
using System.Text.Json;
using AiPromptComposer.Contracts;

namespace AiPromptComposer.Skills;

/// <summary>
/// 技能清单加载器：内嵌保底清单 + 外部目录导入。
/// 外部清单是不可信输入：限制文件大小/条数/字段长度，拒绝非法路径，禁止声明任意工具。
/// </summary>
public static class SkillCatalog
{
    private const int MaxFileBytes = 512 * 1024;
    private const int MaxSkills = 64;
    private const int MaxAddendumChars = 64 * 1024;
    private const int MaxGroups = 16;

    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>读取内嵌保底技能清单。</summary>
    public static IReadOnlyList<PromptSkill> LoadBuiltIn()
    {
        var assembly = typeof(SkillCatalog).Assembly;
        var name = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("default-skills.json", StringComparison.Ordinal))
            ?? throw new InvalidOperationException("未找到内嵌技能清单 default-skills.json");
        using var stream = assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException("无法读取内嵌技能清单");
        return ParseManifest(stream, allowMissingSchemaVersion: true);
    }

    /// <summary>合并外部目录技能与内置保底；外部同 id 覆盖内置，任何错误降级为内置并返回原因。</summary>
    public static SkillCatalogResult Load(string? externalDirectory)
    {
        var builtIn = LoadBuiltIn();
        if (string.IsNullOrWhiteSpace(externalDirectory)) return new SkillCatalogResult(builtIn);

        string root;
        try
        {
            root = Path.GetFullPath(externalDirectory);
            if (!Directory.Exists(root)) return new SkillCatalogResult(builtIn, $"技能目录不存在：{root}，已使用内置清单。");
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new SkillCatalogResult(builtIn, $"技能目录路径非法：{ex.Message}，已使用内置清单。");
        }

        try
        {
            var external = new List<PromptSkill>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var files = Directory.GetFiles(root, "*.json", SearchOption.TopDirectoryOnly)
                .Where(f => !Path.GetFileName(f).Equals("manifest.json", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var manifestPath = Path.Combine(root, "manifest.json");
            if (File.Exists(manifestPath)) files.Insert(0, manifestPath);
            if (files.Count == 0) return new SkillCatalogResult(builtIn);

            foreach (var file in files)
            {
                EnsureInsideRoot(root, file);
                if (new FileInfo(file).Length > MaxFileBytes)
                    throw new InvalidOperationException($"技能文件过大：{Path.GetFileName(file)}");
                using var stream = File.OpenRead(file);
                var parsed = Path.GetFileName(file).Equals("manifest.json", StringComparison.OrdinalIgnoreCase)
                    ? ParseManifest(stream, allowMissingSchemaVersion: true)
                    : [ParseSingleSkill(stream)];
                foreach (var skill in parsed)
                {
                    if (!seen.Add(skill.Id))
                        throw new InvalidOperationException($"技能 id 重复：{skill.Id}（{Path.GetFileName(file)}）");
                    external.Add(skill);
                }
            }
            if (external.Count > MaxSkills)
                throw new InvalidOperationException($"技能数量超过上限 {MaxSkills}");

            var merged = builtIn.Where(b => !seen.Contains(b.Id)).Concat(external).ToList();
            return new SkillCatalogResult(merged);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return new SkillCatalogResult(builtIn, $"外部技能清单加载失败：{ex.Message}，已回退内置清单。");
        }
    }

    private static void EnsureInsideRoot(string root, string file)
    {
        var full = Path.GetFullPath(file);
        var prefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("技能文件路径超出配置目录。");
    }

    internal static IReadOnlyList<PromptSkill> ParseManifest(Stream stream, bool allowMissingSchemaVersion = false)
    {
        using var doc = JsonDocument.Parse(stream, JsonOptions);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("技能清单根节点不是 JSON 对象");

        if (!allowMissingSchemaVersion && root.TryGetProperty("schemaVersion", out var version) &&
            version.ValueKind == JsonValueKind.Number && version.GetInt32() != 1)
            throw new InvalidOperationException("不支持的技能清单 schemaVersion");

        if (!root.TryGetProperty("skills", out var skills) || skills.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("技能清单缺少 skills 数组");

        var result = new List<PromptSkill>();
        foreach (var item in skills.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            result.Add(ParseSkillElement(item));
        }
        return result;
    }

    internal static PromptSkill ParseSingleSkill(Stream stream)
    {
        using var doc = JsonDocument.Parse(stream, JsonOptions);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("技能文件根节点不是 JSON 对象");
        return ParseSkillElement(doc.RootElement);
    }

    private static PromptSkill ParseSkillElement(JsonElement obj)
    {
        var id = ReadString(obj, "id") ?? throw new InvalidOperationException("技能缺少 id");
        if (id.Length is < 1 or > 64 || !id.All(c => char.IsLetterOrDigit(c) || c is '-' or '_'))
            throw new InvalidOperationException($"技能 id 非法：{id}");
        var name = ReadString(obj, "name") ?? id;
        if (name.Length > 120) throw new InvalidOperationException($"技能名称过长：{id}");
        var description = ReadString(obj, "description") ?? string.Empty;
        if (description.Length > 600) throw new InvalidOperationException($"技能说明过长：{id}");

        var kind = (ReadString(obj, "kind") ?? "generation").ToLowerInvariant() switch
        {
            "generation" => PromptSkillKind.Generation,
            "read" => PromptSkillKind.Read,
            _ => throw new InvalidOperationException($"技能 kind 非法：{id}（仅支持 generation / read）"),
        };

        var addendum = ReadString(obj, "systemPromptAddendum") ?? string.Empty;
        if (addendum.Length > MaxAddendumChars)
            throw new InvalidOperationException($"技能提示词过长：{id}");
        var enabled = !obj.TryGetProperty("enabled", out var e) || e.ValueKind != JsonValueKind.False;
        var version = ReadString(obj, "version") ?? "1.0";

        var groups = new List<PromptGroupSpec>();
        if (obj.TryGetProperty("groups", out var g) && g.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in g.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var gid = ReadString(item, "id") ?? throw new InvalidOperationException($"技能 {id} 的分组缺少 id");
                var zh = ReadString(item, "labelZh") ?? gid;
                var en = ReadString(item, "labelEn") ?? gid;
                if (gid.Length > 64 || zh.Length > 64 || en.Length > 64)
                    throw new InvalidOperationException($"技能 {id} 的分组字段过长");
                groups.Add(new PromptGroupSpec(gid, zh, en));
            }
        }
        if (groups.Count > MaxGroups) throw new InvalidOperationException($"技能 {id} 分组数超过 {MaxGroups}");

        var capabilities = new List<string>();
        if (obj.TryGetProperty("requiredCapabilities", out var caps) && caps.ValueKind == JsonValueKind.Array)
        {
            foreach (var cap in caps.EnumerateArray())
            {
                if (cap.ValueKind != JsonValueKind.String) continue;
                var value = cap.GetString() ?? string.Empty;
                if (!value.Equals("vision", StringComparison.OrdinalIgnoreCase) &&
                    !value.Equals("tools", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"技能 {id} 声明了不支持的能力：{value}");
                capabilities.Add(value.ToLowerInvariant());
            }
        }

        // 外部清单不得声明工具白名单以外的执行能力；工具集由 AiAgent.Core 固定。
        if (obj.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array &&
            tools.GetArrayLength() > 0)
            throw new InvalidOperationException($"技能 {id} 不允许声明工具列表");

        return new PromptSkill
        {
            Id = id,
            Name = name,
            Description = description,
            Kind = kind,
            SystemPromptAddendum = addendum,
            Groups = groups,
            RequiredCapabilities = capabilities,
            Enabled = enabled,
            Version = version,
        };
    }

    private static string? ReadString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
