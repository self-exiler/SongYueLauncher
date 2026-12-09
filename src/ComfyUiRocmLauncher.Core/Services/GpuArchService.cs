using System.Text.RegularExpressions;
using ComfyUiRocmLauncher.Core.Models;

namespace ComfyUiRocmLauncher.Core.Services;

/// <summary>
/// ROCm arch 内置映射（SRS FR-8.2）：PCI 设备 ID 优先，名称片段兜底。
/// </summary>
public sealed class GpuArchService
{
    // 静态字段初始化由运行时保证线程安全（等价于此前的 Lazy，少一层包装）。
    private static readonly GpuArchService Shared = new(EmbeddedJson.Load<GpuArchMapFile>(
        typeof(GpuArchService).Assembly, "Resources.gpu-arch-map.json", "gpu-arch-map.json"));

    private GpuArchService(GpuArchMapFile file)
    {
        Rules = file.Rules;
        Legacy = new HashSet<string>(file.Legacy, StringComparer.OrdinalIgnoreCase);
        Unavailable = new HashSet<string>(file.Unavailable, StringComparer.OrdinalIgnoreCase);
        Integrated = new HashSet<string>(file.Integrated, StringComparer.OrdinalIgnoreCase);
        PciArchitectures = file.PciDevices.SelectMany(pair => pair.Value.Select(id => (Id: id, Arch: pair.Key)))
            .ToDictionary(pair => pair.Id, pair => pair.Arch, StringComparer.OrdinalIgnoreCase);
    }

    private IReadOnlyList<GpuArchRule> Rules { get; }

    private HashSet<string> Legacy { get; }
    private HashSet<string> Unavailable { get; }
    private HashSet<string> Integrated { get; }
    private IReadOnlyDictionary<string, string> PciArchitectures { get; }
    private static readonly ArchInfo Unknown = new(null, false, false, null);
    private static readonly Regex AmdPciDevice = new(@"^PCI\\VEN_1002&DEV_([0-9a-f]{4})(?:&|$)", RegexOptions.IgnoreCase);

    /// <summary>进程内单例。</summary>
    public static GpuArchService Instance => Shared;

    public ArchInfo Map(string? gpuName, string? pnpDeviceId = null)
    {
        if (pnpDeviceId is not null)
        {
            var match = AmdPciDevice.Match(pnpDeviceId);
            if (match.Success && PciArchitectures.TryGetValue(match.Groups[1].Value, out var arch))
                return Describe(arch);
        }
        if (string.IsNullOrWhiteSpace(gpuName))
            return Unknown;

        var rule = Rules.FirstOrDefault(r =>
            gpuName.Contains(r.Match, StringComparison.OrdinalIgnoreCase));

        return rule is null ? Unknown : Describe(rule.Arch);
    }

    private ArchInfo Describe(string arch)
    {
        var legacy = Legacy.Contains(arch);
        var available = !Unavailable.Contains(arch);
        var template = !available ? null : arch.StartsWith("gfx120", StringComparison.Ordinal) ? "rdna4" :
            legacy || arch.StartsWith("gfx110", StringComparison.Ordinal) ? "rdna3" : "rdna12";
        return new(arch, legacy, available, template);
    }

    internal (string Name, ArchInfo Arch) Select(IReadOnlyList<AmdGpuAdapter> adapters) =>
        adapters.Select(gpu => (gpu.Name, Arch: Map(gpu.Name, gpu.PnpDeviceId)))
            .OrderByDescending(gpu => gpu.Arch.IsAvailable)
            .ThenByDescending(gpu => gpu.Arch.Known)
            .ThenBy(gpu => gpu.Arch.Arch is { } arch && Integrated.Contains(arch))
            .FirstOrDefault(("未知", Unknown));

    internal static bool IsRdna2(string? arch) => arch is { Length: 7 } &&
        arch.StartsWith("gfx103", StringComparison.OrdinalIgnoreCase) && arch[^1] is >= '0' and <= '6';
}
