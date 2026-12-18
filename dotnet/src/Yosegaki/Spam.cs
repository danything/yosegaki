namespace Yosegaki;

/// <summary>
/// 投稿を公開するか承認待ちにするか (src/lib/server/spam.ts)。管理者は常に公開。
/// bot の遮断は Turnstile とハニーポットの仕事で、ここは人間の投稿の振り分け
/// </summary>
public static class Spam
{
    public static string DecideStatus(string bodyMd, string bodyHtml, bool admin, Settings rules)
    {
        if (admin) return "approved";
        if (rules.Moderation == "all") return "pending";
        var lower = bodyMd.ToLowerInvariant();
        if (rules.BlockWords.Any(w => lower.Contains(w.ToLowerInvariant(), StringComparison.Ordinal))) return "pending";
        if (rules.Moderation == "links" && Markdown.CountLinks(bodyHtml) > rules.MaxLinks) return "pending";
        return "approved";
    }
}
