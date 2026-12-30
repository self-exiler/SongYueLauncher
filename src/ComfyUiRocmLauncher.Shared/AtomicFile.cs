using System.Text;

namespace ComfyUiRocmLauncher.Shared;

/// <summary>
/// 原子写文件：先写同目录临时文件，再 File.Move 覆盖目标，读者要么看到旧内容、要么看到新内容，
/// 不会读到半截文件（SRS NFR-3）。
/// 临时文件名统一为 目标名 + 唯一 GUID + .tmp，与 AppDataCleaner 清理的残留形态一致；
/// 只清理本次自己创建的临时文件，绝不触碰目录里已有的同名 .tmp。
/// </summary>
public static class AtomicFile
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>把文本原子写入 path；异常原样抛回调用方，临时文件在 finally 中清理。</summary>
    public static void WriteAllText(string path, string content)
    {
        var temp = NewTempPath(path);
        try
        {
            File.WriteAllText(temp, content, Utf8NoBom);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    /// <summary>把多行文本原子写入 path（每行以换行结尾）；异常原样抛回调用方。</summary>
    public static void WriteAllLines(string path, IEnumerable<string> lines)
    {
        var temp = NewTempPath(path);
        try
        {
            File.WriteAllLines(temp, lines, Utf8NoBom);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    private static string NewTempPath(string path) => path + "." + Guid.NewGuid().ToString("N") + ".tmp";

    private static void TryDelete(string temp)
    {
        try
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 临时文件删不掉不影响已完成的替换，交给 AppDataCleaner 下次清理。
        }
    }
}
