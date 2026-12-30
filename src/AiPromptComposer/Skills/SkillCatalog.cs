using System.Text;
using AiPromptComposer.Contracts;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace AiPromptComposer.Skills;

/// <summary>
/// 技能加载器：不内置任何默认技能，只从外部技能根目录加载。
/// 约定目录结构：
///   &lt;root&gt;/generate/&lt;技能文件夹&gt;/SKILL.md   → 生图技能（Generation）
///   &lt;root&gt;/image_reverse/&lt;技能文件夹&gt;/SKILL.md → 识图技能（Read，需视觉能力）
/// 技能类型由所在子文件夹决定，不看 SKILL.md 里的 kind 字段。
/// 外部目录是不可信输入：限制文件大小/条数/字段长度，拒绝非法路径，禁止声明任意工具。
/// </summary>
public static class SkillCatalog
{
    public const string GenerationLane = "generate";
    public const string ReverseLane = "image_reverse";

    private const int MaxFileBytes = 512 * 1024;
    private const int MaxSkills = 64;
    private const int MaxAddendumChars = 64 * 1024;
    private const int MaxGroups = 16;

    /// <summary>
    /// 从外部技能根目录加载技能；目录缺失、子文件夹缺失或单个技能非法时返回可读警告，不回退任何内置清单。
    /// </summary>
    public static SkillCatalogResult Load(string? rootDirectory)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
            return new SkillCatalogResult([], "未配置外部 Skill 目录：请选择包含 generate 与 image_reverse 子文件夹的目录。");

        string root;
        try
        {
            root = Path.GetFullPath(rootDirectory);
            if (!Directory.Exists(root))
                return new SkillCatalogResult([], $"技能目录不存在：{root}。");
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new SkillCatalogResult([], $"技能目录路径非法：{ex.Message}。");
        }

        var skills = new List<PromptSkill>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var problems = new List<string>();

        LoadLane(root, GenerationLane, PromptSkillKind.Generation, skills, seen, problems);
        LoadLane(root, ReverseLane, PromptSkillKind.Read, skills, seen, problems);

        if (skills.Count > MaxSkills)
            return new SkillCatalogResult([], $"外部技能数量超过上限 {MaxSkills}。");

