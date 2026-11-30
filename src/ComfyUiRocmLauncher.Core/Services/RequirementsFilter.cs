using System.Text.RegularExpressions;

namespace ComfyUiRocmLauncher.Core.Services;

/// <summary>
/// 项目依赖清单过滤（SRS FR-8.6，适用于 requirements / manager_requirements / agent_requirements）：
/// 剔除 torch / torchvision / torchaudio 行（由 FR-8.5 单独管理）。
/// </summary>
public static class RequirementsFilter
{
    private static readonly Regex TorchLine = new(
        @"^\s*(torch|torchvision|torchaudio|rocm-sdk[-_][a-z0-9_-]+|amd-(?:torch|torchvision|torchaudio)[-_][a-z0-9_-]+)(?=\s|\[|[=<>!~@;#]|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>过滤掉 torch 系统行；其余（含空行/注释）原样保留。</summary>
    public static IEnumerable<string> Filter(IEnumerable<string> lines) =>
        lines.Where(line => !TorchLine.IsMatch(line));

    /// <summary>读取并过滤依赖，写入唯一的派生临时文件；调用方负责在 finally 中清理。</summary>
    public static string WriteFilteredFile(string requirementsPath, string outputDir)
    {
        var lines = File.ReadAllLines(requirementsPath);
        var filtered = Filter(lines).ToArray();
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
