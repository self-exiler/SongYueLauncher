using System.Text.RegularExpressions;

namespace ComfyUiRocmLauncher.Core.Services;

/// <summary>
/// 项目依赖清单过滤（SRS FR-8.6，适用于 requirements / manager_requirements / agent_requirements）：
/// 剔除由 ROCm 更新器管理的包；RDNA2 不让通用清单安装官方 comfy-kitchen。
/// </summary>
public static class RequirementsFilter
{
    private static readonly Regex KitchenLine = new(
        @"^\s*comfy[-_.]+kitchen(?=\s|\[|[=<>!~@;#]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static IEnumerable<string> Filter(IEnumerable<string> lines, bool preserveKitchen = false) =>
        lines.Where(line => !WheelService.IsTorchFamily(line) && !(preserveKitchen && KitchenLine.IsMatch(line)));

    /// <summary>读取并过滤依赖，写入唯一的派生临时文件；调用方负责在 finally 中清理。</summary>
    public static string WriteFilteredFile(string requirementsPath, string outputDir, bool preserveKitchen = false)
    {
        var lines = File.ReadAllLines(requirementsPath);
        var filtered = Filter(lines, preserveKitchen).ToArray();
        var stem = Path.GetFileNameWithoutExtension(requirementsPath);
        var target = Path.Combine(outputDir, $"{stem}_filtered_{Guid.NewGuid():N}.txt");
        try
        {
            using var writer = new StreamWriter(new FileStream(target, FileMode.CreateNew, FileAccess.Write));
            foreach (var line in filtered) writer.WriteLine(line);
        }
        catch
        {
            try { File.Delete(target); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
        return target;
    }
}