        if (skills.Count == 0 && problems.Count == 0)
            problems.Add($"未在 {GenerationLane} / {ReverseLane} 下发现可用技能（每个技能文件夹需包含 SKILL.md）");
        var warning = problems.Count > 0 ? string.Join("；", problems) : null;
        return new SkillCatalogResult(skills, warning);
    }

    private static void LoadLane(
        string root,
        string laneName,
        PromptSkillKind kind,
        List<PromptSkill> skills,
        HashSet<string> seen,
        List<string> problems)
    {
        var lanePath = Path.Combine(root, laneName);
        if (!Directory.Exists(lanePath))
        {
            problems.Add($"缺少 {laneName} 子文件夹");
            return;
        }

        var laneCount = 0;
        try
        {
            foreach (var dir in Directory.GetDirectories(lanePath).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                var skillFile = FindSkillMarkdown(dir);
                if (skillFile is null) continue;
                try
                {
                    EnsureInsideRoot(root, skillFile);
                    var skill = ParseMarkdownSkill(skillFile, Path.GetFileName(dir), kind);
                    if (!seen.Add(skill.Id))
                        throw new InvalidOperationException($"技能 id 重复：{skill.Id}");
                    skills.Add(skill);
                    laneCount++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    problems.Add($"{laneName}/{Path.GetFileName(dir)}：{ex.Message}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problems.Add($"扫描 {laneName} 失败：{ex.Message}");
            return;
        }

        if (laneCount == 0)
            problems.Add($"{laneName} 下没有可用技能");
    }

    /// <summary>在技能文件夹顶层查找 SKILL.md（大小写不敏感）。</summary>
    private static string? FindSkillMarkdown(string directory)
    {
        try
        {
            return Directory.EnumerateFiles(directory, "SKILL.md", SearchOption.TopDirectoryOnly)
                .FirstOrDefault(f => Path.GetFileName(f).Equals("SKILL.md", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// 解析 Agent Skills 风格的 SKILL.md：frontmatter 提供 id/name/description/version/enabled，
    /// 正文作为技能提示词追加到系统提示词；技能类型由所在 lane 决定；未声明分组，由模型按内容自行划分。
    /// </summary>
    internal static PromptSkill ParseMarkdownSkill(string filePath, string folderName, PromptSkillKind kind)
    {
        var info = new FileInfo(filePath);
        if (info.Length > MaxFileBytes) throw new InvalidOperationException("SKILL.md 文件过大");
        var (meta, body) = SplitFrontMatter(File.ReadAllText(filePath));

        var rawId = FirstNonEmpty(meta, "id", "name") ?? folderName;
        var id = NormalizeSkillId(rawId);
        if (id is null) throw new InvalidOperationException($"技能 id 非法：{rawId}");

        var name = ReadMeta(meta, "name") ?? id;
        if (name.Length > 120) name = name[..120];
        var description = ReadMeta(meta, "description") ?? string.Empty;
        if (description.Length > 600) description = description[..600];

        if (string.IsNullOrWhiteSpace(body))
            throw new InvalidOperationException("SKILL.md 正文为空");

        // 外部 Markdown 里的“输出代码块/读本地文件/运行脚本”等步骤在本模块不可执行；
        // 明确以元系统提示词的 JSON 契约与中英文成对词条为最高优先级，正文只贡献创作规则。
        var addendum = kind == PromptSkillKind.Read
            ? MarkdownReadAddendumPrefix + "\n\n" + body.Trim()
            : MarkdownAddendumPrefix + "\n\n" + body.Trim();
        if (addendum.Length > MaxAddendumChars)
            addendum = addendum[..(MaxAddendumChars - 16)].TrimEnd() + "\n\n…（已截断）";

        var enabled = !string.Equals(ReadMeta(meta, "enabled"), "false", StringComparison.OrdinalIgnoreCase);
        return new PromptSkill
        {
            Id = id,
            Name = name,
            Description = description,
            Kind = kind,
            SystemPromptAddendum = addendum,
            Groups = [],
            RequiredCapabilities = kind == PromptSkillKind.Read ? ["vision"] : [],
            Enabled = enabled,
            Version = ReadMeta(meta, "version") ?? "1.0",
            ResourceDirectory = Path.GetFullPath(Path.GetDirectoryName(filePath)!),
        };
    }

    private const string MarkdownAddendumPrefix =
        "以下技能说明用于确定提示词的风格、筛选、分组与输出形态（例如槽位顺序、质量词、负面词策略、tag 链与自然语言混合或整段描述）。"
        + "输出容器始终以本系统提示词的 JSON 契约与 en/zh 成对词条要求为准；每条 en/zh 字段采用 tag、短语还是自然语言句子/段落，以及它们的排列顺序，遵从技能说明。"
        + "技能说明中读取本地文件、运行脚本或输出 Markdown 代码块等步骤在本接口中不可执行，仅采纳其提示词创作规则。";

    private const string MarkdownReadAddendumPrefix =
        "以下技能说明用于确定读图反推的关注点与描述规则。"
        + "输出格式始终以本系统提示词的 JSON 契约与 en/zh 成对词条要求为准，描述字段可为短语或完整句子；"
        + "技能说明中读取本地文件、运行脚本或输出 Markdown 代码块等步骤在本接口中不可执行，仅采纳其识图创作规则。";

    /// <summary>拆分 YAML frontmatter（顶层 key: value，支持引号、块标量与续行）与正文。</summary>
    private static (Dictionary<string, string> Meta, string Body) SplitFrontMatter(string text)
    {
        var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var normalized = text.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n');
        if (lines.Length < 3 || lines[0].Trim() != "---") return (meta, normalized);

        var close = -1;
        for (var i = 1; i < lines.Length; i++)
        {
            if (lines[i].Trim() is "---" or "...") { close = i; break; }
        }
        if (close < 0) return (meta, normalized);

        var yaml = string.Join('\n', lines.Skip(1).Take(close - 1));
        if (!string.IsNullOrWhiteSpace(yaml))
        {
            var stream = new YamlStream();
            try
            {
                stream.Load(new StringReader(yaml));
            }
            catch (YamlException ex)
            {
                throw new InvalidOperationException($"frontmatter 不是合法 YAML：{ex.Message}");
            }

            if (stream.Documents.Count > 0 && stream.Documents[0].RootNode is YamlMappingNode map)
            {
                foreach (var (keyNode, valueNode) in map.Children)
                {
                    if (keyNode is not YamlScalarNode { Value: { } rawKey } || string.IsNullOrWhiteSpace(rawKey)) continue;
                    // 嵌套的映射/列表不是技能元数据，忽略；标量（含块标量折叠后的多行文本）取字符串值
                    if (valueNode is not YamlScalarNode scalar) continue;
                    meta[rawKey.Trim()] = scalar.Value?.Trim() ?? string.Empty;
                }
            }
        }

        var body = string.Join('\n', lines.Skip(close + 1)).Trim();
        return (meta, body);
    }

    private static string? FirstNonEmpty(Dictionary<string, string> meta, params string[] keys)
    {
        foreach (var key in keys)
        {
            var value = ReadMeta(meta, key);
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }
        return null;
    }

    private static string? ReadMeta(Dictionary<string, string> meta, string key) =>
        meta.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    private static string? NormalizeSkillId(string raw)
    {
        var sb = new StringBuilder();
        foreach (var c in raw.Trim())
        {
            if (char.IsLetterOrDigit(c) || c is '-' or '_') sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        var id = sb.ToString().Trim('-');
        return id.Length is >= 1 and <= 64 ? id : null;
    }

    private static void EnsureInsideRoot(string root, string file)
    {
        var full = Path.GetFullPath(file);
        var prefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("技能文件路径超出配置目录。");
    }
}