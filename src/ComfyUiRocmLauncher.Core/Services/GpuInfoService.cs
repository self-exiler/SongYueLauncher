using System.Management;
using ComfyUiRocmLauncher.Core.Models;

namespace ComfyUiRocmLauncher.Core.Services;

/// <summary>
/// GPU 信息（SRS FR-1.3）：WMI 读 AMD 适配器名称与 PCI 标识。
/// </summary>
public static class GpuInfoService
{
    private static readonly Lazy<AmdGpuAdapter[]> CachedAdapters = new(QueryAmdAdapters);

    internal static IReadOnlyList<AmdGpuAdapter> GetAmdAdapters() => CachedAdapters.Value;

    private static AmdGpuAdapter[] QueryAmdAdapters()
    {
        if (!OperatingSystem.IsWindows()) return [];

        try
        {
            var adapters = new List<AmdGpuAdapter>();
            using var searcher = new ManagementObjectSearcher("SELECT Name,PNPDeviceID FROM Win32_VideoController");
            using var controllers = searcher.Get();
            foreach (var obj in controllers)
            {
                using var controller = obj;
                var name = controller["Name"]?.ToString();
                if (string.IsNullOrWhiteSpace(name)) continue;
                var pnpId = controller["PNPDeviceID"]?.ToString();
                if (pnpId?.StartsWith(@"PCI\VEN_1002&", StringComparison.OrdinalIgnoreCase) == true ||
                    name.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("ATI", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Radeon", StringComparison.OrdinalIgnoreCase))
                {
                    adapters.Add(new(name, pnpId));
                }
            }
            return adapters.ToArray();
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or NotSupportedException
            or System.Runtime.InteropServices.COMException)
        {
            return [];
        }
    }
}
