using System.Buffers.Text;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Yosegaki;

/// <summary>
/// ウィジェットの生成物を配る (src/lib/server/asset.ts)。起動時に読み込み、圧縮は最初に要求されたときに一度だけ作る
/// (前段のプロキシは圧縮しない)。他のオリジンから import() で読まれるので CORS を許す。
/// <list type="bullet">
/// <item>entry: 埋め込み先の HTML が固定の URL で指すもの (embed.js, widget.css)</item>
/// <item>revalidate: 毎回 ETag で確かめさせるもの (embed/app.js。古い embed.js の逃げ道)</item>
/// <item>immutable: ファイル名にハッシュが入っているもの (embed/*-&lt;hash&gt;.js)</item>
/// </list>
/// </summary>
public sealed class Asset
{
    public enum Policy { Entry, Revalidate, Immutable }

    readonly byte[] raw;
    readonly string type;
    readonly string cacheControl;
    readonly string hash;
    readonly Lazy<byte[]?> br;
    readonly Lazy<byte[]?> gzip;

    public Asset(byte[] content, string type, Policy policy)
    {
        raw = content;
        this.type = type;
        cacheControl = policy switch
        {
            Policy.Entry => "public, max-age=300, stale-while-revalidate=86400",
            Policy.Revalidate => "public, no-cache",
            _ => "public, max-age=31536000, immutable",
        };
        hash = Base64Url.EncodeToString(SHA1.HashData(content))[..16];
        br = new(() => Smaller(Brotli(raw)));
        gzip = new(() => Smaller(Gzip(raw)));
    }

    // 圧縮しても小さくならなければ使わない
    byte[]? Smaller(byte[] encoded) => encoded.Length < raw.Length ? encoded : null;

    static byte[] Brotli(byte[] data)
    {
        // node の BROTLI_MAX_QUALITY (11) と既定の窓 (22)
        using var encoder = new BrotliEncoder(11, 22);
        var buffer = new byte[BrotliEncoder.GetMaxCompressedLength(data.Length)];
        encoder.Compress(data, buffer, out _, out var written, isFinalBlock: true);
        return buffer[..written];
    }

    static byte[] Gzip(byte[] data)
    {
        using var output = new MemoryStream();
        using (var gz = new GZipStream(output, new ZLibCompressionOptions { CompressionLevel = 9 }))
            gz.Write(data);
        return output.ToArray();
    }

    /// <summary>Accept-Encoding から使える圧縮を選ぶ。br を優先し、q=0 は断られたものとみなす</summary>
    public static string? PickEncoding(string? header)
    {
        if (string.IsNullOrEmpty(header)) return null;
        var accepted = new HashSet<string>();
        foreach (var part in header.ToLowerInvariant().Split(','))
        {
            var pieces = part.Trim().Split(';');
            var q = pieces.Skip(1).Select(p => p.Trim()).FirstOrDefault(p => p.StartsWith("q=", StringComparison.Ordinal));
            if (q is not null && double.TryParse(q[2..], System.Globalization.CultureInfo.InvariantCulture, out var v) && v == 0) continue;
            accepted.Add(pieces[0].Trim());
        }
        return accepted.Contains("br") ? "br" : accepted.Contains("gzip") ? "gzip" : null;
    }

    /// <summary>If-None-Match がこの ETag (か *) を含むか。弱い比較 (W/ は無視)</summary>
    static bool Matches(string? header, string etag) =>
        header is not null && header.Split(',').Select(t => t.Trim()).Select(t => t.StartsWith("W/", StringComparison.Ordinal) ? t[2..] : t).Any(t => t == etag || t == "*");

    public IResult Serve(HttpRequest request)
    {
        var accepted = PickEncoding(request.Headers.AcceptEncoding);
        var body = accepted switch { "br" => br.Value, "gzip" => gzip.Value, _ => null };
        var enc = body is null ? null : accepted;
        // 表現 (圧縮のしかた) ごとに別の ETag にする
        var etag = enc is null ? $"\"{hash}\"" : $"\"{hash}-{enc}\"";
        var h = request.HttpContext.Response.Headers;
        h.CacheControl = cacheControl;
        h.AccessControlAllowOrigin = "*";
        h.Vary = "Accept-Encoding";
        h.ETag = etag;
        if (Matches(request.Headers.IfNoneMatch, etag))
        {
            h.ContentType = type;
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }
        if (enc is not null) h.ContentEncoding = enc;
        return Results.Bytes(body ?? raw, type);
    }

    /// <summary>widget-dist/ と widget.css を読む。embed/ のファイル名で引く表を返す</summary>
    public static (Asset? Entry, Asset? Css, Dictionary<string, Asset> Files) Load(string dir)
    {
        const string js = "text/javascript; charset=utf-8";
        Asset? Read(string path, string type, Policy policy) =>
            File.Exists(path) ? new Asset(File.ReadAllBytes(path), type, policy) : null;
        var files = new Dictionary<string, Asset>();
        var embed = Path.Combine(dir, "embed");
        if (Directory.Exists(embed))
            foreach (var path in Directory.EnumerateFiles(embed, "*.js"))
            {
                var name = Path.GetFileName(path);
                files[name] = new Asset(File.ReadAllBytes(path), js, name == "app.js" ? Policy.Revalidate : Policy.Immutable);
            }
        return (Read(Path.Combine(dir, "embed.js"), js, Policy.Entry), Read(Path.Combine(dir, "widget.css"), "text/css; charset=utf-8", Policy.Entry), files);
    }
}
