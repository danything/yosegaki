using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yosegaki;

public sealed record Health(bool Ok, string Version);
public sealed record ErrorBody(string Error, string Message);

// 応答の JSON は今のサーバと同じ snake_case。反射を使わないようにソース生成で書く
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(Health))]
[JsonSerializable(typeof(ErrorBody))]
[JsonSerializable(typeof(CommentList))]
public sealed partial class YosegakiJson : JsonSerializerContext;

/// <summary>アプリを組む。Program.cs とテストが同じものを使う (テストは設定を直に渡す)</summary>
public static class App
{
    const string AllowHeaders = "Content-Type, Authorization, X-Visitor";
    const string AllowMethods = "GET, POST, PUT, PATCH, DELETE, OPTIONS";

    public static WebApplication Build(Settings settings, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls(settings.Urls);
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.TypeInfoResolverChain.Insert(0, YosegakiJson.Default);
            o.SerializerOptions.PropertyNamingPolicy = Json.Options.PropertyNamingPolicy;
            o.SerializerOptions.Encoder = Json.Options.Encoder;
        });
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton<Auth>();
        builder.Services.AddSingleton<Comments>();
        configure?.Invoke(builder);

        var app = builder.Build();
        // 設定ミスや壊れた DB は最初のリクエストではなく起動時に落とす
        settings.AssertOriginPolicy(app.Environment.IsDevelopment());
        var comments = app.Services.GetRequiredService<Comments>();
        var auth = app.Services.GetRequiredService<Auth>();

        app.Use(async (http, next) =>
        {
            var req = http.Request;
            var api = req.Path.StartsWithSegments("/api");
            string? origin = req.Headers.Origin is [{ } o] ? o : null;
            // 自分自身 (デモページ) は常に許可
            var allowed = origin is not null && (origin == SelfOrigin(http, settings) || settings.OriginAllowed(origin));

            if (api && HttpMethods.IsOptions(req.Method))
            {
                if (!allowed)
                {
                    http.Response.StatusCode = 403;
                    return;
                }
                var h = http.Response.Headers;
                h.AccessControlAllowOrigin = origin;
                h.AccessControlAllowMethods = AllowMethods;
                h.AccessControlAllowHeaders = AllowHeaders;
                h.AccessControlMaxAge = "86400";
                h.Vary = "Origin";
                http.Response.StatusCode = 204;
                return;
            }
            // Origin を送るのはブラウザだけ。許可していないサイトからの書き込みは形を問わず通さない
            if (api && origin is not null && !allowed && !HttpMethods.IsGet(req.Method) && !HttpMethods.IsHead(req.Method))
            {
                await WriteError(http, new ApiException(403, "forbidden", "このオリジンからは書き込めない"));
                return;
            }

            string? bearer = req.Headers.Authorization is [{ } a] && a.StartsWith("Bearer ", StringComparison.Ordinal) ? a[7..] : null;
            var visitor = req.Headers["X-Visitor"] is [{ } v] ? v : null;
            http.Items[typeof(Viewer)] = new Viewer(
                Auth.VisitorHash(visitor),
                auth.VerifyAdminToken(bearer, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

            if (api && allowed)
                http.Response.OnStarting(() =>
                {
                    http.Response.Headers.AccessControlAllowOrigin = origin;
                    http.Response.Headers.Append("Vary", "Origin");
                    return Task.CompletedTask;
                });

            try
            {
                await next(http);
            }
            catch (ApiException e) when (!http.Response.HasStarted)
            {
                await WriteError(http, e);
            }
            catch (Exception e) when (api && !http.Response.HasStarted)
            {
                app.Logger.LogError(e, "{Method} {Path}", req.Method, req.Path);
                await WriteError(http, new ApiException(500, "internal", "internal server error"));
            }
        });

        var v1 = app.MapGroup("/api/v1");
        v1.MapGet("/health", () => new Health(true, settings.Version));
        // ページのコメント一覧。返信も同じ配列に平らに入る (parent_id / root_id で組む)
        v1.MapGet("/comments", (HttpContext http) =>
        {
            var q = http.Request.Query;
            var page = Http.PageKey(q["page"], SelfOrigin(http, settings), settings.OriginAllowed);
            var parsed = ((string?)q["sort"] ?? "newest") switch
            {
                "newest" => Sort.Newest,
                "oldest" => Sort.Oldest,
                "popular" => Sort.Popular,
                _ => throw new ApiException(400, "bad_request", "sort が不正"),
            };
            var limit = Http.IntParam(q["limit"], 50, 1, 200);
            var offset = Http.IntParam(q["offset"], 0, 0, 1_000_000);
            return comments.ListPage(page, parsed, limit, offset, (Viewer)http.Items[typeof(Viewer)]!);
        });

        // ウィジェット。SvelteKit 版はビルド時に抱え込んでいたが、ここでは起動時にディレクトリから読む
        var (entry, css, files) = Asset.Load(settings.WidgetDir);
        string[] getHead = ["GET", "HEAD"];
        if (entry is not null) app.MapMethods("/embed.js", getHead, (HttpRequest r) => entry.Serve(r));
        if (css is not null) app.MapMethods("/widget.css", getHead, (HttpRequest r) => css.Serve(r));
        app.MapMethods("/embed/{file}", getHead, (string file, HttpRequest r) =>
            files.TryGetValue(file, out var a) ? a.Serve(r) : Results.NotFound());

        return app;
    }

    /// <summary>このサーバ自身のオリジン。前段のプロキシの後ろでは PROTOCOL_HEADER / HOST_HEADER を見る (adapter-bun と同じ)</summary>
    static string SelfOrigin(HttpContext http, Settings settings)
    {
        var req = http.Request;
        var proto = settings.ProtocolHeader is { } ph && req.Headers[ph] is [{ Length: > 0 } p] ? p.Split(',')[0].Trim() : req.Scheme;
        var host = settings.HostHeader is { } hh && req.Headers[hh] is [{ Length: > 0 } x] ? x.Split(',')[0].Trim() : req.Host.Value;
        return $"{proto}://{host}";
    }

    /// <summary>
    /// JSON の書き方。ソース生成の名前の決まりは渡した options のほうが効くので、snake_case はここでも指定する。
    /// JSON.stringify と同じく日本語と &lt; &gt; &amp; はそのまま書く (application/json として返すだけなので逃がさない)
    /// </summary>
    internal static readonly YosegakiJson Json = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    static Task WriteError(HttpContext http, ApiException e) =>
        TypedResults.Json(new ErrorBody(e.Code, e.Message), Json.ErrorBody, statusCode: e.Status).ExecuteAsync(http);
}
