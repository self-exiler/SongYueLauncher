using System.Runtime.InteropServices;
using System.Text;

namespace ComfyUiRocmLauncher.GUI.Helpers;

/// <summary>
/// Windows DPAPI 凭据保护（SRS v3.5 FR-5.6）：以当前 Windows 用户身份加密 API Key，
/// 密文 Base64 后才写进 config.json；明文只在内存中的 AiApiOptions 里存在。
/// 用 crypt32 P/Invoke 而非 NuGet 包，保持 Core / GUI 零新增依赖。
/// </summary>
internal static class DpapiProtector
{
    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn, string szDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, uint dwFlags, out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, uint dwFlags, out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private const uint CryptprotectUiForbidden = 0x1;
    private const string DefaultDescription = "ComfyUiRocmLauncher AI API credential";
    public const string QqBotDescription = "ComfyUiRocmLauncher QQBot credential";

    /// <summary>明文 → DPAPI 密文（Base64）；空串原样返回。</summary>
    public static string Protect(string plain) => Protect(plain, DefaultDescription);

    public static string Protect(string plain, string description)
    {
        if (string.IsNullOrEmpty(plain)) return string.Empty;
        var bytes = Encoding.UTF8.GetBytes(plain);
        var input = default(DataBlob);
        var output = default(DataBlob);
        var buffer = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, buffer, bytes.Length);
            input.cbData = bytes.Length;
            input.pbData = buffer;
            if (!CryptProtectData(ref input, description, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    CryptprotectUiForbidden, out output))
            {
                throw new InvalidOperationException($"DPAPI 加密失败（Win32 {Marshal.GetLastWin32Error()}）。");
            }
            var cipher = new byte[output.cbData];
            Marshal.Copy(output.pbData, cipher, 0, output.cbData);
            return Convert.ToBase64String(cipher);
        }
        finally
        {
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
            if (output.pbData != IntPtr.Zero) LocalFree(output.pbData);
        }
    }

    /// <summary>DPAPI 密文 → 明文；密文损坏 / 换用户 / 换机时返回空串（按「未配置」处理，不抛异常）。</summary>
    public static string Unprotect(string cipher)
    {
        if (string.IsNullOrWhiteSpace(cipher)) return string.Empty;
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(cipher);
        }
        catch (FormatException)
        {
            return string.Empty;
        }

        var input = default(DataBlob);
        var output = default(DataBlob);
        var buffer = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, buffer, bytes.Length);
            input.cbData = bytes.Length;
            input.pbData = buffer;
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    CryptprotectUiForbidden, out output))
            {
                return string.Empty;
            }
            var plain = new byte[output.cbData];
            Marshal.Copy(output.pbData, plain, 0, output.cbData);
            return Encoding.UTF8.GetString(plain);
        }
        finally
        {
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
            if (output.pbData != IntPtr.Zero) LocalFree(output.pbData);
        }
    }
}
