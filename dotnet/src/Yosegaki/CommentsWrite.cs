using Microsoft.Data.Sqlite;

namespace Yosegaki;

public sealed record NewComment(
    string PageKey, long? ParentId, long? RootId, string Name, string? Email, string? EmailHash, string? Website,
    string BodyMd, string BodyHtml, string Status, string? VisitorHash, string IpHash, string? UserAgent, bool IsAdmin, bool Notify);

public sealed record CommentPatch(string BodyMd, string BodyHtml, string? Name, bool SetWebsite, string? Website);

public sealed record LikeResult(long Likes, bool Liked);
public sealed record DeleteResult(long Id, bool Tombstone);

/// <summary>コメントの書き込み (src/lib/server/comments.ts の後半)</summary>
public sealed partial class Comments
{
    public void UpsertPage(string key, string title, string url)
    {
        using var c = Open();
        Exec(c, """
            INSERT INTO page (key, title, url, created_at) VALUES ($key, $title, $url, $now)
            ON CONFLICT(key) DO UPDATE SET
                title = CASE WHEN excluded.title <> '' THEN excluded.title ELSE title END,
                url = CASE WHEN excluded.url <> '' THEN excluded.url ELSE url END
            """, cmd =>
        {
            Bind(cmd, "$key", key);
            Bind(cmd, "$title", title);
            Bind(cmd, "$url", url);
            Bind(cmd, "$now", Now());
        });
    }

    /// <summary>同じ IP から直近 window 秒に投稿された件数 (レート制限用)</summary>
    public long RecentByIp(string ipHash, int windowSec)
    {
        using var c = Open();
        return Scalar(c, "SELECT COUNT(*) FROM comment WHERE ip_hash = $ip AND created_at > $since", cmd =>
        {
            Bind(cmd, "$ip", ipHash);
            Bind(cmd, "$since", Now() - windowSec * 1000L);
        });
    }

    public CommentRow Insert(NewComment n, Viewer viewer)
    {
        var now = Now();
        long id;
        using (var c = Open())
        {
            id = Scalar(c, """
                INSERT INTO comment (page_key, parent_id, root_id, name, email, email_hash, website,
                    body_md, body_html, status, visitor_hash, ip_hash, user_agent, is_admin, notify,
                    created_at, updated_at)
                VALUES ($page, $parent, $root, $name, $email, $email_hash, $website, $md, $html, $status,
                    $visitor_hash, $ip, $ua, $is_admin, $notify, $now, $now)
                RETURNING id
                """, cmd =>
            {
                Bind(cmd, "$page", n.PageKey);
                Bind(cmd, "$parent", n.ParentId);
                Bind(cmd, "$root", n.RootId);
                Bind(cmd, "$name", n.Name);
                Bind(cmd, "$email", n.Email);
                Bind(cmd, "$email_hash", n.EmailHash);
                Bind(cmd, "$website", n.Website);
                Bind(cmd, "$md", n.BodyMd);
                Bind(cmd, "$html", n.BodyHtml);
                Bind(cmd, "$status", n.Status);
                Bind(cmd, "$visitor_hash", n.VisitorHash);
                Bind(cmd, "$ip", n.IpHash);
                Bind(cmd, "$ua", n.UserAgent);
                Bind(cmd, "$is_admin", n.IsAdmin ? 1 : 0);
                Bind(cmd, "$notify", n.Notify ? 1 : 0);
                Bind(cmd, "$now", now);
            });
        }
        return GetComment(id, viewer) ?? throw new InvalidOperationException("insert に失敗");
    }

