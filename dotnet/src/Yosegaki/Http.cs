using System.Globalization;

namespace Yosegaki;

/// <summary>API のエラー。{error, message} の JSON 1 種類に揃えて返す (src/lib/server/http.ts)</summary>
public sealed class ApiException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

public static partial class Http
{
    static ApiException BadRequest(string message) => new(400, "bad_request", message);

    public static string Str(string? value, int max, string name, bool required = false)
    {
        if (value is null)
            return required ? throw BadRequest($"{name} は必須") : "";
        var trimmed = JsTrim(value);
        if (required && trimmed.Length == 0) throw BadRequest($"{name} は必須");
        // JS の length と同じく UTF-16 の単位で数える
        if (trimmed.Length > max) throw BadRequest($"{name} は {max} 文字まで");
        return trimmed;
    }

    /// <summary>JS の String#trim。.NET の Trim と違い U+FEFF を落とし、U+0085 などは残す</summary>
    internal static string JsTrim(string s)
    {
        static bool Space(char c) => c is '\t' or '\n' or '\v' or '\f' or '\r' or ' ' or '\u00a0' or '\u1680'
            or (>= '\u2000' and <= '\u200a') or '\u2028' or '\u2029' or '\u202f' or '\u205f' or '\u3000' or '\ufeff';
        var start = 0;
        var end = s.Length;
        while (start < end && Space(s[start])) start++;
        while (end > start && Space(s[end - 1])) end--;
        return s[start..end];
    }

    /// <summary>
    /// スレッドの鍵。http(s) の URL に限り、クエリと hash は落として正規化する。
    /// 許可していないオリジンの URL ではスレッドを立てられないし、読めない
    /// </summary>
    public static string PageKey(string? value, string self, Func<string, bool> allow)
    {
        var raw = Str(value, 2000, "page", true);
        // http(s) の URL では、クエリより前の \ は / と同じ (Uri はそうしないので先に直す)
        var queryAt = raw.IndexOfAny(['?', '#']);
        var forUri = queryAt < 0 ? raw.Replace('\\', '/') : string.Concat(raw[..queryAt].Replace('\\', '/'), raw[queryAt..]);
        if (!Uri.TryCreate(forUri, UriKind.Absolute, out var url) || (url.Scheme != "http" && url.Scheme != "https"))
            throw BadRequest("page は http(s) の URL");
        // 国際化ドメインは JS の URL と同じく punycode で比べる
        var host = url.HostNameType == UriHostNameType.Dns ? url.IdnHost : url.Host;
        var origin = $"{url.Scheme}://{host}{(url.IsDefaultPort ? "" : $":{url.Port}")}";
        if (origin != self && !allow(origin))
            throw BadRequest("page はこのサイトの URL ではない");
        var user = url.UserInfo.Length > 0 ? $"{url.UserInfo}@" : "";
        return $"{url.Scheme}://{user}{host}{(url.IsDefaultPort ? "" : $":{url.Port}")}{WhatwgPath(raw)}";
    }

    /// <summary>
    /// 鍵は今の DB に JS の URL#href で入っている。.NET の Uri は %7E を ~ に戻したり %e6 を %E6 にしたりして
    /// 別の鍵になるので、パスだけは WHATWG URL の決まりで自前で組む (今ある %XX はそのまま、ドットの段を畳む、
    /// path percent-encode set と ASCII の外だけを UTF-8 で逃がす)
    /// </summary>
    internal static string WhatwgPath(string raw)
    {
        // WHATWG は URL のどこにあってもタブと改行を捨てる
        raw = raw.Replace("\t", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal).Replace("\r", "", StringComparison.Ordinal);
        var start = raw.IndexOf("//", StringComparison.Ordinal) + 2;
        // http(s) では \ も / と同じ
        var pathStart = raw.IndexOfAny(['/', '\\', '?', '#'], start);
        if (pathStart < 0 || raw[pathStart] is '?' or '#') return "/";
        var end = raw.IndexOfAny(['?', '#'], pathStart);
        var path = (end < 0 ? raw[pathStart..] : raw[pathStart..end]).Replace('\\', '/');

        var output = new List<string>();
        var segments = path[1..].Split('/');
        for (var i = 0; i < segments.Length; i++)
        {
            var s = segments[i];
            var last = i == segments.Length - 1;
            if (s is ".." || s.Equals("%2e%2e", StringComparison.OrdinalIgnoreCase) || s.Equals(".%2e", StringComparison.OrdinalIgnoreCase) || s.Equals("%2e.", StringComparison.OrdinalIgnoreCase))
            {
                if (output.Count > 0) output.RemoveAt(output.Count - 1);
                if (last) output.Add("");
            }
            else if (s is "." || s.Equals("%2e", StringComparison.OrdinalIgnoreCase))
            {
                if (last) output.Add("");
            }
            else output.Add(s);
        }

        var sb = new System.Text.StringBuilder();
        Span<byte> utf8 = stackalloc byte[4];
        foreach (var segment in output)
        {
            sb.Append('/');
            foreach (var rune in segment.EnumerateRunes())
            {
                var v = rune.Value;
                if (v is <= 0x20 or 0x22 or 0x23 or 0x3C or 0x3E or 0x3F or 0x5E or 0x60 or 0x7B or 0x7D or >= 0x7F)
                {
                    var n = rune.EncodeToUtf8(utf8);
                    foreach (var b in utf8[..n]) sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
                }
                else sb.Append((char)v);
            }
        }
        return sb.Length == 0 ? "/" : sb.ToString();
    }

    /// <summary>JS の Number(string) と同じ読み方 (前後の空白・空なら 0・0x/0o/0b・指数表記・Infinity)。読めなければ NaN</summary>
    internal static double JsNumber(string value)
    {
        var s = JsTrim(value);
        if (s.Length == 0) return 0;
        if (s.Length > 2 && s[0] == '0' && (s[1] | 0x20) is 'x' or 'o' or 'b')
        {
            var radix = (s[1] | 0x20) switch { 'x' => 16, 'o' => 8, _ => 2 };
            double v = 0;
            foreach (var ch in s[2..])
            {
                var d = char.IsAsciiDigit(ch) ? ch - '0' : char.IsAsciiLetter(ch) ? (ch | 0x20) - 'a' + 10 : 99;
                if (d >= radix) return double.NaN;
                v = v * radix + d;
            }
            return v;
        }
        if (s is "Infinity" or "+Infinity") return double.PositiveInfinity;
        if (s is "-Infinity") return double.NegativeInfinity;
        // .NET は "NaN" や "∞" も読むので、数字・符号・点・指数だけに絞ってから読む
        foreach (var ch in s)
            if (!(char.IsAsciiDigit(ch) || ch is '+' or '-' or '.' or 'e' or 'E')) return double.NaN;
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : double.NaN;
    }

    /// <summary>JS の Number.isInteger</summary>
    internal static bool IsInteger(double n) => double.IsFinite(n) && n == Math.Floor(n);

    public static long IntParam(string? value, long fallback, long min, long max)
    {
        if (string.IsNullOrEmpty(value)) return fallback;
        var n = JsNumber(value);
        if (!IsInteger(n)) throw BadRequest("数値で指定する");
        return (long)Math.Min(max, Math.Max(min, n));
    }

    public static long IdParam(string value)
    {
        var n = JsNumber(value);
        if (!IsInteger(n) || n <= 0 || n >= long.MaxValue) throw new ApiException(404, "not_found", "見つからない");
        return (long)n;
    }

    /// <summary>Number.MAX_SAFE_INTEGER</summary>
    public const long MaxSafeInteger = 9007199254740991;
}
