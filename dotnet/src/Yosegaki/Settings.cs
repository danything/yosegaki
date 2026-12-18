using System.Globalization;

namespace Yosegaki;

/// <summary>
/// 設定はすべて環境変数 (src/lib/server/env.ts と同じ名前)。起動時に一度だけ読む。
/// スパイクでは一覧の読み出しに要る分だけを読む
/// </summary>
public sealed record Settings
{
    /// <summary>SQLite のパス。ディレクトリは無ければ作る</summary>
    public required string DbPath { get; init; }
    /// <summary>埋め込み元として許可するオリジン。空なら何でも許可 (開発用)</summary>
    public string[] AllowedOrigins { get; init; } = [];
    public bool AllowAnyOrigin { get; init; }
    /// <summary>トークン署名と IP ハッシュの鍵。無ければ起動ごとに乱数</summary>
    public required string Secret { get; init; }
    /// <summary>投稿者本人が編集・削除できる時間 (分)。0 なら無期限</summary>
    public int OwnerEditMinutes { get; init; } = 60;
    /// <summary>AVATAR=gravatar (既定) か none</summary>
    public bool Gravatar { get; init; } = true;
    /// <summary>adapter-bun と同じく、前段のプロキシが渡す元のスキームとホストのヘッダ</summary>
    public string? ProtocolHeader { get; init; }
    public string? HostHeader { get; init; }
    public string Urls { get; init; } = "http://0.0.0.0:3000";
    public string Version { get; init; } = "dev";
    /// <summary>ウィジェットの生成物 (widget-dist/) と widget.css を置いた場所</summary>
    public string WidgetDir { get; init; } = "widget";

    public static Settings FromEnvironment(Func<string, string?> get)
    {
        string? Str(string name) => get(name) is { Length: > 0 } v ? v : null;
        int Int(string name, int fallback)
        {
            var raw = Str(name);
            if (raw is null) return fallback;
            return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
                ? n
                : throw new InvalidOperationException($"{name} は数値で指定する: {raw}");
        }
        string[] List(string name) =>
            (Str(name) ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        var avatar = Str("AVATAR") ?? "gravatar";
        if (avatar is not ("gravatar" or "none"))
            throw new InvalidOperationException($"AVATAR は gravatar | none のいずれか: {avatar}");

        return new Settings
        {
            DbPath = Str("DB_PATH") ?? "data/yosegaki.db",
            AllowedOrigins = List("ALLOWED_ORIGINS"),
            AllowAnyOrigin = Str("ALLOW_ANY_ORIGIN") == "true",
            Secret = Str("SECRET") ?? Guid.NewGuid().ToString(),
            OwnerEditMinutes = Int("OWNER_EDIT_MINUTES", 60),
            Gravatar = avatar == "gravatar",
            ProtocolHeader = Str("PROTOCOL_HEADER"),
            HostHeader = Str("HOST_HEADER"),
            Urls = $"http://{Str("HOST") ?? "0.0.0.0"}:{Str("PORT") ?? "3000"}",
            Version = Str("APP_VERSION") ?? "dev",
            WidgetDir = Str("WIDGET_DIR") ?? "widget",
        };
    }

    /// <summary>
    /// ALLOWED_ORIGINS を空のまま本番に出させない。承知の上なら ALLOW_ANY_ORIGIN=true と書く
    /// </summary>
    public void AssertOriginPolicy(bool dev)
    {
        if (dev || AllowAnyOrigin || AllowedOrigins.Length > 0) return;
        throw new InvalidOperationException(
            "ALLOWED_ORIGINS が空。埋め込みを許すオリジンを指定するか、誰でも埋め込めることを承知で ALLOW_ANY_ORIGIN=true を付ける");
    }

    public bool OriginAllowed(string? origin) =>
        AllowedOrigins.Length == 0 || (origin is not null && AllowedOrigins.Contains(origin));
}
