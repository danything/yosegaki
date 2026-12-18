namespace Yosegaki;

public sealed record Health(bool Ok, string Version);
public sealed record ErrorBody(string Error, string Message);
/// <summary>SvelteKit の error() が JSON で返す形</summary>
public sealed record KitError(int Status, string Message);
public sealed record CommentEnvelope(PublicComment Comment);
public sealed record FeedBody(List<PublicComment> Comments, long? NextBefore);
public sealed record AdminMe(bool Admin, string? Name);

/// <summary>ウィジェットが最初に読む公開設定</summary>
public sealed record ConfigBody(
    string SiteName,
    bool AdminEnabled,
    // 空でなければ OIDC のログインボタンを出す
    string OidcLabel,
    string AdminName,
    string Moderation,
    int MaxLength,
    int OwnerEditMinutes,
    string Avatar,
    bool AllowImages,
    bool NotifyByEmail,
    string TurnstileSiteKey,
    string Version);

/// <summary>/api/v1 の道 (src/routes/api/v1 と同じ形)</summary>
public static partial class Api
{
    static readonly string[] Statuses = ["approved", "pending", "deleted"];
    // SvelteKit は GET の道で HEAD にも答える (本文は付けない)
    internal static readonly string[] GetHead = ["GET", "HEAD"];

    public static void Map(WebApplication app, Settings settings)
    {
        var comments = app.Services.GetRequiredService<Comments>();
        var v1 = app.MapGroup("/api/v1");

        v1.MapMethods("/health", GetHead, () => new Health(true, settings.Version));

        v1.MapMethods("/config", GetHead, () => new ConfigBody(
            settings.SiteName,
            settings.Oidc.Enabled,
            settings.Oidc.Enabled ? settings.Oidc.Label : "",
            settings.AdminName,
            settings.Moderation,
            settings.MaxLength,
            settings.OwnerEditMinutes,
            settings.Gravatar ? "gravatar" : "none",
            settings.AllowImages,
            settings.Smtp.Host != "",
            settings.TurnstileSecret != "" ? settings.TurnstileSiteKey : "",
            settings.Version));

        // ページのコメント一覧。返信も同じ配列に平らに入る (parent_id / root_id で組む)
        v1.MapMethods("/comments", GetHead, (HttpContext http) =>
        {
            var q = http.Request.Query;
            var page = Http.PageKey(q["page"], App.SelfOrigin(http, settings), settings.OriginAllowed);
            var sort = ((string?)q["sort"] ?? "newest") switch
            {
                "newest" => Sort.Newest,
                "oldest" => Sort.Oldest,
                "popular" => Sort.Popular,
                _ => throw new ApiException(400, "bad_request", "sort が不正"),
            };
            var limit = (int)Http.IntParam(q["limit"], 50, 1, 200);
            var offset = (int)Http.IntParam(q["offset"], 0, 0, 1_000_000);
            return comments.ListPage(page, sort, limit, offset, App.ViewerOf(http));
        });

        v1.MapMethods("/comments/{id}", GetHead, (string id, HttpContext http) =>
        {
            var viewer = App.ViewerOf(http);
            var row = comments.GetComment(Http.IdParam(id), viewer) ?? throw NotFound();
            var pub = comments.ToPublic(row, viewer);
            if (row.Status == "pending" && !pub.IsMine && !viewer.Admin) throw NotFound();
            return new CommentEnvelope(pub);
        });

        // ?page=a&page=b または ?pages=a,b。承認済みの件数だけ返す
        v1.MapMethods("/count", GetHead, (HttpContext http) =>
        {
            var q = http.Request.Query;
            var raw = q["page"].Concat(((string?)q["pages"] ?? "").Split(',')).Where(p => !string.IsNullOrEmpty(p)).ToList();
            if (raw.Count == 0) throw new ApiException(400, "bad_request", "page を指定する");
            if (raw.Count > 100) throw new ApiException(400, "bad_request", "page は 100 件まで");
            var self = App.SelfOrigin(http, settings);
            var keys = raw.Select(p => Http.PageKey(p, self, settings.OriginAllowed)).Distinct().ToList();
            return comments.Counts(keys);
        });

        // サイト全体の新着・自分が書いたもの (承認待ち含む)・自分への返信。?before=<id> で続きを取る
        v1.MapMethods("/recent", GetHead, (HttpContext http) => FeedResult(comments.Recent(FeedOf(http, App.ViewerOf(http)))));
        v1.MapMethods("/me/comments", GetHead, (HttpContext http) => FeedResult(comments.Mine(FeedOf(http, App.ViewerOf(http)))));
        v1.MapMethods("/me/replies", GetHead, (HttpContext http) => FeedResult(comments.RepliesToMe(FeedOf(http, App.ViewerOf(http)))));

        // トークンがまだ有効か確かめる
        v1.MapMethods("/admin/me", GetHead, (HttpContext http) =>
        {
            var admin = App.ViewerOf(http).Admin;
            return new AdminMe(admin, admin ? settings.AdminName : null);
        });

        v1.MapMethods("/admin/pending", GetHead, (HttpContext http) => FeedResult(comments.Pending(FeedOf(http, AdminViewer(http)))));

        // 全記事横断の検索。?q=&status=&before=
        v1.MapMethods("/admin/comments", GetHead, (HttpContext http) =>
        {
            var viewer = AdminViewer(http);
            var q = http.Request.Query;
            var status = (string?)q["status"];
            if (!string.IsNullOrEmpty(status) && !Statuses.Contains(status))
                throw new ApiException(400, "bad_request", "status が不正");
            var text = Http.JsTrim((string?)q["q"] ?? "");
            if (text.Length > 200) text = text[..200];
            return FeedResult(comments.Search(text, string.IsNullOrEmpty(status) ? null : status, FeedOf(http, viewer)));
        });

        MapWrites(v1, app, settings);
    }

    internal static ApiException NotFound() => new(404, "not_found", "見つからない");

    /// <summary>管理者のみ。見え方は管理者として扱う</summary>
    internal static Viewer AdminViewer(HttpContext http)
    {
        var viewer = App.ViewerOf(http);
        if (!viewer.Admin) throw new ApiException(403, "forbidden", "管理者のみ");
        return viewer;
    }

    static Comments.Feed FeedOf(HttpContext http, Viewer viewer)
    {
        var q = http.Request.Query;
        var before = (string?)q["before"];
        return new Comments.Feed(
            string.IsNullOrEmpty(before) ? null : Http.IntParam(before, 0, 1, Http.MaxSafeInteger),
            (int)Http.IntParam(q["limit"], 20, 1, 100),
            viewer);
    }

    static FeedBody FeedResult(List<PublicComment> list) => new(list, list.Count > 0 ? list[^1].Id : null);
}
