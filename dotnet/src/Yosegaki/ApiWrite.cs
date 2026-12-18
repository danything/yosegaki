using System.Text.Json;
using System.Text.RegularExpressions;

namespace Yosegaki;

public sealed record Accepted(bool Ok);
public sealed record PreviewBody(string BodyHtml);

/// <summary>書き込みの道 (投稿・編集・削除・いいね・承認・プレビュー)</summary>
public static partial class Api
{
    [GeneratedRegex(@"^[^\s@]+@[^\s@]+\.[^\s@]+$")]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"^https?://\S+$")]
    private static partial Regex WebsitePattern();

    static void MapWrites(RouteGroupBuilder v1, WebApplication app, Settings settings)
    {
        var comments = app.Services.GetRequiredService<Comments>();
        var auth = app.Services.GetRequiredService<Auth>();
        var markdown = app.Services.GetRequiredService<Markdown>();
        var notifier = app.Services.GetRequiredService<Notifier>();
        var turnstile = app.Services.GetRequiredService<Turnstile>();

        // 戻り値の型を書かないと RequestDelegate と見なされ、返した結果が捨てられる
        v1.MapPost("/comments", async Task<IResult> (HttpContext http) =>
        {
            using var doc = await Http.ReadObject(http.Request);
            var data = doc.RootElement;
            var viewer = App.ViewerOf(http);

            // ハニーポット。人間には見えないので埋まっていたら bot。保存もせず、成功したように見せる
            if (Http.Field(data, "hp") is { ValueKind: JsonValueKind.String } hp && hp.GetString() != "")
                return Results.Json(new Accepted(true), App.Json.Accepted, statusCode: 202);

            var page = Http.PageKey(Http.Str(data, "page", 2000, "page", true), App.SelfOrigin(http, settings), settings.OriginAllowed);
            var title = Http.Str(data, "title", 300, "title");
            var url = Http.Str(data, "url", 2000, "url");
            var name = Http.Str(data, "name", 50, "name", true);
            var email = Http.Str(data, "email", 254, "email");
            if (email != "" && !EmailPattern().IsMatch(email)) throw new ApiException(400, "bad_request", "email の形式が不正");
            var website = Http.Str(data, "website", 200, "website");
            if (website != "" && !WebsitePattern().IsMatch(website)) throw new ApiException(400, "bad_request", "website は http(s) の URL");
            var bodyMd = Http.Str(data, "body", settings.MaxLength, "body", true);

            long? parentId = null, rootId = null;
            if (Http.Field(data, "parent_id") is { ValueKind: not JsonValueKind.Null } rawParent)
            {
                if (rawParent.ValueKind != JsonValueKind.Number || !Http.IsInteger(rawParent.GetDouble()))
                    throw new ApiException(400, "bad_request", "parent_id が不正");
                var parent = comments.GetComment((long)rawParent.GetDouble(), viewer);
                if (parent is null || parent.PageKey != page || parent.Status != "approved")
                    throw new ApiException(400, "bad_request", "返信先が存在しない");
                parentId = parent.Id;
                rootId = parent.RootId ?? parent.Id;
            }

            var ip = auth.IpHash(App.ClientIpOf(http));
            if (!viewer.Admin && comments.RecentByIp(ip, settings.RateLimitWindow) >= settings.RateLimitMax)
                throw new ApiException(429, "rate_limited", "投稿が多すぎる。しばらく待つ");
            // 入力の検証を全部通ってから照会する。トークンは一度しか使えない
            if (!viewer.Admin && settings.TurnstileEnabled)
                await turnstile.Verify(Http.Field(data, "turnstile"), App.ClientIpOf(http), http.RequestAborted);

            var bodyHtml = markdown.Render(bodyMd);
            if (bodyHtml == "") throw new ApiException(400, "bad_request", "body が空");
            var status = Spam.DecideStatus(bodyMd, bodyHtml, viewer.Admin, settings);

            comments.UpsertPage(page, title, url);
            string? ua = http.Request.Headers.UserAgent is [{ } u] ? u : null;
            var row = comments.Insert(new NewComment(
                page, parentId, rootId, name,
                email != "" ? email : viewer.Admin && settings.AdminEmail != "" ? settings.AdminEmail : null,
                email != "" ? Auth.EmailHash(email) : viewer.Admin && settings.AdminEmail != "" ? Auth.EmailHash(settings.AdminEmail) : null,
                website != "" ? website : null,
                bodyMd, bodyHtml, status, viewer.Visitor, ip,
                ua is null ? null : ua.Length > 300 ? ua[..300] : ua,
                viewer.Admin,
                Http.Field(data, "notify") is { ValueKind: JsonValueKind.True } && email != ""), viewer);
            notifier.OnCreated(row);
            return Results.Json(new CommentEnvelope(comments.ToPublic(row, viewer)), App.Json.CommentEnvelope, statusCode: 201);
        });

        // 本人 (期限内) か管理者だけが触れる
        (CommentRow Row, Viewer Viewer) Editable(HttpContext http, long id)
        {
            var viewer = App.ViewerOf(http);
            var row = comments.GetComment(id, viewer) ?? throw NotFound();
            if (!comments.ToPublic(row, viewer).CanEdit) throw new ApiException(403, "forbidden", "このコメントは編集できない");
            return (row, viewer);
        }

        v1.MapPatch("/comments/{id}", async (string id, HttpContext http) =>
        {
            var commentId = Http.IdParam(id);
            var (_, viewer) = Editable(http, commentId);
            using var doc = await Http.ReadObject(http.Request);
            var data = doc.RootElement;
            var bodyMd = Http.Str(data, "body", settings.MaxLength, "body", true);
            var bodyHtml = markdown.Render(bodyMd);
            if (bodyHtml == "") throw new ApiException(400, "bad_request", "body が空");
            string? name = Http.Field(data, "name") is null ? null : Http.Str(data, "name", 50, "name", true);
            var setWebsite = Http.Field(data, "website") is not null;
            string? website = null;
            if (setWebsite)
            {
                var w = Http.Str(data, "website", 200, "website");
                if (w != "" && !WebsitePattern().IsMatch(w)) throw new ApiException(400, "bad_request", "website は http(s) の URL");
                website = w == "" ? null : w;
            }
            var row = comments.Update(commentId, new CommentPatch(bodyMd, bodyHtml, name, setWebsite, website), viewer);
            return new CommentEnvelope(comments.ToPublic(row, viewer));
        });

        v1.MapDelete("/comments/{id}", (string id, HttpContext http) =>
        {
            var commentId = Http.IdParam(id);
            Editable(http, commentId);
            return comments.Delete(commentId);
        });

        // {value: true|false}。同じ値を何度送っても結果は同じ
        v1.MapPut("/comments/{id}/like", async (string id, HttpContext http) =>
        {
            var viewer = App.ViewerOf(http);
            var visitor = viewer.Visitor ?? throw new ApiException(400, "bad_request", "X-Visitor が必要");
            var commentId = Http.IdParam(id);
            var row = comments.GetComment(commentId, viewer);
            if (row?.Status != "approved") throw NotFound();
            using var doc = await Http.ReadObject(http.Request);
            return comments.SetLike(commentId, visitor, Http.Field(doc.RootElement, "value") is not { ValueKind: JsonValueKind.False });
        });

        v1.MapPost("/admin/comments/{id}/approve", (string id, HttpContext http) =>
        {
            var viewer = AdminViewer(http);
            var commentId = Http.IdParam(id);
            var before = comments.GetComment(commentId, viewer) ?? throw NotFound();
            var row = comments.Approve(commentId, viewer);
            if (before.Status == "pending") notifier.OnApproved(row);
            return new CommentEnvelope(comments.ToPublic(row, viewer));
        });

        v1.MapPost("/preview", async Task<PreviewBody> (HttpContext http) =>
        {
            using var doc = await Http.ReadObject(http.Request);
            return new PreviewBody(markdown.Render(Http.Str(doc.RootElement, "body", settings.MaxLength, "body")));
        });
    }
}
