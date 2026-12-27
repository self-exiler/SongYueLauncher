using System.Security.Cryptography;
using System.Text;

namespace ComfyUiRocmLauncher.GUI.Helpers;

/// <summary>
/// Windows DPAPI 凭据保护（SRS v3.5 FR-5.6）：以当前 Windows 用户身份加密 API Key，
/// 密文 Base64 后才写进 config.json；明文只在内存中的 AiApiOptions 里存在。
/// 底层改用微软官方 <see cref="ProtectedData"/>（CurrentUser 作用域、无附加熵），
/// 与旧版 CryptProtectData(CurrentUser, 无熵) 产生的既有密文完全互通，落盘配置无需迁移。
/// </summary>
internal static class DpapiProtector
{
    private const string DefaultDescription = "ComfyUiRocmLauncher AI API credential";

    /// <summary>QQ 机器人凭据的旧版说明串；DPAPI 密文不参与加解密，保留常量仅为兼容调用方签名。</summary>
    public const string QqBotDescription = "ComfyUiRocmLauncher QQBot credential";

    /// <summary>明文 → DPAPI 密文（Base64）；空串原样返回。</summary>
    public static string Protect(string plain) => Protect(plain, DefaultDescription);

    /// <param name="plain">待加密明文。</param>
    /// <param name="description">旧版写入 DPAPI 描述字段的提示串；<see cref="ProtectedData"/> 不存储描述，仅保留签名兼容。</param>
    public static string Protect(string plain, string description)
    {
        if (string.IsNullOrEmpty(plain)) return string.Empty;
        _ = description;
        try
        {
            var cipher = ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), optionalEntropy: null, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(cipher);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidOperationException($"DPAPI 加密失败（{ex.Message}）。", ex);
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

        try
        {
            var plain = ProtectedData.Unprotect(bytes, optionalEntropy: null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException or ArgumentException)
        {
            return string.Empty;
        }
    }
}