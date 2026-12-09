using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ComfyUiRocmLauncher.Core.Models;

/// <summary>专用轮子按 arch 的安装规则（SRS FR-8.6，wheel-catalog.json）。</summary>
public sealed class WheelArchRule : IJsonOnDeserialized
{
    /// <summary>精确架构、架构前缀（如 gfx103*）或兜底 "*"。</summary>
    public string Arch { get; set; } = "*";
    /// <summary>GitHub 仓库（默认 releases/latest 动态解析）。</summary>
    public string? GhRepo { get; set; }
    /// <summary>钉死 release tag：设置时按 /releases/tags/{tag} 解析而非 latest——
    /// 上游 latest 未必是可用版本（如 0xDELUXA/flash-attention 的 latest 是 v3，作者实际用 v2.8.4）。</summary>
    public string? Tag { get; set; }
    /// <summary>release 资产名匹配子串。</summary>
    public string? AssetMatch { get; set; }
    public bool UseGhMirror { get; set; }
    /// <summary>不使用 GitHub Release 时的 PyPI 规格、.whl URL 或文件路径。</summary>
    public string? Spec { get; set; }

    public bool HasValidSource() => GhRepo is not null
        ? IsGitHubRepository(GhRepo)
        : IsInstallTarget(Spec);

    internal static bool IsGitHubRepository(string value) =>
        Regex.IsMatch(value, @"\A[A-Za-z0-9][A-Za-z0-9-]*/[A-Za-z0-9_.-]+\z") &&
        !value.EndsWith("/.", StringComparison.Ordinal) && !value.EndsWith("/..", StringComparison.Ordinal);

    internal static bool IsInstallTarget(string? value) =>
        !string.IsNullOrWhiteSpace(value) && !value.TrimStart().StartsWith('-') && !value.Any(char.IsControl);

    void IJsonOnDeserialized.OnDeserialized()
    {
        Arch = string.IsNullOrWhiteSpace(Arch) ? "*" : Arch.Trim();
    }
}

/// <summary>专用轮子清单条目。</summary>
public sealed class WheelCatalogEntry : IJsonOnDeserialized
{
    public string Key { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    /// <summary>可选组件：失败仅警告跳过。</summary>
    public bool Optional { get; set; }
    /// <summary>版本号不变需强制重装。</summary>
    public bool ForceReinstall { get; set; }
    /// <summary>旧清单的通用规格；新编辑项统一使用 ArchRules。</summary>
    public string? Spec { get; set; }
    public List<WheelArchRule> ArchRules { get; set; } = new();

    public IEnumerable<WheelArchRule> Sources()
    {
        foreach (var rule in ArchRules) yield return rule;
        if (!string.IsNullOrWhiteSpace(Spec) && ArchRules.All(rule => rule.Arch != "*"))
            yield return new WheelArchRule { Spec = Spec };
    }

    /// <summary>解析指定 arch 命中的规则：精确匹配优先，其次最长前缀，最后 "*"。</summary>
    public WheelArchRule? ResolveFor(string? arch)
    {
        var exact = arch is null ? null : ArchRules.FirstOrDefault(r =>
            r.Arch != "*" &&
            string.Equals(r.Arch, arch, StringComparison.OrdinalIgnoreCase));
        var family = arch is null ? null : ArchRules
            .Where(r => r.Arch.Length > 1 && r.Arch.EndsWith('*') &&
                arch.StartsWith(r.Arch[..^1], StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => r.Arch.Length)
            .FirstOrDefault();
        return exact ?? family ?? Sources().FirstOrDefault(r => r.Arch == "*");
    }

    void IJsonOnDeserialized.OnDeserialized()
    {
        Key ??= string.Empty;
        DisplayName = string.IsNullOrWhiteSpace(DisplayName) ? Key : DisplayName;
        ArchRules ??= new();
        ArchRules.RemoveAll(rule => rule is null);
    }
}

/// <summary>wheel-catalog.json 根结构。</summary>
public sealed class WheelCatalogFile : IJsonOnDeserialized
{
    public int Version { get; set; }
    public string Updated { get; set; } = string.Empty;
    public List<WheelCatalogEntry> Wheels { get; set; } = new();

    void IJsonOnDeserialized.OnDeserialized()
    {
        Wheels ??= new();
        Wheels.RemoveAll(wheel => wheel is null);
    }
}