    public CommentRow Update(long id, CommentPatch patch, Viewer viewer)
    {
        using (var c = Open())
            Exec(c, """
                UPDATE comment SET body_md = $md, body_html = $html,
                    name = COALESCE($name, name), website = CASE WHEN $set_website THEN $website ELSE website END,
                    edited = 1, updated_at = $now
                WHERE id = $id
                """, cmd =>
            {
                Bind(cmd, "$md", patch.BodyMd);
                Bind(cmd, "$html", patch.BodyHtml);
                Bind(cmd, "$name", patch.Name);
                Bind(cmd, "$set_website", patch.SetWebsite ? 1 : 0);
                Bind(cmd, "$website", patch.Website);
                Bind(cmd, "$now", Now());
                Bind(cmd, "$id", id);
            });
        return GetComment(id, viewer) ?? throw Api.NotFound();
    }

    /// <summary>
    /// 返信が付いているコメントは墓標 (deleted) にして残し、無ければ物理削除する。
    /// 物理削除で親の墓標が孤立したら、それも辿って消す
    /// </summary>
    public DeleteResult Delete(long id)
    {
        using var c = Open();
        // Microsoft.Data.Sqlite の SqliteTransaction は各コマンドに Transaction を付けないと例外になるので、SQL で張る
        Exec(c, "BEGIN");
        try
        {
            var tombstone = DeleteIn(c, id);
            Exec(c, "COMMIT");
            return new DeleteResult(id, tombstone);
        }
        catch
        {
            Exec(c, "ROLLBACK");
            throw;
        }
    }

    static bool DeleteIn(SqliteConnection c, long id)
    {
        (long? ParentId, string Status)? Get(long target)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT parent_id, status FROM comment WHERE id = $id";
            Bind(cmd, "$id", target);
            using var r = cmd.ExecuteReader();
            return r.Read() ? (r.IsDBNull(0) ? null : r.GetInt64(0), r.GetString(1)) : null;
        }
        bool HasChildren(long target) =>
            Scalar(c, "SELECT COUNT(*) FROM comment WHERE parent_id = $id", cmd => Bind(cmd, "$id", target)) > 0;

        var row = Get(id) ?? throw Api.NotFound();
        if (HasChildren(id))
        {
            Exec(c, """
                UPDATE comment SET status = 'deleted', body_md = '', body_html = '',
                    email = NULL, email_hash = NULL, website = NULL, notify = 0, updated_at = $now
                WHERE id = $id
                """, cmd =>
            {
                Bind(cmd, "$now", Now());
                Bind(cmd, "$id", id);
            });
            return true;
        }
        Exec(c, "DELETE FROM comment WHERE id = $id", cmd => Bind(cmd, "$id", id));
        var parentId = row.ParentId;
        while (parentId is { } p)
        {
            var parent = Get(p);
            if (parent?.Status != "deleted" || HasChildren(p)) break;
            Exec(c, "DELETE FROM comment WHERE id = $id", cmd => Bind(cmd, "$id", p));
            parentId = parent.Value.ParentId;
        }
        return false;
    }

    public CommentRow Approve(long id, Viewer viewer)
    {
        using (var c = Open())
            Exec(c, "UPDATE comment SET status = 'approved', updated_at = $now WHERE id = $id AND status = 'pending'", cmd =>
            {
                Bind(cmd, "$now", Now());
                Bind(cmd, "$id", id);
            });
        return GetComment(id, viewer) ?? throw Api.NotFound();
    }

    public LikeResult SetLike(long id, string visitor, bool value)
    {
        using var c = Open();
        if (value)
            Exec(c, "INSERT OR IGNORE INTO vote (comment_id, visitor_hash, created_at) VALUES ($id, $visitor, $now)", cmd =>
            {
                Bind(cmd, "$id", id);
                Bind(cmd, "$visitor", visitor);
                Bind(cmd, "$now", Now());
            });
        else
            Exec(c, "DELETE FROM vote WHERE comment_id = $id AND visitor_hash = $visitor", cmd =>
            {
                Bind(cmd, "$id", id);
                Bind(cmd, "$visitor", visitor);
            });
        return new LikeResult(Scalar(c, "SELECT COUNT(*) FROM vote WHERE comment_id = $id", cmd => Bind(cmd, "$id", id)), value);
    }
}
