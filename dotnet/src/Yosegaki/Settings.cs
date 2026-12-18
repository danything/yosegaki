using System.Globalization;

namespace Yosegaki;

/// <summary>設定はすべて環境変数 (名前と既定は src/lib/server/env.ts と同じ)。起動時に一度だけ読む</summary>
public sealed record Settings
{
    /// <summary>SQLite のパス。ディレクトリは無ければ作る</summary>
    public required string DbPath { get; init; }
    /// <summary>埋め込み元として許可するオリジン。空なら何でも許可 (開発用)</summary>
    public string[] AllowedOrigins { get; init; } = [];
    /// <summary>誰でも埋め込めることを承知で ALLOWED_ORIGINS を空のまま本番に出すとき</summary>
    public bool AllowAnyOrigin { get; init; }
    /// <summary>メールの件名などに使う</summary>
    public string SiteName { get; init; } = "yosegaki";
    /// <summary>管理者の表示名と、新着を受け取るメール</summary>
    public string AdminName { get; init; } = "admin";
    public string AdminEmail { get; init; } = "";
    /// <summary>トークン署名と IP ハッシュの鍵。無ければ起動ごとに乱数 (再起動でログアウトする)</summary>
    public required string Secret { get; init; }
    /// <summary>管理者トークンの有効期間 (日)。埋め込み先に置く鍵なので短く持つ</summary>
    public int AdminTokenDays { get; init; } = 7;
    /// <summary>接続元 IP を取るヘッダ。Cloudflare 配下なら CF-Connecting-IP</summary>
    public string ClientIpHeader { get; init; } = "";

    /// <summary>none: 承認なしで公開 / links: リンクが多いものだけ承認待ち / all: 全部承認待ち</summary>
    public string Moderation { get; init; } = "none";
    public int MaxLinks { get; init; } = 2;
    /// <summary>含まれていたら承認待ちにする語</summary>
    public string[] BlockWords { get; init; } = [];
    public int MaxLength { get; init; } = 4000;
    /// <summary>同じ IP から RateLimitWindow 秒の間に投稿できる件数</summary>
    public int RateLimitMax { get; init; } = 5;
    public int RateLimitWindow { get; init; } = 600;
    /// <summary>投稿者本人が編集・削除できる時間 (分)。0 なら無期限</summary>
    public int OwnerEditMinutes { get; init; } = 60;
    /// <summary>AVATAR=gravatar (既定) か none</summary>
    public bool Gravatar { get; init; } = true;
    public bool AllowImages { get; init; }

    public SmtpSettings Smtp { get; init; } = new();
    public OidcSettings Oidc { get; init; } = new();
    /// <summary>Cloudflare Turnstile。両方あるときだけ投稿に人間の確認を挟む</summary>
    public string TurnstileSiteKey { get; init; } = "";
    public string TurnstileSecret { get; init; } = "";
    /// <summary>新着を JSON で POST する先。空なら送らない</summary>
    public string WebhookUrl { get; init; } = "";

    /// <summary>adapter-bun と同じく、前段のプロキシが渡す元のスキームとホストのヘッダ</summary>
    public string? ProtocolHeader { get; init; }
    public string? HostHeader { get; init; }
    public string Urls { get; init; } = "http://0.0.0.0:3000";
    public string Version { get; init; } = "dev";
    /// <summary>ウィジェットの生成物 (widget-dist/ と widget.css) を置いた場所</summary>
    public string WidgetDir { get; init; } = "widget";
    public string StaticDir { get; init; } = "static";

    public sealed record SmtpSettings
    {
        public string Host { get; init; } = "";
        public int Port { get; init; } = 587;
        public string User { get; init; } = "";
        public string Pass { get; init; } = "";
        public string From { get; init; } = "";
        public bool Secure { get; init; }
    }

    /// <summary>
    /// 管理者は OIDC でだけログインできる。issuer / clientId / clientSecret が揃うと有効。
    /// 誰を通すかは AdminGroups (groups / roles クレームに含まれる値) か Admins (email / preferred_username / sub)
    /// </summary>
    public sealed record OidcSettings
    {
        public string Issuer { get; init; } = "";
        public string ClientId { get; init; } = "";
        public string ClientSecret { get; init; } = "";
        public string[] Admins { get; init; } = [];
        public string[] AdminGroups { get; init; } = [];
        public string Label { get; init; } = "SSO";
        public bool Enabled => Issuer != "" && ClientId != "" && ClientSecret != "";
    }

    public bool TurnstileEnabled => TurnstileSiteKey != "" && TurnstileSecret != "";

