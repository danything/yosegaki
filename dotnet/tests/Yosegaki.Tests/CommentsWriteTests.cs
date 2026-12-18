using Microsoft.Data.Sqlite;

namespace Yosegaki.Tests;

[TestClass]
public sealed class CommentsWriteTests
{
    const string Page = "https://blog.example/a";

    sealed class Db : IDisposable
    {
        readonly string dir = Directory.CreateTempSubdirectory("yosegaki-").FullName;

        public Comments Comments { get; }

        public Db() => Comments = new Comments(new Settings { DbPath = Path.Combine(dir, "yosegaki.db"), Secret = "s" });

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }

        public long Add(long? parent, string ip = "ip")
        {
            var root = parent is { } p ? Comments.GetComment(p, Viewer)!.RootId ?? p : (long?)null;
            return Comments.Insert(new NewComment(Page, parent, root, "n", null, null, null, "b", "<p>b</p>", "approved",
                null, ip, null, false, false), Viewer).Id;
        }

        public static readonly Viewer Viewer = new(null, true);
    }

    [TestMethod]
    public void 墓標は返信が無くなったら一緒に消える()
    {
        using var db = new Db();
        db.Comments.UpsertPage(Page, "", "");
        var a = db.Add(null);
        var b = db.Add(a);
        var c = db.Add(b);
        Assert.AreEqual(new DeleteResult(a, true), db.Comments.Delete(a));
        Assert.AreEqual(new DeleteResult(b, true), db.Comments.Delete(b));
        // c を消すと b、a と墓標が上へ順に消える
        Assert.AreEqual(new DeleteResult(c, false), db.Comments.Delete(c));
        Assert.IsNull(db.Comments.GetComment(a, Db.Viewer));
        Assert.ThrowsExactly<ApiException>(() => db.Comments.Delete(a));
    }

    [TestMethod]
    public void いいねは何度送っても同じ()
    {
        using var db = new Db();
        db.Comments.UpsertPage(Page, "", "");
        var a = db.Add(null);
        Assert.AreEqual(new LikeResult(1, true), db.Comments.SetLike(a, "v", true));
        Assert.AreEqual(new LikeResult(1, true), db.Comments.SetLike(a, "v", true));
        Assert.AreEqual(new LikeResult(0, false), db.Comments.SetLike(a, "v", false));
    }

    [TestMethod]
    public void レート制限はIPごとに数える()
    {
        using var db = new Db();
        db.Comments.UpsertPage(Page, "", "");
        db.Add(null, "x");
        db.Add(null, "x");
        db.Add(null, "y");
        Assert.AreEqual(2, db.Comments.RecentByIp("x", 60));
        Assert.AreEqual(0, db.Comments.RecentByIp("z", 60));
    }
}
