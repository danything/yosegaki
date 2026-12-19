import { attr, cls, h, keyed, place, text } from "./dom";
import { Editor } from "./Editor";
import type { Store } from "./store";
import type { Comment } from "./types";
import { absoluteTime, relativeTime } from "./util";

/** コメント 1 件。root は返信を平らに抱える (返信の返信も根の下に並べる) */
export class CommentItem {
  readonly el: HTMLLIElement;
  private c!: Comment;
  private busy = false;

  private row: HTMLDivElement;
  private img = h("img", {
    class: "ysg-avatar",
    alt: "",
    loading: "lazy",
    width: 40,
    height: 40,
  });
  private blank = h("span", {
    class: "ysg-avatar ysg-avatar-blank",
    "aria-hidden": "true",
  });
  private main = h("div", { class: "ysg-main" });
  private meta = h("div", { class: "ysg-meta" });
  private deletedName: HTMLSpanElement;
  private link = h("a", {
    class: "ysg-name",
    rel: "nofollow noopener ugc",
    target: "_blank",
  });
  private name = h("span", { class: "ysg-name" });
  private adminTag: HTMLSpanElement;
  private pendingTag: HTMLSpanElement;
  private replyTo = h("span", { class: "ysg-replyto" });
  private time = h("time", { class: "ysg-time" });
  private edited: HTMLSpanElement;
  private body = h("div", { class: "ysg-body" });
  private html: string | null = null;
  private actions = h("div", { class: "ysg-actions" });
  private likeBtn: HTMLButtonElement;
  private heart = h("span", { "aria-hidden": "true" });
  private likes = document.createTextNode("");
  private replyBtn: HTMLButtonElement;
  private editBtn: HTMLButtonElement;
  private deleteBtn: HTMLButtonElement;
  private approveBtn: HTMLButtonElement;
  private editor: Editor | null = null;
  private replyEditor: Editor | null = null;
  private list = h("ul", { class: "ysg-replies" });
  private children = new Map<number, CommentItem>();

  constructor(
    private store: Store,
    private root: boolean,
  ) {
    const t = store.t;
    const act = (label: string, onclick: () => void, extra = "") =>
      h("button", { type: "button", class: `ysg-act${extra}`, onclick }, label);
    this.deletedName = h("span", { class: "ysg-name ysg-muted" }, t.deleted);
    this.adminTag = h("span", { class: "ysg-tag ysg-tag-admin" }, t.admin);
    this.pendingTag = h(
      "span",
      { class: "ysg-tag ysg-tag-pending" },
      t.pending,
    );
    this.edited = h("span", { class: "ysg-edited ysg-muted" }, t.edited);
    this.likeBtn = h(
      "button",
      { type: "button", "aria-label": t.like, onclick: () => this.like() },
      this.heart,
      this.likes,
    );
    this.replyBtn = act(t.reply, () => {
      store.editing = null;
      store.replyTo = store.replyTo === this.c.id ? null : this.c.id;
    });
    this.editBtn = act(t.edit, () => {
      store.replyTo = null;
      store.editing = store.editing === this.c.id ? null : this.c.id;
    });
    this.deleteBtn = act(t.delete, () => this.del());
    this.approveBtn = act(t.approve, () => this.approve(), " ysg-act-approve");
    this.row = h("div", { class: "ysg-row" });
    this.el = h("li");
  }

  update(c: Comment): void {
    this.c = c;
    const { store } = this;
    const deleted = c.status === "deleted";
    const pending = c.status === "pending";
    const editing = store.editing === c.id;
    cls(this.el, "ysg-comment", {
      "ysg-root": this.root,
      "ysg-reply": !this.root,
      "ysg-pending": pending,
      "ysg-deleted": deleted,
      "ysg-mine": c.is_mine,
    });
    attr(this.el, "id", `ysg-${c.id}`);

    if (c.avatar) attr(this.img, "src", c.avatar);

    let name: HTMLElement = this.deletedName;
    if (!deleted) {
      name = c.website ? this.link : this.name;
      if (c.website) attr(this.link, "href", c.website);
      text(name, c.name);
    }
    // 返信の返信だけ「@誰宛て」を出す。根への直接の返信は位置で分かる
    const showReplyTo = !this.root && c.parent_id !== c.root_id && !!c.reply_to;
    if (showReplyTo) text(this.replyTo, `@${c.reply_to}`);
    attr(this.time, "datetime", c.created_at);
    attr(this.time, "title", absoluteTime(c.created_at, store.lang));
    text(this.time, relativeTime(c.created_at, store.lang));
    place(this.meta, [
      name,
      !deleted && c.is_admin && this.adminTag,
      !deleted && pending && this.pendingTag,
      !deleted && showReplyTo && this.replyTo,
      this.time,
      c.edited && !deleted && this.edited,
    ]);

    if (editing) {
      this.editor ??= new Editor(store, {
        editId: c.id,
        initial: c.body_md,
        onclose: () => (store.editing = null),
      });
      this.editor.update();
    } else this.closeEditor();
    if (!deleted && !editing && this.html !== c.body_html) {
      this.body.innerHTML = c.body_html;
      this.html = c.body_html;
    }

    cls(this.likeBtn, "ysg-act ysg-like", { "ysg-liked": c.liked });
    attr(this.likeBtn, "disabled", pending || this.busy);
    text(this.heart, c.liked ? "♥" : "♡");
    text(this.likes, ` ${c.likes}`);
    place(this.actions, [
      this.likeBtn,
      !pending && this.replyBtn,
      c.can_edit && this.editBtn,
      c.can_edit && this.deleteBtn,
      !!store.admin && pending && this.approveBtn,
    ]);

    if (store.replyTo === c.id) {
      this.replyEditor ??= new Editor(store, {
        parentId: c.id,
        parentName: c.name,
        onclose: () => (store.replyTo = null),
      });
      this.replyEditor.update();
    } else this.closeReply();

    place(this.main, [
      this.meta,
      editing ? this.editor?.el : !deleted && this.body,
      !deleted && !editing && this.actions,
      this.replyEditor?.el,
    ]);
    place(this.row, [c.avatar ? this.img : this.blank, this.main]);

    const replies = this.root ? store.repliesOf(c.id) : [];
    place(
      this.list,
      keyed(this.children, replies, () => new CommentItem(store, false)),
      false,
    );
    place(this.el, [this.row, replies.length > 0 && this.list]);
  }

  destroy(): void {
    this.closeEditor();
    this.closeReply();
    for (const p of this.children.values()) p.destroy();
    this.children.clear();
  }

  private closeEditor(): void {
    this.editor?.destroy();
    this.editor = null;
  }

  private closeReply(): void {
    this.replyEditor?.destroy();
    this.replyEditor = null;
  }

  private async like(): Promise<void> {
    if (this.busy) return;
    this.busy = true;
    this.store.changed();
    try {
      await this.store.like(this.c);
    } catch (e) {
      this.store.error = this.store.message(e);
    } finally {
      this.busy = false;
      this.store.changed();
    }
  }

  private async del(): Promise<void> {
    if (!confirm(this.store.t.confirmDelete)) return;
    try {
      await this.store.remove(this.c.id);
    } catch (e) {
      this.store.error = this.store.message(e);
    }
  }

  private async approve(): Promise<void> {
    try {
      await this.store.approve(this.c.id);
    } catch (e) {
      this.store.error = this.store.message(e);
    }
  }
}