    public static Settings FromEnvironment(Func<string, string?> get)
    {
        // env.ts は ?? で既定を入れるので、空文字はそのまま空文字として使う (数と選択肢だけ空を既定にする)
        string Raw(string name, string fallback) => get(name) ?? fallback;
        string? NonEmpty(string name) => get(name) is { Length: > 0 } v ? v : null;
        int Int(string name, int fallback)
        {
            var raw = NonEmpty(name);
            if (raw is null) return fallback;
            return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n)
                ? (int)n
                : throw new InvalidOperationException($"{name} は数値で指定する: {raw}");
        }
        string[] List(string name) =>
            (get(name) ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        string Pick(string name, string[] allowed, string fallback)
        {
            var raw = NonEmpty(name);
            if (raw is null) return fallback;
            return allowed.Contains(raw) ? raw : throw new InvalidOperationException($"{name} は {string.Join(" | ", allowed)} のいずれか: {raw}");
        }

        return new Settings
        {
            DbPath = Raw("DB_PATH", "data/yosegaki.db"),
            AllowedOrigins = List("ALLOWED_ORIGINS"),
            AllowAnyOrigin = get("ALLOW_ANY_ORIGIN") == "true",
            SiteName = Raw("SITE_NAME", "yosegaki"),
            AdminName = Raw("ADMIN_NAME", "admin"),
            AdminEmail = Raw("ADMIN_EMAIL", ""),
            Secret = get("SECRET") ?? Guid.NewGuid().ToString(),
            AdminTokenDays = Int("ADMIN_TOKEN_DAYS", 7),
            ClientIpHeader = Raw("CLIENT_IP_HEADER", ""),
            Moderation = Pick("MODERATION", ["all", "links", "none"], "none"),
            MaxLinks = Int("MAX_LINKS", 2),
            BlockWords = List("BLOCK_WORDS"),
            MaxLength = Int("MAX_LENGTH", 4000),
            RateLimitMax = Int("RATE_LIMIT_MAX", 5),
            RateLimitWindow = Int("RATE_LIMIT_WINDOW", 600),
            OwnerEditMinutes = Int("OWNER_EDIT_MINUTES", 60),
            Gravatar = Pick("AVATAR", ["gravatar", "none"], "gravatar") == "gravatar",
            AllowImages = get("ALLOW_IMAGES") == "true",
            Smtp = new SmtpSettings
            {
                Host = Raw("SMTP_HOST", ""),
                Port = Int("SMTP_PORT", 587),
                User = Raw("SMTP_USER", ""),
                Pass = Raw("SMTP_PASS", ""),
                From = get("SMTP_FROM") ?? get("SMTP_USER") ?? "",
                Secure = get("SMTP_SECURE") == "true",
            },
            Oidc = new OidcSettings
            {
                Issuer = Raw("OIDC_ISSUER", "").TrimEnd('/'),
                ClientId = Raw("OIDC_CLIENT_ID", ""),
                ClientSecret = Raw("OIDC_CLIENT_SECRET", ""),
                Admins = List("OIDC_ADMINS"),
                AdminGroups = List("OIDC_ADMIN_GROUPS"),
                Label = Raw("OIDC_LABEL", "SSO"),
            },
            TurnstileSiteKey = Raw("TURNSTILE_SITE_KEY", ""),
            TurnstileSecret = Raw("TURNSTILE_SECRET", ""),
            WebhookUrl = Raw("WEBHOOK_URL", ""),
            ProtocolHeader = NonEmpty("PROTOCOL_HEADER"),
            HostHeader = NonEmpty("HOST_HEADER"),
            Urls = $"http://{NonEmpty("HOST") ?? "0.0.0.0"}:{NonEmpty("PORT") ?? "3000"}",
            Version = NonEmpty("APP_VERSION") ?? "dev",
            WidgetDir = NonEmpty("WIDGET_DIR") ?? "widget",
            StaticDir = NonEmpty("STATIC_DIR") ?? "static",
        };
    }

    /// <summary>ALLOWED_ORIGINS を空のまま本番に出させない。承知の上なら ALLOW_ANY_ORIGIN=true と書く</summary>
    public void AssertOriginPolicy(bool dev)
    {
        if (dev || AllowAnyOrigin || AllowedOrigins.Length > 0) return;
        throw new InvalidOperationException(
            "ALLOWED_ORIGINS が空。埋め込みを許すオリジンを指定するか、誰でも埋め込めることを承知で ALLOW_ANY_ORIGIN=true を付ける");
    }

    public bool OriginAllowed(string? origin) =>
        AllowedOrigins.Length == 0 || (origin is not null && AllowedOrigins.Contains(origin));
}
