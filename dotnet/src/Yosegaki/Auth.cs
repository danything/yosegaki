using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Yosegaki;

/// <summary>訪問者と管理者の見分け (src/lib/server/auth.ts と同じ値を作る)</summary>
public sealed class Auth(Settings settings)
{
    public static string Sha256Hex(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>X-Visitor ヘッダの値をそのまま保存しないためのハッシュ。値はウィジェットが作った乱数なので形だけ確かめる</summary>
    public static string? VisitorHash(string? visitor)
    {
        if (string.IsNullOrEmpty(visitor) || visitor.Length is < 8 or > 64) return null;
        foreach (var c in visitor)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '-')) return null;
        return Sha256Hex($"visitor:{visitor}");
    }

    /// <summary>レート制限用。IP をそのまま残さない</summary>
    public string IpHash(string ip) => Sha256Hex($"{settings.Secret}:ip:{ip}");

    /// <summary>Gravatar 用</summary>
    public static string EmailHash(string email) => Sha256Hex(Http.JsTrim(email).ToLowerInvariant());

    string Sign(string payload) =>
        Base64Url.EncodeToString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(settings.Secret), Encoding.UTF8.GetBytes(payload)));

    /// <summary>管理者トークン。&lt;有効期限 (ミリ秒)&gt;.&lt;署名&gt;。状態を持たないので DB は要らない</summary>
    public string IssueAdminToken(long expiresAtMs)
    {
        var payload = expiresAtMs.ToString(CultureInfo.InvariantCulture);
        return $"{payload}.{Sign($"admin:{payload}")}";
    }

    public bool VerifyAdminToken(string? token, long nowMs)
    {
        if (string.IsNullOrEmpty(token)) return false;
        var dot = token.IndexOf('.', StringComparison.Ordinal);
        if (dot <= 0) return false;
        var payload = token[..dot];
        if (!payload.All(char.IsAsciiDigit)
            || !long.TryParse(payload, NumberStyles.None, CultureInfo.InvariantCulture, out var exp)
            || exp < nowMs) return false;
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(token[(dot + 1)..]),
            Encoding.UTF8.GetBytes(Sign($"admin:{payload}")));
    }
}
