// 通知センター (新着・自分宛ての返信・自分の書き込み・管理者なら承認待ちと検索)。
// 開くまで要らないので別チャンクで読む。
import { attr, cls, h, keyed, place, text } from "./dom";
import type { Store } from "./store";
import type { Comment } from "./types";
import { excerpt, relativeTime } from "./util";

type Tab = "recent" | "replies" | "mine" | "pending" | "search";

class FeedItem {
  readonly el = h("li");
  private c!: Comment;
  private img = h("img", {
    class: "ysg-avatar ysg-avatar-sm",
    alt: "",
    loading: "lazy",
    width: 28,
    height: 28,
  });
  private main = h("div", { class: "ysg-feed-main" });
  private meta = h("div", { class: "ysg-meta" });
  private name = h("span", { class: "ysg-name" });
  private adminTag: HTMLSpanElement;
  private pendingTag: HTMLSpanElement;
  private time = h("time", { class: "ysg-time" });
  private page: HTMLAnchorElement;
  private excerpt = h("p", { class: "ysg-feed-text" });
  private actions = h("div", { class: "ysg-actions" });
  private approveBtn: HTMLButtonElement;
  private deleteBtn: HTMLButtonElement;

  constructor(private center: Center) {
    const t = center.store.t;
    this.adminTag = h("span", { class: "ysg-tag ysg-tag-admin" }, t.admin);
    this.pendingTag = h(
      "span",
      { class: "ysg-tag ysg-tag-pending" },
      t.pending,
    );
    this.page = h("a", {
      class: "ysg-feed-page",
      onclick: (ev: MouseEvent) => center.jump(ev, this.c),
    });
    this.approveBtn = h(
      "button",
      {
        type: "button",
        class: "ysg-act ysg-act-approve",
        onclick: () => center.approve(this.c),
      },
      t.approve,
    );
    this.deleteBtn = h(
      "button",
      { type: "button", class: "ysg-act", onclick: () => center.del(this.c) },
      t.delete,
    );
  }

  update(c: Comment): void {
    this.c = c;
    const store = this.center.store;
    const t = store.t;
    const pending = c.status === "pending";
    cls(this.el, "ysg-feed-item", { "ysg-pending": pending });
    if (c.avatar) attr(this.img, "src", c.avatar);
    text(this.name, c.status === "deleted" ? t.deleted : c.name);
    attr(this.time, "datetime", c.created_at);
    text(this.time, relativeTime(c.created_at, store.lang));
    place(this.meta, [
      this.name,
      c.is_admin && this.adminTag,
      pending && this.pendingTag,
      this.time,
    ]);
    attr(this.page, "href", `${c.page.url || c.page.key}#ysg-${c.id}`);
    text(this.page, c.page.title || c.page.key);
    text(this.excerpt, excerpt(c.body_html));
    const admin = !!store.admin && c.status !== "deleted";
    place(this.actions, [pending && this.approveBtn, this.deleteBtn]);
    place(this.main, [
      this.meta,
      this.page,
      this.excerpt,
      admin && this.actions,
    ]);
    place(this.el, [c.avatar && this.img, this.main]);
  }

  destroy(): void {}
}

export class Center {
  readonly el = h("div", { class: "ysg-center" });
  private tab: Tab = "recent";
  private items: Comment[] = [];
  private nextBefore: number | null = null;
  private loading = false;
  private error = "";
  private loginError = "";
  private oidcBusy = false;

  private tabsEl = h("div", { class: "ysg-tabs", role: "tablist" });
  private tabBtns = new Map<Tab, [HTMLButtonElement, HTMLSpanElement]>();
  private search: HTMLFormElement;
  private query: HTMLInputElement;
  private searchBtn: HTMLButtonElement;
  private errorEl = h("p", { class: "ysg-error" });
  private feed = h("ul");
  private parts = new Map<number, FeedItem>();
  private empty = h("li", { class: "ysg-empty" });
  private more: HTMLButtonElement;
  private foot = h("div", { class: "ysg-center-foot" });
  private loginAs = h("span", { class: "ysg-muted" });
  private logoutBtn: HTMLButtonElement;
  private login = h("div", { class: "ysg-login" });
  private loginBtn: HTMLButtonElement;
  private loginErrorEl = h("span", { class: "ysg-error" });

  constructor(readonly store: Store) {
    const t = store.t;
    this.query = h("input", {
      class: "ysg-input",
      type: "search",
      placeholder: t.searchPlaceholder,
    });
    this.searchBtn = h(
      "button",
      { type: "submit", class: "ysg-btn" },
      t.tabs.search,
    );
    this.search = h(
      "form",
      {
        class: "ysg-search",
        onsubmit: (ev: Event) => {
          ev.preventDefault();
          this.open("search");
        },
      },
      this.query,
      " ",
      this.searchBtn,
    );
    this.more = h(
      "button",
      {
        type: "button",
        class: "ysg-btn ysg-more",
        onclick: () => this.open(this.tab, true),
      },
      t.loadMore,
    );
    this.logoutBtn = h(
      "button",
      { type: "button", class: "ysg-act", onclick: () => store.logout() },
      t.logout,
    );
    this.loginBtn = h("button", {
      type: "button",
      class: "ysg-btn",
      onclick: () => this.doLogin(),
    });
    // 未読があるなら返信タブから開く
    this.open(store.unread > 0 ? "replies" : "recent");
  }

