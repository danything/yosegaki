using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Yosegaki.Tests;

[TestClass]
public sealed class CommentsTests
{
    const string Page = "https://blog.example/a";
    static readonly string Alice = Auth.VisitorHash("alice-visitor")!;
    static readonly string Bob = Auth.VisitorHash("bob-visitor-1")!;

    sealed class TempDb : IDisposable
    {
        public string Dir { get; } = Directory.CreateTempSubdirectory("yosegaki-").FullName;
        public string Path => System.IO.Path.Combine(Dir, "data", "yosegaki.db");

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(Dir, recursive: true);
        }
    }

    static void Exec(Comments comments, string sql)
    {
        using var c = comments.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    static Comments Seed(TempDb db)
    {
        var comments = new Comments(new Settings { DbPath = db.Path, Secret = "s" });
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Exec(comments, $"""
            INSERT INTO page (key, title, url, created_at) VALUES ('{Page}', '記事', '{Page}', 0);
            INSERT INTO comment (id, page_key, name, email_hash, body_md, body_html, status, visitor_hash, created_at, updated_at)
              VALUES (1, '{Page}', '太郎', NULL, 'a <b>', '<p>a &lt;b&gt;</p>', 'approved', '{Alice}', 1000, 1000);
            INSERT INTO comment (id, page_key, parent_id, root_id, name, body_md, body_html, status, visitor_hash, created_at, updated_at)
              VALUES (2, '{Page}', 1, 1, 'bob', 'pending', '<p>pending</p>', 'pending', '{Bob}', 2000, 2000);
            INSERT INTO comment (id, page_key, name, body_md, body_html, status, created_at, updated_at)
              VALUES (3, '{Page}', '', '', '', 'deleted', 3000, 3000);
            INSERT INTO comment (id, page_key, parent_id, root_id, name, body_md, body_html, status, visitor_hash, created_at, updated_at)
              VALUES (4, '{Page}', 3, 3, 'alice', 'reply', '<p>reply</p>', 'approved', '{Alice}', {now}, {now});
            INSERT INTO vote (comment_id, visitor_hash, created_at) VALUES (1, '{Bob}', 0);
            """);
        return comments;
    }

    [TestMethod]
    public void 承認待ちは本人と管理者にだけ見える()
    {
        using var db = new TempDb();
        var comments = Seed(db);
        int[] Ids(Viewer v) => [.. comments.ListPage(Page, Sort.Oldest, 50, 0, v).Comments.Select(c => (int)c.Id)];

        Assert.AreSequenceEqual(new[] { 1, 3, 4 }, Ids(new Viewer(null, false)));
        Assert.AreSequenceEqual(new[] { 1, 3, 2, 4 }, Ids(new Viewer(Bob, false)));
        Assert.AreSequenceEqual(new[] { 1, 3, 2, 4 }, Ids(new Viewer(null, true)));
        var list = comments.ListPage(Page, Sort.Newest, 50, 0, new Viewer(null, false));
        Assert.AreEqual(2L, list.Total);
        Assert.AreEqual(2L, list.Count);
    }

    [TestMethod]
    public void 一覧のJSONは今のサーバと同じ形()
    {
        using var db = new TempDb();
        var comments = Seed(db);
        var list = comments.ListPage(Page, Sort.Oldest, 50, 0, new Viewer(Bob, false));
        var json = JsonSerializer.Serialize(list, App.Json.CommentList);
        var root = JsonNode.Parse(json)!.AsObject();
        Assert.AreSequenceEqual(new[] { "page", "comments", "total", "count", "limit", "offset" }, root.Select(p => p.Key).ToArray());

        var first = root["comments"]![0]!.AsObject();
        Assert.AreSequenceEqual(
            new[] { "id", "parent_id", "root_id", "page", "name", "avatar", "website", "body_html", "body_md", "status", "likes", "liked", "is_admin", "is_mine", "can_edit", "edited", "reply_to", "created_at", "updated_at" },
            first.Select(p => p.Key).ToArray());
        Assert.AreEqual("1970-01-01T00:00:01.000Z", (string?)first["created_at"]);
        Assert.AreEqual(1L, (long?)first["likes"]);
        Assert.IsTrue((bool?)first["liked"]);
        // メールが無いので名前から identicon (printf '太郎' | sha256sum の頭 16 桁)
        Assert.AreEqual("https://www.gravatar.com/avatar/3e63216aec8dbdf6?d=identicon&s=80&f=y", (string?)first["avatar"]);
        Assert.Contains("\"body_html\":\"<p>a &lt;b&gt;</p>\"", json);

        // 墓標は中身を返さない。返信の reply_to は親の名前 (墓標なので空)
        var tomb = root["comments"]![1]!.AsObject();
        Assert.AreEqual("deleted", (string?)tomb["status"]);
        Assert.IsNull(tomb["avatar"]);
        Assert.IsFalse((bool?)tomb["can_edit"]);
    }

    [TestMethod]
    public void まだ無いページはkeyだけを返す()
    {
        using var db = new TempDb();
        var comments = new Comments(new Settings { DbPath = db.Path, Secret = "s" });
        var list = comments.ListPage("https://blog.example/none", Sort.Newest, 50, 0, new Viewer(null, false));
        var json = JsonSerializer.Serialize(list.Page, App.Json.PageInfo);
        Assert.AreEqual("""{"key":"https://blog.example/none"}""", json);
        Assert.IsEmpty(list.Comments);
    }

    [TestMethod]
    public void 本人は編集の期限の間だけ編集できる()
    {
        using var db = new TempDb();
        var comments = Seed(db);
        var list = comments.ListPage(Page, Sort.Oldest, 50, 0, new Viewer(Alice, false)).Comments;
        // 1 は 1970 年 (期限切れ)、4 は今
        Assert.IsFalse(list.Single(c => c.Id == 1).CanEdit);
        Assert.IsTrue(list.Single(c => c.Id == 1).IsMine);
        Assert.IsTrue(list.Single(c => c.Id == 4).CanEdit);
    }

    [TestMethod]
    public void 検索のLIKEは記号をそのまま探す()
    {
        using var db = new TempDb();
        var comments = Seed(db);
        Exec(comments, $"""
            INSERT INTO comment (id, page_key, name, body_md, body_html, status, created_at, updated_at) VALUES
              (5, '{Page}', 'n', '100%', '', 'approved', 0, 0),
              (6, '{Page}', 'n', '1000', '', 'approved', 0, 0),
              (7, '{Page}', 'n', 'a_b', '', 'approved', 0, 0),
              (8, '{Page}', 'n', 'axb', '', 'approved', 0, 0),
              (9, '{Page}', 'n', 'c\d', '', 'approved', 0, 0),
              (10, '{Page}', 'n', 'cd', '', 'approved', 0, 0);
            """);
        long[] Ids(string q, string? status = null) =>
            [.. comments.Search(q, status, new Comments.Feed(null, 100, new Viewer(null, true))).Select(c => c.Id)];
        Assert.AreSequenceEqual(new long[] { 5 }, Ids("0%"));
        Assert.AreSequenceEqual(new long[] { 7 }, Ids("a_"));
        Assert.AreSequenceEqual(new long[] { 9 }, Ids("c\\"));
        Assert.AreSequenceEqual(new long[] { 2 }, Ids("", "pending"));
    }

    [TestMethod]
    public void 数と自分への返信()
    {
        using var db = new TempDb();
        var comments = Seed(db);
        var counts = comments.Counts(["https://blog.example/none", Page]);
        Assert.AreSequenceEqual(new[] { "https://blog.example/none", Page }, counts.Keys.ToArray());
        // 承認済みは 1 と 4 だけ
        Assert.AreEqual(2, counts[Page]);
        Assert.AreEqual(0, counts["https://blog.example/none"]);
        // 2 (bob の返信) は承認待ちなので alice への返信に出ない。4 は alice が墓標に付けた返信
        Assert.IsEmpty(comments.RepliesToMe(new Comments.Feed(null, 20, new Viewer(Alice, false))));
        Assert.IsEmpty(comments.RepliesToMe(new Comments.Feed(null, 20, new Viewer(null, false))));
        Exec(comments, "UPDATE comment SET status = 'approved' WHERE id = 2");
        Assert.AreSequenceEqual(new long[] { 2 },
            comments.RepliesToMe(new Comments.Feed(null, 20, new Viewer(Alice, false))).Select(c => c.Id).ToArray());
    }
}
