using System.Text.RegularExpressions;

namespace ComfyUiRocmLauncher.Core.Services;

/// <summary>
/// 项目依赖清单过滤（SRS FR-8.6，适用于 requirements / manager_requirements / agent_requirements）：
/// 剔除由 ROCm 更新器管理的包；RDNA2 不让通用清单安装官方 comfy-kitchen。
/// </summary>
public static class RequirementsFilter
{
    private static readonly string[] ManagedPrefixes = ["rocm-", "amd-torch-", "amd-torchvision-", "amd-torchaudio-"];

    private static string PackageName(string nameOrSpec)
    {
        var text = nameOrSpec.Trim();
        var cut = text.IndexOfAny(['=', '[', ' ', '\t', '<', '>', ';', '!', '~', '@', '#']);
        return Regex.Replace(cut < 0 ? text : text[..cut], "[-_.]+", "-").ToLowerInvariant();
    }

    internal static bool IsKitchen(string name) => PackageName(name) == "comfy-kitchen";

    /// <summary>同一判定用于项目依赖过滤、间接依赖约束和并行环境的原包保留清单。</summary>
    public static bool IsProtected(string nameOrSpec, bool preserveKitchen = false)
    {
        var name = PackageName(nameOrSpec);
        return name is "rocm" or "torch" or "torchvision" or "torchaudio"
            || (preserveKitchen && name == "comfy-kitchen")
            || ManagedPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal));
    }

    public static IEnumerable<string> Filter(IEnumerable<string> lines, bool preserveKitchen = false)
    {
        var continued = false;
        var discard = false;
        foreach (var line in lines)
        {
            // 续行中的 --hash 属于同一条依赖，必须同留同删；保留其余物理行及相对 -r / -c。
            if (!continued) discard = IsProtected(line, preserveKitchen);
            if (!discard) yield return line;
            continued = line.TrimEnd().EndsWith('\\') && !line.TrimStart().StartsWith('#');
        }
    }

    /// <summary>读取并过滤依赖，写入唯一的派生临时文件；调用方负责在 finally 中清理。</summary>
    public static string WriteFilteredFile(string requirementsPath, string outputDir, bool preserveKitchen = false)
    {
        var filtered = Filter(File.ReadLines(requirementsPath), preserveKitchen);
        var stem = Path.GetFileNameWithoutExtension(requirementsPath);
        var target = Path.Combine(outputDir, $"{stem}_filtered_{Guid.NewGuid():N}.txt");
        var created = false;
        try
        {
            using var stream = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
            created = true;
            using var writer = new StreamWriter(stream);
            foreach (var line in filtered) writer.WriteLine(line);
        }
        catch
        {
            try { if (created) File.Delete(target); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
        return target;
    }
}