  private get tabs(): Tab[] {
    return this.store.admin
      ? ["recent", "replies", "mine", "pending", "search"]
      : ["recent", "replies", "mine"];
  }

  update(): void {
    const { store } = this;
    const t = store.t;
    const tabs = this.tabs;
    if (!tabs.includes(this.tab)) this.tab = "recent";
    place(
      this.tabsEl,
      tabs.map((key) => {
        let b = this.tabBtns.get(key);
        if (!b) {
          const badge = h("span", { class: "ysg-badge" });
          const btn = h(
            "button",
            { type: "button", role: "tab", onclick: () => this.open(key) },
            // バッジとの間の空白 (無くても付けておく。前の版と同じ)
            `${t.tabs[key]} `,
          );
          b = [btn, badge];
          this.tabBtns.set(key, b);
        }
        const [btn, badge] = b;
        const active = this.tab === key;
        cls(btn, "ysg-tab", { "ysg-active": active });
        attr(btn, "aria-selected", String(active));
        text(badge, String(store.unread));
        place(
          btn,
          [btn.firstChild, key === "replies" && store.unread > 0 && badge],
          false,
        );
        return btn;
      }),
      false,
    );
    attr(this.searchBtn, "disabled", this.loading);
    text(this.errorEl, this.error);
    cls(this.feed, "ysg-feed", { "ysg-loading": this.loading });
    attr(this.feed, "aria-busy", String(this.loading));
    text(this.empty, t.empty[this.tab]);
    const rows = keyed(this.parts, this.items, () => new FeedItem(this));
    place(this.feed, rows.length ? rows : [!this.loading && this.empty], false);
    attr(this.more, "disabled", this.loading);

    const admin = store.admin;
    const showFoot =
      !!store.config?.admin_enabled && (!!admin || store.adminHint);
    if (admin) text(this.loginAs, t.loginAs(admin.name));
    text(this.loginBtn, t.loginWith(store.config?.oidc_label ?? ""));
    attr(this.loginBtn, "disabled", this.oidcBusy);
    text(this.loginErrorEl, this.loginError);
    place(this.login, [this.loginBtn, this.loginError && this.loginErrorEl]);
    place(this.foot, admin ? [this.loginAs, this.logoutBtn] : [this.login]);

    place(this.el, [
      this.tabsEl,
      this.tab === "search" && this.search,
      this.error && this.errorEl,
      this.feed,
      this.nextBefore !== null && this.more,
      showFoot && this.foot,
    ]);
  }

  destroy(): void {
    this.parts.clear();
  }

  // 切り替え中も前の一覧を残す。空にしてから取りに行くと高さが伸縮して
  // 下のコメント欄が跳ねる
  private async open(next: Tab, more = false): Promise<void> {
    const { store } = this;
    if (!more) {
      this.tab = next;
      this.nextBefore = null;
    }
    this.loading = true;
    this.error = "";
    store.changed();
    try {
      const r = await store.feed(
        next,
        more ? this.nextBefore : null,
        this.query.value.trim(),
      );
      // 待っている間に別のタブへ移っていたら捨てる
      if (this.tab !== next) return;
      this.items = more ? [...this.items, ...r.comments] : r.comments;
      this.nextBefore = r.comments.length === 20 ? r.next_before : null;
      if (next === "replies") store.markSeen();
    } catch (e) {
      if (this.tab === next) this.error = store.message(e);
    } finally {
      if (this.tab === next) this.loading = false;
      store.changed();
    }
  }

  jump(ev: MouseEvent, c: Comment): void {
    if (c.page.key !== this.store.page) return;
    const el = document.getElementById(`ysg-${c.id}`);
    if (!el) return;
    ev.preventDefault();
    el.scrollIntoView({ behavior: "smooth", block: "center" });
    el.classList.add("ysg-flash");
    setTimeout(() => el.classList.remove("ysg-flash"), 2000);
  }

  async approve(c: Comment): Promise<void> {
    try {
      const updated = await this.store.approve(c.id);
      this.items =
        this.tab === "pending"
          ? this.items.filter((x) => x.id !== c.id)
          : this.items.map((x) => (x.id === c.id ? updated : x));
    } catch (e) {
      this.error = this.store.message(e);
    }
    this.store.changed();
  }

  async del(c: Comment): Promise<void> {
    if (!confirm(this.store.t.confirmDelete)) return;
    try {
      await this.store.remove(c.id);
      this.items = this.items.filter((x) => x.id !== c.id);
    } catch (e) {
      this.error = this.store.message(e);
    }
    this.store.changed();
  }

  private async doLogin(): Promise<void> {
    this.loginError = "";
    this.oidcBusy = true;
    this.store.changed();
    try {
      await this.store.loginOidc();
    } catch (e) {
      this.loginError =
        e instanceof Error && e.message ? e.message : this.store.message(e);
    } finally {
      this.oidcBusy = false;
      this.store.changed();
    }
  }
}
