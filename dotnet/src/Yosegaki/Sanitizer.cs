using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Yosegaki;

/// <summary>
/// HTML を許可リストで掃除する (src/lib/server/markdown.ts の sanitize-html の設定と同じ結果を出す)。
/// Markdig が出した HTML と、Markdown に混ぜられた生の HTML の両方が通る。
/// <list type="bullet">
/// <item>許可していないタグは外して中の文字は残す。script・style・textarea・option は中身ごと捨てる</item>
/// <item>属性はタグごとの許可リストだけ。href と src は http・https・mailto と相対 URL だけ</item>
/// <item>a には rel="nofollow noopener ugc" と target="_blank" を必ず付ける。input は checkbox だけを disabled で残す</item>
/// <item>文字は実体参照を戻してから &amp; &lt; &gt; だけを逃がす。属性の値は " も逃がす</item>
/// </list>
/// </summary>
public sealed partial class Sanitizer(bool allowImages)
{
    static readonly HashSet<string> BaseTags =
    [
        "p", "br", "a", "em", "strong", "del", "code", "pre", "blockquote", "ul", "ol", "li",
        "h1", "h2", "h3", "h4", "h5", "h6", "hr", "table", "thead", "tbody", "tr", "th", "td", "input",
    ];

    static readonly Dictionary<string, string[]> AllowedAttributes = new()
    {
        ["a"] = ["href", "title", "rel", "target"],
        ["code"] = ["class"],
        ["th"] = ["align"],
        ["td"] = ["align"],
        ["img"] = ["src", "alt", "title"],
        ["input"] = ["type", "checked", "disabled"],
    };

