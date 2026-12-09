namespace ComfyUiRocmLauncher.Core.Models;

/// <summary>显卡名称片段 → arch（PCI ID 未命中时兜底）。</summary>
public sealed class GpuArchRule
{
    public string Match { get; set; } = string.Empty;
    public string Arch { get; set; } = string.Empty;
}

internal sealed record AmdGpuAdapter(string Name, string? PnpDeviceId);

/// <summary>arch 解析结果。</summary>
public sealed record ArchInfo(string? Arch, bool IsLegacy, bool IsAvailable, string? TemplateId)
{
    public bool Known => Arch is not null;
}

/// <summary>gpu-arch-map.json 根结构。</summary>
public sealed class GpuArchMapFile
{
    public List<string> Legacy { get; set; } = new();
    public List<string> Unavailable { get; set; } = new();
    public List<string> Integrated { get; set; } = new();
    public Dictionary<string, string[]> PciDevices { get; set; } = new();
    public List<GpuArchRule> Rules { get; set; } = new();
}
