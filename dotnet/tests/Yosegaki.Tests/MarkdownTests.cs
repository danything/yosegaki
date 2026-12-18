using System.Text.Json;

namespace Yosegaki.Tests;

/// <summary>
/// 今のサーバ (marked + sanitize-html) の出力と突き合わせる。正解は dotnet/compare/markdown-golden.ts が書いた
/// markdown-golden.json。違いを認めたものは KnownDiffs に入れる
/// </summary>
[TestClass]
public sealed class MarkdownTests
{
    sealed record Golden(string Md, string Html, int Links, string HtmlImages);

    static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    static readonly Golden[] Cases = JsonSerializer.Deserialize<Golden[]>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "markdown-golden.json")), Options)!;

    // 認めた違い (鍵は Markdown を JSON にしたもの)。2 本目の PR の本文にも書いた
    static readonly HashSet<string> KnownDiffs =
    [
        // marked は裸のメールアドレスを mailto: のリンクにする。Markdig はしない
        JsonSerializer.Serialize("a@example.com"),
        // marked は ASCII でないドメインを自動リンクにしない。Markdig は Punycode にしてリンクにする
        JsonSerializer.Serialize("http://例え.jp/パス"),
        // 最後の行の末尾の空白を marked は残し、Markdig は落とす (表示は同じ)
        JsonSerializer.Serialize("line with trailing spaces   "),
    ];

    static IEnumerable<string> Mismatches(bool allowImages)
    {
        var markdown = new Markdown(new Settings { DbPath = ":memory:", Secret = "s", AllowImages = allowImages });
        foreach (var c in Cases)
        {
            var html = markdown.Render(c.Md);
            if (html != (allowImages ? c.HtmlImages : c.Html) || (!allowImages && Markdown.CountLinks(html) != c.Links))
                yield return $"{JsonSerializer.Serialize(c.Md)}\n  want {JsonSerializer.Serialize(allowImages ? c.HtmlImages : c.Html)}\n  got  {JsonSerializer.Serialize(html)}";
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void MatchesMarked(bool allowImages)
    {
        var unexpected = Mismatches(allowImages).Where(m => !KnownDiffs.Contains(m[..m.IndexOf('\n', StringComparison.Ordinal)])).ToList();
        Assert.IsEmpty(unexpected, string.Join("\n", unexpected));
    }
}
