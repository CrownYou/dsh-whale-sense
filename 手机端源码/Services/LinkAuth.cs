using System.Security.Cryptography;
using System.Text;

namespace MauiApp1.Services;

/// <summary>
/// 连接密码：手机和电脑都算「密码的 SHA-256」，线上只传哈希，不传明文。
///
/// 说明：UDP 是明文协议，拿到这个哈希的人可以重放（和密码本身一样能连）。
/// 它的用途是「防止别人误入」，不是对抗抓包攻击。
/// </summary>
public static class LinkAuth
{
    /// <summary>空密码 = 不设防。返回 null 表示不需要校验。</summary>
    public static string? Hash(string? password)
    {
        if (string.IsNullOrWhiteSpace(password))
        {
            return null;
        }

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(password.Trim()));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public static bool Matches(string? expectedHash, string? token)
    {
        if (string.IsNullOrEmpty(expectedHash))
        {
            return true;
        }

        return !string.IsNullOrEmpty(token) &&
               string.Equals(expectedHash, token.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}
