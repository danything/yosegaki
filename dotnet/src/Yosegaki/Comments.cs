using System.Globalization;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace Yosegaki;

public sealed record Viewer(string? Visitor, bool Admin);

public sealed record CommentPage(string Key, string Title, string Url);

/// <summary>一覧の先頭の page。ページがまだ無ければ key だけ (TS の {key, ...null})</summary>
public sealed record PageInfo(
    string Key,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Url);

public sealed record PublicComment(
    long Id,
    long? ParentId,
    long? RootId,
    CommentPage Page,
    string Name,
    string? Avatar,
    string? Website,
    string BodyHtml,
    string BodyMd,
    string Status,
    long Likes,
    bool Liked,
    bool IsAdmin,
    bool IsMine,
    bool CanEdit,
    bool Edited,
    string? ReplyTo,
    string CreatedAt,
    string UpdatedAt);

public sealed record CommentList(PageInfo Page, List<PublicComment> Comments, long Total, long Count, int Limit, int Offset);

public enum Sort { Newest, Oldest, Popular }

/// <summary>コメントの DB (src/lib/server/db.ts と comments.ts)。スキーマは今のサーバと同じものを読み書きする</summary>
public sealed partial class Comments
{
    readonly string connectionString;
    readonly Settings settings;

    public Comments(Settings settings)
    {
        this.settings = settings;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(settings.DbPath))!);
        // busy_timeout は Microsoft.Data.Sqlite が DefaultTimeout の間 SQLITE_BUSY を待ち直す。foreign_keys は接続ごと
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = settings.DbPath,
            ForeignKeys = true,
            DefaultTimeout = 5,
        }.ToString();
        using var c = Open();
        Exec(c, "PRAGMA journal_mode = WAL;");
        foreach (var sql in Schema) Exec(c, sql);
    }

    // db.ts と同じ。CREATE ... IF NOT EXISTS なので今の DB にはそのまま何もしない
    static readonly string[] Schema =
    [
        """
        CREATE TABLE IF NOT EXISTS page (
            key TEXT PRIMARY KEY,
            title TEXT NOT NULL DEFAULT '',
            url TEXT NOT NULL DEFAULT '',
            created_at INTEGER NOT NULL
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS comment (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            page_key TEXT NOT NULL REFERENCES page(key),
            parent_id INTEGER REFERENCES comment(id),
            root_id INTEGER REFERENCES comment(id),
            name TEXT NOT NULL,
            email TEXT,
            email_hash TEXT,
            website TEXT,
            body_md TEXT NOT NULL,
            body_html TEXT NOT NULL,
            status TEXT NOT NULL DEFAULT 'approved',
            visitor_hash TEXT,
            ip_hash TEXT,
            user_agent TEXT,
            is_admin INTEGER NOT NULL DEFAULT 0,
            notify INTEGER NOT NULL DEFAULT 0,
            edited INTEGER NOT NULL DEFAULT 0,
            created_at INTEGER NOT NULL,
            updated_at INTEGER NOT NULL
        )
        """,
        "CREATE INDEX IF NOT EXISTS comment_page ON comment(page_key, root_id, created_at)",
        "CREATE INDEX IF NOT EXISTS comment_root ON comment(root_id)",
        "CREATE INDEX IF NOT EXISTS comment_parent ON comment(parent_id)",
        "CREATE INDEX IF NOT EXISTS comment_visitor ON comment(visitor_hash)",
        "CREATE INDEX IF NOT EXISTS comment_status ON comment(status, id)",
        "CREATE INDEX IF NOT EXISTS comment_ip ON comment(ip_hash, created_at)",
        """
        CREATE TABLE IF NOT EXISTS vote (
            comment_id INTEGER NOT NULL REFERENCES comment(id) ON DELETE CASCADE,
            visitor_hash TEXT NOT NULL,
            created_at INTEGER NOT NULL,
            PRIMARY KEY (comment_id, visitor_hash)
        )
        """,
    ];

    internal SqliteConnection Open()
    {
        var c = new SqliteConnection(connectionString);
        c.Open();
        return c;
    }

    static void Exec(SqliteConnection c, string sql, Action<SqliteCommand>? bind = null)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        bind?.Invoke(cmd);
        cmd.ExecuteNonQuery();
    }

    const string Select = """
        SELECT c.*,
            (SELECT COUNT(*) FROM vote v WHERE v.comment_id = c.id) AS likes,
            EXISTS(SELECT 1 FROM vote v WHERE v.comment_id = c.id AND v.visitor_hash = $visitor) AS liked,
            p.title AS page_title,
            p.url AS page_url,
            parent.name AS parent_name
        FROM comment c
        JOIN page p ON p.key = c.page_key
        LEFT JOIN comment parent ON parent.id = c.parent_id
        """;

    // 承認待ちは本人と管理者にだけ見える。削除済みは返信が残っている墓標なので一覧には出す (中身は返さない)
    const string Visible = """
        (
            c.status = 'approved' OR c.status = 'deleted'
            OR (c.status = 'pending' AND ($admin = 1 OR (c.visitor_hash IS NOT NULL AND c.visitor_hash = $visitor)))
        )
        """;

    static List<CommentRow> ReadRows(SqliteCommand cmd)
    {
        using var r = cmd.ExecuteReader();
        int O(string name) => r.GetOrdinal(name);
        var (id, pageKey, parentId, rootId, name, email, emailHash, website, bodyMd, bodyHtml, status, visitorHash, isAdmin, notify, edited, createdAt, updatedAt) =
            (O("id"), O("page_key"), O("parent_id"), O("root_id"), O("name"), O("email"), O("email_hash"), O("website"), O("body_md"), O("body_html"), O("status"), O("visitor_hash"), O("is_admin"), O("notify"), O("edited"), O("created_at"), O("updated_at"));
        var (likes, liked, pageTitle, pageUrl, parentName) = (O("likes"), O("liked"), O("page_title"), O("page_url"), O("parent_name"));
        string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
        long? L(int i) => r.IsDBNull(i) ? null : r.GetInt64(i);
        var rows = new List<CommentRow>();
        while (r.Read())
        {
            rows.Add(new CommentRow(
                r.GetInt64(id), r.GetString(pageKey), L(parentId), L(rootId), r.GetString(name), S(email), S(emailHash), S(website),
                r.GetString(bodyMd), r.GetString(bodyHtml), r.GetString(status), S(visitorHash), r.GetInt64(isAdmin) == 1, r.GetInt64(notify) == 1,
                r.GetInt64(edited) == 1, r.GetInt64(createdAt), r.GetInt64(updatedAt), r.GetInt64(likes), r.GetInt64(liked) == 1,
                r.GetString(pageTitle), r.GetString(pageUrl), S(parentName)));
        }
        return rows;
    }

    internal static void Bind(SqliteCommand cmd, string name, object? value) =>
        cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);

    static void BindViewer(SqliteCommand cmd, Viewer viewer)
    {
        Bind(cmd, "$visitor", viewer.Visitor);
        Bind(cmd, "$admin", viewer.Admin ? 1 : 0);
    }

    static List<CommentRow> Rows(SqliteConnection c, string sql, Action<SqliteCommand> bind)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        bind(cmd);
        return ReadRows(cmd);
    }

    static long Scalar(SqliteConnection c, string sql, Action<SqliteCommand> bind)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        bind(cmd);
        return (long)cmd.ExecuteScalar()!;
    }

    internal static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>JS の Date#toISOString と同じ形 (ミリ秒 3 桁、Z)</summary>
    internal static string Iso(long ms) =>
        DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    string? AvatarUrl(CommentRow row)
    {
        if (!settings.Gravatar) return null;
        // メール無しでも名前から identicon を出す。f=y で gravatar 側の画像は引かない
        var hash = row.EmailHash ?? Auth.Sha256Hex(row.Name)[..16];
        var forced = row.EmailHash is null ? "&f=y" : "";
        return $"https://www.gravatar.com/avatar/{hash}?d=identicon&s=80{forced}";
    }

    public PublicComment ToPublic(CommentRow row, Viewer viewer, long? now = null)
    {
        var deleted = row.Status == "deleted";
        var mine = viewer.Visitor is not null && row.VisitorHash == viewer.Visitor;
        var withinWindow = settings.OwnerEditMinutes == 0 || (now ?? Now()) - row.CreatedAt < settings.OwnerEditMinutes * 60_000L;
        return new PublicComment(
            row.Id, row.ParentId, row.RootId,
            new CommentPage(row.PageKey, row.PageTitle, row.PageUrl),
            deleted ? "" : row.Name,
            deleted ? null : AvatarUrl(row),
            deleted ? null : row.Website,
            deleted ? "" : row.BodyHtml,
            deleted ? "" : row.BodyMd,
            row.Status, row.Likes, row.Liked, row.IsAdmin, mine,
            !deleted && (viewer.Admin || (mine && withinWindow)),
            row.Edited, row.ParentName, Iso(row.CreatedAt), Iso(row.UpdatedAt));
    }

    public PageInfo? GetPage(string key)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT title, url FROM page WHERE key = $key";
        Bind(cmd, "$key", key);
        using var r = cmd.ExecuteReader();
        return r.Read() ? new PageInfo(key, r.GetString(0), r.GetString(1)) : null;
    }

    public CommentRow? GetComment(long id, Viewer viewer)
    {
        using var c = Open();
        return Rows(c, $"{Select} WHERE c.id = $id", cmd =>
        {
            Bind(cmd, "$id", id);
            Bind(cmd, "$visitor", viewer.Visitor);
        }).FirstOrDefault();
    }

    public CommentList ListPage(string pageKey, Sort sort, int limit, int offset, Viewer viewer)
    {
        var order = sort switch
        {
            Sort.Oldest => "c.created_at ASC, c.id ASC",
            Sort.Popular => "likes DESC, c.created_at DESC, c.id DESC",
            _ => "c.created_at DESC, c.id DESC",
        };
        var page = GetPage(pageKey) ?? new PageInfo(pageKey, null, null);
        using var c = Open();
        var roots = Rows(c, $"{Select} WHERE c.page_key = $page AND c.root_id IS NULL AND {Visible} ORDER BY {order} LIMIT $limit OFFSET $offset", cmd =>
        {
            BindViewer(cmd, viewer);
            Bind(cmd, "$page", pageKey);
            Bind(cmd, "$limit", limit);
            Bind(cmd, "$offset", offset);
        });

        List<CommentRow> replies = [];
        if (roots.Count > 0)
        {
            // id は DB から来た整数だけなので、TS と同じく IN にそのまま並べる
            var ids = string.Join(',', roots.Select(r => r.Id.ToString(CultureInfo.InvariantCulture)));
            replies = Rows(c, $"{Select} WHERE c.root_id IN ({ids}) AND {Visible} ORDER BY c.created_at ASC, c.id ASC", cmd => BindViewer(cmd, viewer));
        }

        var total = Scalar(c, $"SELECT COUNT(*) FROM comment c WHERE c.page_key = $page AND c.root_id IS NULL AND {Visible}", cmd =>
        {
            BindViewer(cmd, viewer);
            Bind(cmd, "$page", pageKey);
        });
        var count = Scalar(c, "SELECT COUNT(*) FROM comment WHERE page_key = $page AND status = 'approved'", cmd => Bind(cmd, "$page", pageKey));

        var now = Now();
        var comments = roots.Concat(replies).Select(r => ToPublic(r, viewer, now)).ToList();
        return new CommentList(page, comments, total, count, limit, offset);
    }

    /// <summary>ページごとの承認済みの件数。並びは渡した順 (JS のオブジェクトと同じ)</summary>
    public Dictionary<string, long> Counts(IReadOnlyList<string> keys)
    {
        var output = keys.ToDictionary(k => k, _ => 0L);
        if (keys.Count == 0) return output;
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT page_key, COUNT(*) FROM comment WHERE status = 'approved' AND page_key IN ({string.Join(',', keys.Select((_, i) => $"$k{i}"))}) GROUP BY page_key";
        for (var i = 0; i < keys.Count; i++) Bind(cmd, $"$k{i}", keys[i]);
        using var r = cmd.ExecuteReader();
        while (r.Read()) output[r.GetString(0)] = r.GetInt64(1);
        return output;
    }

    public sealed record Feed(long? Before, int Limit, Viewer Viewer);

    List<PublicComment> FeedOf(string where, Feed feed, Action<SqliteCommand>? extra = null)
    {
        using var c = Open();
        var rows = Rows(c, $"{Select} WHERE {where} AND ($before IS NULL OR c.id < $before) ORDER BY c.id DESC LIMIT $limit", cmd =>
        {
            BindViewer(cmd, feed.Viewer);
            Bind(cmd, "$before", feed.Before);
            Bind(cmd, "$limit", feed.Limit);
            extra?.Invoke(cmd);
        });
        var now = Now();
        return [.. rows.Select(r => ToPublic(r, feed.Viewer, now))];
    }

    /// <summary>サイト全体の新着</summary>
    public List<PublicComment> Recent(Feed feed) => FeedOf("c.status = 'approved'", feed);

    /// <summary>自分が書いたもの (承認待ち含む)</summary>
    public List<PublicComment> Mine(Feed feed) =>
        feed.Viewer.Visitor is null ? [] : FeedOf("c.visitor_hash = $visitor AND c.status <> 'deleted'", feed);

    /// <summary>自分のコメントに付いた返信</summary>
    public List<PublicComment> RepliesToMe(Feed feed) =>
        feed.Viewer.Visitor is null ? [] : FeedOf("""
            c.status = 'approved' AND parent.visitor_hash = $visitor
            AND (c.visitor_hash IS NULL OR c.visitor_hash <> $visitor)
            """, feed);

    public List<PublicComment> Pending(Feed feed) => FeedOf("c.status = 'pending'", feed);

    public List<PublicComment> Search(string q, string? status, Feed feed)
    {
        var like = $"%{q.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal)}%";
        return FeedOf("""
            ($status IS NULL OR c.status = $status)
            AND ($q = '' OR c.body_md LIKE $like ESCAPE '\' OR c.name LIKE $like ESCAPE '\'
                OR c.email LIKE $like ESCAPE '\' OR c.page_key LIKE $like ESCAPE '\')
            """, feed, cmd =>
        {
            Bind(cmd, "$status", status);
            Bind(cmd, "$q", q);
            Bind(cmd, "$like", like);
        });
    }
}

/// <summary>DB の 1 行と、一覧で足す列 (いいねの数・ページ・返信先の名前)</summary>
public sealed record CommentRow(
    long Id, string PageKey, long? ParentId, long? RootId, string Name, string? Email, string? EmailHash, string? Website,
    string BodyMd, string BodyHtml, string Status, string? VisitorHash, bool IsAdmin, bool Notify, bool Edited,
    long CreatedAt, long UpdatedAt, long Likes, bool Liked, string PageTitle, string PageUrl, string? ParentName);
