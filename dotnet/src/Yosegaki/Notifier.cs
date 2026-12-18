namespace Yosegaki;

/// <summary>新着の知らせ (src/lib/server/notify.ts)。メールと webhook は次の PR で入れる</summary>
public sealed class Notifier
{
    /// <summary>投稿直後。裏で送るので待たない</summary>
    public void OnCreated(CommentRow row) => _ = row;

    public void OnApproved(CommentRow row) => _ = row;
}