    // sanitize-html の既定の nonTextTags と selfClosing
    static readonly HashSet<string> NonTextTags = ["script", "style", "textarea", "option"];
    static readonly HashSet<string> SelfClosing = ["img", "br", "hr", "area", "base", "basefont", "input", "link", "meta"];
    // 閉じタグを持たない要素 (HTML の void elements)
    static readonly HashSet<string> Void = ["area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "track", "wbr"];

    readonly HashSet<string> allowedTags = allowImages ? [.. BaseTags, "img"] : BaseTags;

    // タグ・コメント・宣言。属性は 名前 / 名前=値 / 名前="値" / 名前='値'
    [GeneratedRegex("""<!--[\s\S]*?(?:-->|$)|<![^>]*>?|<\?[\s\S]*?(?:>|$)|<(/?)([A-Za-z][A-Za-z0-9-]*)((?:\s+[^\s"'>/=]+(?:\s*=\s*(?:"[^"]*"|'[^']*'|[^\s"'=<>`]+))?)*)\s*(/?)>""")]
    private static partial Regex TagPattern();

    [GeneratedRegex("""([^\s"'>/=]+)(?:\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s"'=<>`]+)))?""")]
    private static partial Regex AttributePattern();

    public string Sanitize(string html)
    {
        var output = new StringBuilder();
        // 開いているタグ。許可したものだけが閉じタグを書く
        var stack = new List<(string Name, bool Kept)>();
        var skipping = 0;
        var at = 0;
        foreach (Match m in TagPattern().Matches(html))
        {
            if (skipping == 0) Text(output, html[at..m.Index]);
            at = m.Index + m.Length;
            if (!m.Groups[2].Success) continue; // コメントと宣言は捨てる

            var name = m.Groups[2].Value.ToLowerInvariant();
            if (m.Groups[1].Value == "/")
            {
                var i = stack.FindLastIndex(t => t.Name == name);
                if (i < 0) continue;
                // 間に開いたままのものも閉じる (htmlparser2 と同じ)
                for (var j = stack.Count - 1; j >= i; j--) Close(output, stack[j], ref skipping);
                stack.RemoveRange(i, stack.Count - i);
                continue;
            }

            var attributes = new List<KeyValuePair<string, string>>();
            foreach (Match a in AttributePattern().Matches(m.Groups[3].Value))
            {
                var key = a.Groups[1].Value.ToLowerInvariant();
                var value = a.Groups[2].Success ? a.Groups[2].Value : a.Groups[3].Success ? a.Groups[3].Value : a.Groups[4].Value;
                // 同じ名前は最初のものが効く
                if (!attributes.Exists(x => x.Key == key)) attributes.Add(new(key, WebUtility.HtmlDecode(value)));
            }
            var kept = skipping == 0 && Open(output, ref name, attributes);
            if (NonTextTags.Contains(name)) skipping++;
            if (!Void.Contains(name) && m.Groups[4].Value != "/") stack.Add((name, kept));
            else if (NonTextTags.Contains(name)) skipping--;
        }
        if (skipping == 0) Text(output, html[at..]);
        for (var j = stack.Count - 1; j >= 0; j--) Close(output, stack[j], ref skipping);
        return output.ToString();
    }

    static void Close(StringBuilder output, (string Name, bool Kept) tag, ref int skipping)
    {
        if (NonTextTags.Contains(tag.Name)) skipping--;
        else if (tag.Kept && skipping == 0) output.Append("</").Append(tag.Name).Append('>');
    }

    bool Open(StringBuilder output, ref string name, List<KeyValuePair<string, string>> attributes)
    {
        // transformTags (markdown.ts と同じ)
        if (name == "a")
        {
            Set(attributes, "rel", "nofollow noopener ugc");
            Set(attributes, "target", "_blank");
        }
        else if (name == "input")
        {
            if (attributes.Find(x => x.Key == "type").Value == "checkbox") Set(attributes, "disabled", "");
            else
            {
                name = "span";
                attributes.Clear();
            }
        }
        if (!allowedTags.Contains(name)) return false;

        output.Append('<').Append(name);
        var allowed = AllowedAttributes.GetValueOrDefault(name) ?? [];
        foreach (var (key, raw) in attributes)
        {
            if (!allowed.Contains(key)) continue;
            var value = raw;
            if (key is "href" or "src" && NaughtyUrl(value)) continue;
            if (key == "class")
            {
                // code の class は language-* だけ
                value = string.Join(' ', value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(c => c.StartsWith("language-", StringComparison.Ordinal)));
                if (value.Length == 0) continue;
            }
            output.Append(' ').Append(key);
            if (value.Length > 0) output.Append("=\"").Append(Escape(value, attribute: true)).Append('"');
        }
        output.Append(SelfClosing.Contains(name) ? " />" : ">");
        return true;
    }

    static void Set(List<KeyValuePair<string, string>> attributes, string key, string value)
    {
        var i = attributes.FindIndex(x => x.Key == key);
        if (i < 0) attributes.Add(new(key, value));
        else attributes[i] = new(key, value);
    }

    /// <summary>許可していない scheme か (sanitize-html の naughtyHref)。scheme の無い相対 URL は通す</summary>
    static bool NaughtyUrl(string href)
    {
        // 制御文字と空白は scheme の判定の前に取り除く (java\tscript: などの抜け道を塞ぐ)
        var s = new string([.. href.Where(c => c > ' ' && c != '\u007f')]);
        var m = SchemePattern().Match(s);
        if (!m.Success) return false;
        return m.Groups[1].Value.ToLowerInvariant() is not ("http" or "https" or "mailto");
    }

    [GeneratedRegex("^([A-Za-z][A-Za-z0-9.+-]*):")]
    private static partial Regex SchemePattern();

    void Text(StringBuilder output, string raw)
    {
        if (raw.Length == 0) return;
        output.Append(Escape(WebUtility.HtmlDecode(raw), attribute: false));
    }

    static string Escape(string s, bool attribute)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
            sb.Append(c switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                '"' when attribute => "&quot;",
                _ => c.ToString(),
            });
        return sb.ToString();
    }
}
