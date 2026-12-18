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
public sealed class Comments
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

    static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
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

    sealed record Row(
        long Id, string PageKey, long? ParentId, long? RootId, string Name, string? EmailHash, string? Website,
        string BodyMd, string BodyHtml, string Status, string? VisitorHash, bool IsAdmin, bool Edited,
        long CreatedAt, long UpdatedAt, long Likes, bool Liked, string PageTitle, string PageUrl, string? ParentName);

    static List<Row> ReadRows(SqliteCommand cmd)
    {
        using var r = cmd.ExecuteReader();
        int O(string name) => r.GetOrdinal(name);
        var (id, pageKey, parentId, rootId, name, emailHash, website, bodyMd, bodyHtml, status, visitorHash, isAdmin, edited, createdAt, updatedAt, likes, liked, pageTitle, pageUrl, parentName) =
            (O("id"), O("page_key"), O("parent_id"), O("root_id"), O("name"), O("email_hash"), O("website"), O("body_md"), O("body_html"), O("status"), O("visitor_hash"), O("is_admin"), O("edited"), O("created_at"), O("updated_at"), O("likes"), O("liked"), O("page_title"), O("page_url"), O("parent_name"));
        string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
        long? L(int i) => r.IsDBNull(i) ? null : r.GetInt64(i);
        var rows = new List<Row>();
        while (r.Read())
        {
            rows.Add(new Row(
                r.GetInt64(id), r.GetString(pageKey), L(parentId), L(rootId), r.GetString(name), S(emailHash), S(website),
                r.GetString(bodyMd), r.GetString(bodyHtml), r.GetString(status), S(visitorHash), r.GetInt64(isAdmin) == 1, r.GetInt64(edited) == 1,
                r.GetInt64(createdAt), r.GetInt64(updatedAt), r.GetInt64(likes), r.GetInt64(liked) == 1, r.GetString(pageTitle), r.GetString(pageUrl), S(parentName)));
        }
        return rows;
    }

    static void Bind(SqliteCommand cmd, string name, object? value) =>
        cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);

    static void BindViewer(SqliteCommand cmd, Viewer viewer)
    {
        Bind(cmd, "$visitor", viewer.Visitor);
        Bind(cmd, "$admin", viewer.Admin ? 1 : 0);
    }

    /// <summary>JS の Date#toISOString と同じ形 (ミリ秒 3 桁、Z)</summary>
    static string Iso(long ms) =>
        DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    string? AvatarUrl(Row row)
    {
        if (!settings.Gravatar) return null;
        // メール無しでも名前から identicon を出す。f=y で gravatar 側の画像は引かない
        var hash = row.EmailHash ?? Auth.Sha256Hex(row.Name)[..16];
        var forced = row.EmailHash is null ? "&f=y" : "";
        return $"https://www.gravatar.com/avatar/{hash}?d=identicon&s=80{forced}";
    }

    PublicComment ToPublic(Row row, Viewer viewer, long now)
    {
        var deleted = row.Status == "deleted";
        var mine = viewer.Visitor is not null && row.VisitorHash == viewer.Visitor;
        var withinWindow = settings.OwnerEditMinutes == 0 || now - row.CreatedAt < settings.OwnerEditMinutes * 60_000L;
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

    public CommentList ListPage(string pageKey, Sort sort, int limit, int offset, Viewer viewer)
    {
        var order = sort switch
        {
            Sort.Oldest => "c.created_at ASC, c.id ASC",
            Sort.Popular => "likes DESC, c.created_at DESC, c.id DESC",
            _ => "c.created_at DESC, c.id DESC",
        };
        using var c = Open();

        PageInfo page;
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT title, url FROM page WHERE key = $key";
            Bind(cmd, "$key", pageKey);
            using var r = cmd.ExecuteReader();
            page = r.Read() ? new PageInfo(pageKey, r.GetString(0), r.GetString(1)) : new PageInfo(pageKey, null, null);
        }

        List<Row> roots;
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"{Select} WHERE c.page_key = $page AND c.root_id IS NULL AND {Visible} ORDER BY {order} LIMIT $limit OFFSET $offset";
            BindViewer(cmd, viewer);
            Bind(cmd, "$page", pageKey);
            Bind(cmd, "$limit", limit);
            Bind(cmd, "$offset", offset);
            roots = ReadRows(cmd);
        }

        List<Row> replies = [];
        if (roots.Count > 0)
        {
            using var cmd = c.CreateCommand();
            // id は DB から来た整数だけなので、TS と同じく IN にそのまま並べる
            var ids = string.Join(',', roots.Select(r => r.Id.ToString(CultureInfo.InvariantCulture)));
            cmd.CommandText = $"{Select} WHERE c.root_id IN ({ids}) AND {Visible} ORDER BY c.created_at ASC, c.id ASC";
            BindViewer(cmd, viewer);
            replies = ReadRows(cmd);
        }

        long total, count;
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"SELECT COUNT(*) FROM comment c WHERE c.page_key = $page AND c.root_id IS NULL AND {Visible}";
            BindViewer(cmd, viewer);
            Bind(cmd, "$page", pageKey);
            total = (long)cmd.ExecuteScalar()!;
        }
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM comment WHERE page_key = $page AND status = 'approved'";
            Bind(cmd, "$page", pageKey);
            count = (long)cmd.ExecuteScalar()!;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var comments = roots.Concat(replies).Select(r => ToPublic(r, viewer, now)).ToList();
        return new CommentList(page, comments, total, count, limit, offset);
    }
}
