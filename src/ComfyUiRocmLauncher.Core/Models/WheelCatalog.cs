namespace ComfyUiRocmLauncher.Core.Models;

/// <summary>专用轮子按 arch 的安装规则（SRS FR-8.6，wheel-catalog.json）。</summary>
public sealed class WheelArchRule
{
    /// <summary>命中架构；"*" 为兜底；支持逗号分隔多个值与前缀通配（如 gfx103*）。</summary>
    public string Arch { get; set; } = "*";
    /// <summary>GitHub 仓库（默认 releases/latest 动态解析）。</summary>
    public string? GhRepo { get; set; }
    /// <summary>钉死 release tag：设置时按 /releases/tags/{tag} 解析而非 latest——
    /// 上游 latest 未必是可用版本（如 0xDELUXA/flash-attention 的 latest 是 v3，作者实际用 v2.8.4）。</summary>
    public string? Tag { get; set; }
    /// <summary>release 资产名匹配子串。</summary>
    public string? AssetMatch { get; set; }
    public bool UseGhMirror { get; set; }

    public WheelArchRule Clone() => new()
    {
        Arch = Arch,
        GhRepo = GhRepo,
        Tag = Tag,
        AssetMatch = AssetMatch,
        UseGhMirror = UseGhMirror,
    };
}

/// <summary>内置专用轮子清单条目，同时复用为用户可编辑列表（envUpdate.specialWheels）的条目结构。</summary>
public sealed class WheelCatalogEntry
{
    public string Key { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    /// <summary>可选组件：失败仅警告跳过。</summary>
    public bool Optional { get; set; }
    /// <summary>版本号不变需强制重装（对应 uv pip install --force-reinstall --no-deps，不连带改动 torch 等依赖）。</summary>
    public bool ForceReinstall { get; set; }
    /// <summary>无 archRules 时的固定 PyPI 规格或 whl URL。</summary>
    public string? Spec { get; set; }
    /// <summary>
    /// 条目级适用架构过滤（逗号/分号/空格分隔，支持 gfx103* 通配；null/空/"*" = 全部架构）。
    /// 在 ResolveFor 之前判定，适用于 Spec 与 GitHub 两种条目。
    /// </summary>
    public string? Archs { get; set; }
    public List<WheelArchRule> ArchRules { get; set; } = new();

    public WheelCatalogEntry Clone() => new()
    {
        Key = Key,
        DisplayName = DisplayName,
        Optional = Optional,
        ForceReinstall = ForceReinstall,
        Spec = Spec,
        Archs = Archs,
        ArchRules = ArchRules.Select(r => r.Clone()).ToList(),
    };

    /// <summary>
    /// 条目是否适用于当前显卡 arch：先过条目级 Archs 过滤（若填写），
    /// 再看是否有可用规则（无 ArchRules 时视为通用 Spec；Spec 非空时允许作为兜底）。
    /// </summary>
    public bool MatchesArch(string? arch)
    {
        var tokens = SplitArchTokens(Archs).ToArray();
        if (tokens.Length > 0 && !tokens.Any(t => ArchTokenMatches(t, arch))) return false;
        if (ArchRules.Count == 0 || Spec is not null) return true;
        return ResolveFor(arch) is not null;
    }

    /// <summary>解析指定 arch 命中的规则：精确匹配优先，其次按通配前缀长度从长到短（如 gfx103* 优于 *）。</summary>
    public WheelArchRule? ResolveFor(string? arch)
    {
        if (ArchRules.Count == 0) return null;

        // 1) 字面精确匹配（无 * 的 token）
        if (arch is not null)
        {
            var exact = ArchRules.FirstOrDefault(r => SplitArchTokens(r.Arch).Any(t =>
                !t.Contains('*') && string.Equals(t, arch, StringComparison.OrdinalIgnoreCase)));
            if (exact is not null) return exact;
        }

        // 2) 通配匹配（含 "*" 兜底）：按非星号字面长度降序，保证 gfx103* 先于 "*" 命中
        return ArchRules
            .Select(r => new { Rule = r, BestLen = SplitArchTokens(r.Arch).Where(t => t.Contains('*')).Select(t =>
                ArchTokenMatches(t, arch) ? t.Count(c => c != '*') : -1).DefaultIfEmpty(-1).Max() })
            .Where(x => x.BestLen >= 0)
            .OrderByDescending(x => x.BestLen)
            .Select(x => x.Rule)
            .FirstOrDefault();
    }

    /// <summary>把 Arch / Archs 字符串拆成非空 token（支持逗号、分号、空白分隔）。</summary>
    public static IEnumerable<string> SplitArchTokens(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return Enumerable.Empty<string>();
        return value.Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    /// <summary>单个 arch token 匹配：支持 "*" 兜底与前/后缀通配（如 gfx103*）。</summary>
    public static bool ArchTokenMatches(string token, string? arch)
    {
        token = token.Trim();
        if (token.Length == 0) return false;
        if (token == "*") return true;
        if (string.IsNullOrWhiteSpace(arch)) return false;

        var startsStar = token.StartsWith('*');
        var endsStar = token.EndsWith('*');
        var core = token.Trim('*');
        if (core.Length == 0) return true;
        if (startsStar && endsStar) return arch.Contains(core, StringComparison.OrdinalIgnoreCase);
        if (endsStar) return arch.StartsWith(core, StringComparison.OrdinalIgnoreCase);
        if (startsStar) return arch.EndsWith(core, StringComparison.OrdinalIgnoreCase);
        return string.Equals(token, arch, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>wheel-catalog.json 根结构。</summary>
public sealed class WheelCatalogFile
{
    public int Version { get; set; }
    public string Updated { get; set; } = string.Empty;
    public List<WheelCatalogEntry> Wheels { get; set; } = new();
}
