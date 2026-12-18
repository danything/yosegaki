using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yosegaki;

public sealed record AdminMessage(string Type, string Token, string ExpiresAt, string Name);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(AdminMessage))]
[JsonSerializable(typeof(string))]
public sealed partial class PageJson : JsonSerializerContext;

/// <summary>API の外の道: 管理者のログイン (/admin/login・/admin/callback)・デモページ・favicon・404</summary>
public static class Pages
{
    // <script> の中に置くので、< と非 ASCII は \u で書く (JSON.stringify とは見た目が違うが、JS としては同じ値)
    static readonly PageJson ScriptJson = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Encoder = JavaScriptEncoder.Default,
    });

    public static void Map(WebApplication app, Settings settings)
    {
        var oidc = app.Services.GetRequiredService<Oidc>();

        // ?origin=<ウィジェットのオリジン>。IdP へ飛ばす
        app.MapMethods("/admin/login", Api.GetHead, async (HttpContext http) =>
        {
            try
            {
                return Results.Redirect(await oidc.LoginUrl(http));
            }
            catch (ApiException e)
            {
                return Results.Json(new ErrorBody(e.Code, e.Message), App.Json.ErrorBody, statusCode: e.Status);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                app.Logger.LogError(e, "oidc login");
                return Results.Json(new ErrorBody("internal", "internal server error"), App.Json.ErrorBody, statusCode: 500);
            }
        });

        // IdP から戻ってくる。開いた元のウィンドウにトークンを渡して閉じる
        app.MapMethods("/admin/callback", Api.GetHead, async (HttpContext http) =>
        {
            try
            {
                var r = await oidc.HandleCallback(http);
                var msg = JsonSerializer.Serialize(new AdminMessage("yosegaki:admin", r.Token, r.ExpiresAt, r.Name), ScriptJson.AdminMessage);
                var origin = JsonSerializer.Serialize(r.Origin, ScriptJson.String);
                return Page(
                    "<p>ログインしました。このウィンドウは閉じて構いません。</p>",
                    $"if (window.opener) {{ window.opener.postMessage({msg}, {origin}); window.close(); }}");
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                if (e is not ApiException) app.Logger.LogError(e, "oidc callback");
                return Page($"<p>{Esc(e is ApiException a ? a.Message : "ログインに失敗した")}</p>");
            }
        });

        var favicon = Path.Combine(settings.StaticDir, "favicon.svg");
        if (File.Exists(favicon))
        {
            var bytes = File.ReadAllBytes(favicon);
            app.MapMethods("/favicon.svg", Api.GetHead, () => Results.Bytes(bytes, "image/svg+xml"));
        }

        // ページに GET と HEAD 以外が来たら、SvelteKit のページと同じ形の 405
        app.MapMethods("/", ["POST", "PUT", "PATCH", "DELETE", "OPTIONS", "QUERY"], (HttpContext http) =>
        {
            http.Response.Headers.Allow = "GET";
            return Results.Content(
                """{"type":"error","location":"/","error":{"status":405,"message":"Method Not Allowed"}}""",
                "application/json; charset=utf-8", statusCode: 405);
        });

        // 動作確認用のページ。埋め込みの書き方そのもの
        app.MapMethods("/", Api.GetHead, (HttpContext http) =>
        {
            var self = App.SelfOrigin(http, settings);
            return Results.Content(Demo.Replace("%ORIGIN%", Esc(self), StringComparison.Ordinal), "text/html; charset=utf-8");
        });
    }

    static string Esc(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (var c in s)
            if (c is '&' or '<' or '>' or '"' or '\'') sb.Append("&#").Append((int)c).Append(';');
            else sb.Append(c);
        return sb.ToString();
    }

    static IResult Page(string body, string script = "")
    {
        var html = $"""
            <!doctype html><meta charset="utf-8"><title>yosegaki</title>
            <body style="font-family:system-ui,sans-serif;padding:2rem;text-align:center">{body}</body>
            <script>{script}</script>
            """;
        return new PageResult(html);
    }

    sealed class PageResult(string html) : IResult
    {
        public Task ExecuteAsync(HttpContext http)
        {
            http.Response.ContentType = "text/html; charset=utf-8";
            http.Response.Headers.CacheControl = "no-store";
            return http.Response.WriteAsync(html);
        }
    }

    const string Demo = """
        <!doctype html>
        <html lang="ja">
          <head>
            <meta charset="utf-8" />
            <meta name="viewport" content="width=device-width, initial-scale=1" />
            <link rel="icon" href="/favicon.svg" type="image/svg+xml" />
            <title>yosegaki</title>
            <style>
              body { margin: 0; font-family: system-ui, sans-serif; }
              main { max-width: 46rem; margin: 0 auto; padding: 2rem 1.25rem 4rem; color: #1f2937; --ysg-accent: #2563eb; }
              main.dark { color: #e5e7eb; --ysg-accent: #60a5fa; --ysg-accent-fg: #0b1220; }
              body:has(main.dark) { background: #0f172a; }
              h1 { margin-top: 0; }
              pre { padding: 0.75rem 1rem; border-radius: 0.5rem; background: color-mix(in srgb, currentColor 6%, transparent); overflow-x: auto; }
              button { font: inherit; color: inherit; border: 1px solid color-mix(in srgb, currentColor 20%, transparent); background: color-mix(in srgb, currentColor 5%, transparent); border-radius: 0.5rem; padding: 0.35rem 0.75rem; cursor: pointer; margin-right: 0.5rem; }
              a { color: var(--ysg-accent); }
            </style>
          </head>
          <body>
            <main>
              <h1>yosegaki</h1>
              <p>寄せ書き。.NET + SQLite のコメントサーバ。下はこのサーバ自身に <code>/embed.js</code> を貼ったもので、ここに書いたものはそのまま保存されます。</p>
              <pre><code>&lt;div id="yosegaki"&gt;&lt;/div&gt;
        &lt;script src="%ORIGIN%/embed.js"&gt;&lt;/script&gt;</code></pre>
              <p>
                <button type="button" id="theme">ダークで見る</button>
                <a href="https://github.com/DAnything/yosegaki">GitHub</a>
              </p>
              <div id="yosegaki"></div>
            </main>
            <script>
              const main = document.querySelector("main");
              const button = document.getElementById("theme");
              const set = (dark) => {
                main.classList.toggle("dark", dark);
                button.textContent = dark ? "ライトで見る" : "ダークで見る";
              };
              set(matchMedia("(prefers-color-scheme: dark)").matches);
              button.addEventListener("click", () => set(!main.classList.contains("dark")));
              const s = document.createElement("script");
              s.src = "/embed.js";
              s.dataset.page = `${location.origin}/demo`;
              s.dataset.title = "yosegaki demo";
              document.body.appendChild(s);
            </script>
          </body>
        </html>
        """;
}
