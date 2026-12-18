using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yosegaki;

// 応答の JSON は今のサーバと同じ snake_case。反射を使わないようにソース生成で書く
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(Health))]
[JsonSerializable(typeof(ErrorBody))]
[JsonSerializable(typeof(KitError))]
[JsonSerializable(typeof(CommentList))]
[JsonSerializable(typeof(CommentEnvelope))]
[JsonSerializable(typeof(FeedBody))]
[JsonSerializable(typeof(ConfigBody))]
[JsonSerializable(typeof(AdminMe))]
[JsonSerializable(typeof(Dictionary<string, long>))]
[JsonSerializable(typeof(Accepted))]
[JsonSerializable(typeof(PreviewBody))]
[JsonSerializable(typeof(LikeResult))]
[JsonSerializable(typeof(DeleteResult))]
public sealed partial class YosegakiJson : JsonSerializerContext;

/// <summary>アプリを組む。Program.cs とテストが同じものを使う (テストは設定を直に渡す)</summary>
public static class App
{
    const string AllowHeaders = "Content-Type, Authorization, X-Visitor";
    const string AllowMethods = "GET, POST, PUT, PATCH, DELETE, OPTIONS";

    /// <summary>
    /// JSON の書き方。ソース生成の名前の決まりより渡した options のほうが効くので、snake_case はここでも指定する。
    /// JSON.stringify と同じく日本語と &lt; &gt; &amp; はそのまま書く (application/json として返すだけなので逃がさない)
    /// </summary>
    internal static readonly YosegakiJson Json = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    public static WebApplication Build(Settings settings, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls(settings.Urls);
        // adapter-bun と同じ本文の上限 (BODY_SIZE_LIMIT の既定 512K)。超えたら 413
        builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 512 * 1024);
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.TypeInfoResolverChain.Insert(0, YosegakiJson.Default);
            o.SerializerOptions.PropertyNamingPolicy = Json.Options.PropertyNamingPolicy;
            o.SerializerOptions.Encoder = Json.Options.Encoder;
        });
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton<Auth>();
        builder.Services.AddSingleton<Comments>();
        builder.Services.AddSingleton<Markdown>();
        // 外へ出る HTTP (Turnstile・webhook・OIDC)。どれも起動時に一度だけ作って持ち続けるので、
        // 接続は 5 分で作り直して DNS の変化を拾う
        static SocketsHttpHandler Handler() => new() { PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
        builder.Services.AddHttpClient<Turnstile>().ConfigurePrimaryHttpMessageHandler(Handler);
        builder.Services.AddHttpClient<Notifier>().ConfigurePrimaryHttpMessageHandler(Handler);
        builder.Services.AddHttpClient<Oidc>().ConfigurePrimaryHttpMessageHandler(Handler);
        configure?.Invoke(builder);

        var app = builder.Build();
        // 設定ミスや壊れた DB は最初のリクエストではなく起動時に落とす
        settings.AssertOriginPolicy(app.Environment.IsDevelopment());
        var auth = app.Services.GetRequiredService<Auth>();
        _ = app.Services.GetRequiredService<Comments>();

        // SvelteKit の trailingSlash: 'never' と同じく、末尾の / は相対の 308 で外させる
        // 外すのは、外した道があるときだけ (無ければそのまま 404)。外した道で一度引いてみる
        app.Use((http, next) =>
        {
            var path = http.Request.Path.Value ?? "/";
            var trimmed = path.TrimEnd('/');
            if (trimmed.Length > 0 && trimmed.Length < path.Length)
            {
                http.Items[SlashKey] = path;
                http.Request.Path = trimmed;
            }
            return next(http);
        });
        app.UseRouting();
        app.Use((http, next) =>
        {
            if (http.Items[SlashKey] is not string path) return next(http);
            if (http.GetEndpoint() is { } e && e.Metadata.GetMetadata<NotFoundPage>() is null)
            {
                var trimmed = path.TrimEnd('/');
                http.Response.StatusCode = StatusCodes.Status308PermanentRedirect;
                http.Response.Headers.Location = $"../{trimmed[(trimmed.LastIndexOf('/') + 1)..]}{http.Request.QueryString}";
                return Task.CompletedTask;
            }
            http.Request.Path = path;
            return next(http);
        });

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
            // Origin を送るのはブラウザだけ。許可していないサイトからの書き込みは、プリフライトの要らない形
            // (text/plain の POST など) でも通さない。Origin の無いリクエスト (curl やサーバ間) は素通しする
            if (api && origin is not null && !allowed && !HttpMethods.IsGet(req.Method) && !HttpMethods.IsHead(req.Method))
            {
                await WriteError(http, new ApiException(403, "forbidden", "このオリジンからは書き込めない"));
                return;
            }

            string? bearer = req.Headers.Authorization is [{ } a] && a.StartsWith("Bearer ", StringComparison.Ordinal) ? a[7..] : null;
            string? visitor = req.Headers["X-Visitor"] is [{ } v] ? v : null;
            http.Items[typeof(Viewer)] = new Viewer(Auth.VisitorHash(visitor), auth.VerifyAdminToken(bearer, Comments.Now()));
            http.Items[ClientIpKey] = ClientIp(http, settings);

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
            catch (BadHttpRequestException e) when (!http.Response.HasStarted)
            {
                http.Response.StatusCode = e.StatusCode;
            }
            catch (Exception e) when (api && !http.Response.HasStarted)
            {
                app.Logger.LogError(e, "{Method} {Path}", req.Method, req.Path);
                await WriteError(http, new ApiException(500, "internal", "internal server error"));
            }
        });

        Api.Map(app, settings);

        // ウィジェット。SvelteKit 版はビルド時に抱え込んでいたが、ここでは起動時にディレクトリから読む
        var (entry, css, files) = Asset.Load(settings.WidgetDir);
        if (entry is not null) app.MapMethods("/embed.js", Api.GetHead, (HttpRequest r) => entry.Serve(r));
        if (css is not null) app.MapMethods("/widget.css", Api.GetHead, (HttpRequest r) => css.Serve(r));
        app.MapMethods("/embed/{file}", Api.GetHead, (string file, HttpRequest r) =>
            files.TryGetValue(file, out var a) ? a.Serve(r) : (IResult)TypedResults.Json(new KitError(404, "not found"), Json.KitError, statusCode: 404));

        Pages.Map(app, settings);
        MapMethodNotAllowed(app);
        // どの道にも当たらないものは SvelteKit と同じく HTML の 404 (/api の下も)
        app.MapFallback(() => Results.Content(NotFoundHtml, "text/html; charset=utf-8", statusCode: 404))
            .WithMetadata(new NotFoundPage());
        return app;
    }

    const string SlashKey = "yosegaki.slash";

    sealed class NotFoundPage;

    const string NotFoundHtml = """
        <!doctype html>
        <html lang="ja">
          <head>
            <meta charset="utf-8" />
            <meta name="viewport" content="width=device-width, initial-scale=1" />
            <link rel="icon" href="/favicon.svg" type="image/svg+xml" />
            <title>404</title>
          </head>
          <body>
            <h1>404</h1>
            <p>Not Found</p>
          </body>
        </html>
        """;

    // SvelteKit の ENDPOINT_METHODS の並び
    static readonly string[] KitMethods = ["GET", "POST", "PUT", "PATCH", "DELETE", "OPTIONS", "HEAD"];

    /// <summary>
    /// 道はあるがメソッドが無いとき、SvelteKit と同じく 405 と「X method not allowed」と Allow を返す。
    /// 組み終えた道を数えて、道ごとに残りのメソッドを受ける終点を足す
    /// </summary>
    static void MapMethodNotAllowed(WebApplication app)
    {
        var routes = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(d => d.Endpoints)
            .OfType<RouteEndpoint>()
            .Select(e => (Pattern: e.RoutePattern.RawText ?? "", Methods: e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? []))
            .GroupBy(e => e.Pattern, e => e.Methods)
            .Select(g => (Pattern: g.Key, Methods: g.SelectMany(m => m).ToHashSet()))
            .ToList();
        // ページの道 (/) は Pages が自分で 405 を返す
        foreach (var (pattern, methods) in routes.Where(r => r.Pattern != "/"))
        {
            var allow = string.Join(", ", KitMethods.Where(methods.Contains));
            var others = KitMethods.Append("QUERY").Where(m => !methods.Contains(m)).ToArray();
            app.MapMethods(pattern, others, (HttpContext http) =>
            {
                http.Response.Headers.Allow = allow;
                return Results.Text($"{http.Request.Method} method not allowed", "application/octet-stream", statusCode: 405);
            });
        }
    }

    const string ClientIpKey = "yosegaki.ip";

    internal static Viewer ViewerOf(HttpContext http) => (Viewer)http.Items[typeof(Viewer)]!;
    internal static string ClientIpOf(HttpContext http) => (string)http.Items[ClientIpKey]!;

    /// <summary>このサーバ自身のオリジン。前段のプロキシの後ろでは PROTOCOL_HEADER / HOST_HEADER を見る (adapter-bun と同じ)</summary>
    internal static string SelfOrigin(HttpContext http, Settings settings)
    {
        var req = http.Request;
        var proto = settings.ProtocolHeader is { } ph && req.Headers[ph] is [{ Length: > 0 } p] ? p.Split(',')[0].Trim() : req.Scheme;
        var host = settings.HostHeader is { } hh && req.Headers[hh] is [{ Length: > 0 } x] ? x.Split(',')[0].Trim() : req.Host.Value;
        return $"{proto}://{host}";
    }

    static string ClientIp(HttpContext http, Settings settings)
    {
        if (settings.ClientIpHeader != "" && http.Request.Headers[settings.ClientIpHeader] is [{ Length: > 0 } v])
            return v.Split(',')[0].Trim();
        return http.Connection.RemoteIpAddress?.ToString() ?? "";
    }

    internal static Task WriteError(HttpContext http, ApiException e) =>
        TypedResults.Json(new ErrorBody(e.Code, e.Message), Json.ErrorBody, statusCode: e.Status).ExecuteAsync(http);
}
