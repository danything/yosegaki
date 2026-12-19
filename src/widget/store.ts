import { Api, ApiError } from "./api";
import { type Dict, dict, type Lang } from "./i18n";
import type { Author, Comment, Config, Feed, Sort } from "./types";
import {
  clearToken,
  load,
  loadToken,
  remove,
  save,
  saveToken,
  visitorId,
} from "./util";

export interface StoreOptions {
  server: string;
  page: string;
  title: string;
  url: string;
  lang: Lang;
  sort?: Sort;
  limit?: number;
  /** この hash を付けて開いたときだけ管理者ログインを出す */
  adminHash?: string;
}

/** 書き換えると描き直しが走る値 */
interface State {
  config: Config | null;
  comments: Comment[];
  total: number;
  count: number;
  sort: Sort;
  loading: boolean;
  error: string;
  admin: { name: string } | null;
  author: Author;
  replies: Comment[];
  seen: string;
  centerOpen: boolean;
  /** URL の hash が adminHash と一致している (管理者ログインを出してよい) */
  adminHint: boolean;
  replyTo: number | null;
  editing: number | null;
}

// 設定は 1 ページに何度 init しても 1 回しか取りに行かない
const configCache = new Map<string, Promise<Config>>();

export class Store {
  // State の項目。下の defineProperty で、書くと changed() を呼ぶ accessor になる
  declare config: State["config"];
  declare comments: State["comments"];
  declare total: State["total"];
  declare count: State["count"];
  declare sort: State["sort"];
  declare loading: State["loading"];
  declare error: State["error"];
  declare admin: State["admin"];
  declare author: State["author"];
  declare replies: State["replies"];
  declare seen: State["seen"];
  declare centerOpen: State["centerOpen"];
  declare adminHint: State["adminHint"];
  declare replyTo: State["replyTo"];
  declare editing: State["editing"];

  readonly api: Api;
  readonly t: Dict;
  readonly lang: Lang;
  readonly page: string;
  readonly title: string;
  readonly url: string;
  readonly limit: number;
  readonly adminHash: string;

  private s: State;
  private listeners = new Set<() => void>();
  private queued = false;
  private loads = 0;

  constructor(opts: StoreOptions) {
    this.api = new Api(opts.server, visitorId());
    this.lang = opts.lang;
    this.t = dict(opts.lang);
    this.page = opts.page;
    this.title = opts.title;
    this.url = opts.url;
    this.limit = opts.limit ?? 50;
    this.adminHash = opts.adminHash ?? "#yosegaki-admin";
    this.s = {
      config: null,
      comments: [],
      total: 0,
      count: 0,
      sort: opts.sort ?? "newest",
      loading: false,
      error: "",
      admin: null,
      author: {
        name: "",
        email: "",
        website: "",
        notify: false,
        ...load<Partial<Author>>("author", {}),
      },
      replies: [],
      seen: load<string>("seen", ""),
      centerOpen: false,
      adminHint: location.hash === this.adminHash,
      replyTo: null,
      editing: null,
    };
    this.api.token = loadToken();
    // 以前の版が localStorage に置いた鍵。一度ログインし直してもらう
    remove("admin");
  }

  get roots(): Comment[] {
    return this.comments.filter((c) => c.root_id === null);
  }
  get hasMore(): boolean {
    return this.roots.length < this.total;
  }
  get unread(): number {
    return this.replies.filter((c) => c.created_at > this.seen).length;
  }

  /** 描き直しを頼む。同じタスクの中の変更はまとめて 1 回にする */
  changed(): void {
    if (this.queued) return;
    this.queued = true;
    queueMicrotask(() => this.flush());
  }

  /** 頼まれている描き直しを今すぐ済ませる */
  flush(): void {
    this.queued = false;
    for (const fn of this.listeners) fn();
  }

  /** 変化を受け取る。戻り値で解除 */
  subscribe(fn: () => void): () => void {
    this.listeners.add(fn);
    return () => this.listeners.delete(fn);
  }

  repliesOf(rootId: number): Comment[] {
    return this.comments.filter((c) => c.root_id === rootId);
  }

  async init(): Promise<void> {
    const server = this.api.server;
    let cached = configCache.get(server);
    if (!cached) {
      // 失敗したら覚えておかず、次の init で取り直す
      cached = this.api.get<Config>("/config").catch((e) => {
        configCache.delete(server);
        throw e;
      });
      configCache.set(server, cached);
    }
    const tasks: Promise<unknown>[] = [
      cached.then((c) => {
        this.config = c;
      }),
      this.load(true),
    ];
    if (this.api.token) {
      tasks.push(
        this.api
          .get<{ admin: boolean; name: string | null }>("/admin/me")
          .then((r) => {
            if (r.admin && r.name) this.admin = { name: r.name };
            else this.logout();
          }),
      );
    }
    // 一度も書いたことがなければ返信を確かめる意味がない
    if (load<boolean>("posted", false)) tasks.push(this.loadReplies());
    await Promise.allSettled(tasks);
  }

  async load(reset: boolean): Promise<void> {
    // 並び替えと「もっと見る」が重なったら、後から頼んだものだけ使う
    const n = ++this.loads;
    this.loading = true;
    this.error = "";
    try {
      const offset = reset ? 0 : this.roots.length;
      const q = new URLSearchParams({
        page: this.page,
        sort: this.sort,
        limit: String(this.limit),
        offset: String(offset),
      });
      const r = await this.api.get<{
        comments: Comment[];
        total: number;
        count: number;
      }>(`/comments?${q}`);
      if (n !== this.loads) return;
      this.comments = reset ? r.comments : [...this.comments, ...r.comments];
      this.total = r.total;
      this.count = r.count;
    } catch (e) {
      if (n === this.loads) this.error = this.message(e);
    } finally {
      if (n === this.loads) this.loading = false;
    }
  }

  async loadReplies(): Promise<void> {
    try {
      this.replies = (
        await this.api.get<Feed>("/me/replies?limit=50")
      ).comments;
    } catch {
      // 取れなければ前の一覧のまま
    }
  }

  feed(
    kind: "recent" | "replies" | "mine" | "pending" | "search",
    before: number | null,
    q = "",
  ): Promise<Feed> {
    const path = {
      recent: "/recent",
      replies: "/me/replies",
      mine: "/me/comments",
      pending: "/admin/pending",
      search: "/admin/comments",
    }[kind];
    const params = new URLSearchParams({ limit: "20" });
    if (before) params.set("before", String(before));
    if (kind === "search" && q) params.set("q", q);
    return this.api.get<Feed>(`${path}?${params}`);
  }

  /** hash の変化を追う。戻り値で解除 */
  watchHash(): () => void {
    const on = () => {
      this.adminHint = location.hash === this.adminHash;
      if (this.adminHint && !this.admin) this.centerOpen = true;
    };
    window.addEventListener("hashchange", on);
    return () => window.removeEventListener("hashchange", on);
  }

  toggleCenter(): void {
    this.centerOpen = !this.centerOpen;
  }

  markSeen(): void {
    const latest = this.replies[0]?.created_at;
    if (latest && latest > this.seen) {
      this.seen = latest;
      save("seen", latest);
    }
  }

  /** 名前などを書き換えて覚える (投稿欄どうしで同じものを見る) */
  setAuthor(patch: Partial<Author>): void {
    this.author = { ...this.author, ...patch };
  }

  saveAuthor(): void {
    save("author", this.author);
  }

  async post(
    body: string,
    parentId: number | null,
    turnstile?: string,
  ): Promise<Comment> {
    this.saveAuthor();
    const r = await this.api.post<{ comment: Comment }>("/comments", {
      page: this.page,
      title: this.title,
      url: this.url,
      parent_id: parentId,
      name: this.author.name,
      email: this.author.email,
      website: this.author.website,
      notify: this.author.notify,
      body,
      turnstile,
    });
    save("posted", true);
    const c = r.comment;
    if (c.root_id === null) {
      this.comments =
        this.sort === "oldest" ? [...this.comments, c] : [c, ...this.comments];
      this.total += 1;
    } else {
      this.comments = [...this.comments, c];
    }
    if (c.status === "approved") this.count += 1;
    this.replyTo = null;
    return c;
  }

  async preview(body: string): Promise<string> {
    return (await this.api.post<{ body_html: string }>("/preview", { body }))
      .body_html;
  }

  async edit(id: number, body: string): Promise<void> {
    const r = await this.api.patch<{ comment: Comment }>(`/comments/${id}`, {
      body,
    });
    this.replace(r.comment);
    this.editing = null;
  }

  async remove(id: number): Promise<void> {
    const r = await this.api.delete<{ id: number; tombstone: boolean }>(
      `/comments/${id}`,
    );
    if (r.tombstone) {
      const c = this.comments.find((x) => x.id === id);
      if (c) {
        this.replace({
          ...c,
          status: "deleted",
          name: "",
          body_html: "",
          body_md: "",
          avatar: null,
          can_edit: false,
        });
      }
    } else {
      this.dropLocal(id);
    }
    await this.load(true);
  }

  async like(c: Comment): Promise<void> {
    const r = await this.api.put<{ likes: number; liked: boolean }>(
      `/comments/${c.id}/like`,
      {
        value: !c.liked,
      },
    );
    this.replace({ ...c, ...r });
  }

  async approve(id: number): Promise<Comment> {
    const r = await this.api.post<{ comment: Comment }>(
      `/admin/comments/${id}/approve`,
      {},
    );
    if (this.comments.some((x) => x.id === id)) {
      this.replace(r.comment);
      this.count += 1;
    }
    return r.comment;
  }

  /** ポップアップで OIDC。戻ってきた callback ページが postMessage でトークンを寄越す */
  async loginOidc(): Promise<void> {
    const server = this.api.server;
    const url = `${server}/admin/login?origin=${encodeURIComponent(location.origin)}`;
    const popup = window.open(
      url,
      "yosegaki-login",
      "popup,width=520,height=680",
    );
    if (!popup) {
      // ブロックされたら同じタブで行く。戻り先は無いのでユーザーが戻る
      location.href = url;
      return;
    }
    const r = await new Promise<{ token: string; name: string }>(
      (resolve, reject) => {
        const onMessage = (ev: MessageEvent) => {
          if (ev.origin !== server || ev.data?.type !== "yosegaki:admin")
            return;
          cleanup();
          resolve(ev.data);
        };
        const timer = setInterval(() => {
          if (popup.closed) {
            cleanup();
            reject(new Error(this.t.loginClosed));
          }
        }, 500);
        const cleanup = () => {
          window.removeEventListener("message", onMessage);
          clearInterval(timer);
        };
        window.addEventListener("message", onMessage);
      },
    );
    this.api.token = r.token;
    saveToken(r.token);
    this.admin = { name: r.name };
    if (!this.author.name) this.setAuthor({ name: r.name });
    await this.load(true);
  }

  logout(): void {
    this.api.token = null;
    clearToken();
    this.admin = null;
  }

  message(e: unknown): string {
    if (e instanceof ApiError && e.message) return e.message;
    return this.t.failed;
  }

  private replace(c: Comment): void {
    this.comments = this.comments.map((x) => (x.id === c.id ? c : x));
  }

  private dropLocal(id: number): void {
    const target = this.comments.find((x) => x.id === id);
    this.comments = this.comments.filter((x) => x.id !== id);
    if (target?.root_id === null) this.total -= 1;
  }
}

const keys: (keyof State)[] = [
  "config",
  "comments",
  "total",
  "count",
  "sort",
  "loading",
  "error",
  "admin",
  "author",
  "replies",
  "seen",
  "centerOpen",
  "adminHint",
  "replyTo",
  "editing",
];
for (const k of keys) {
  Object.defineProperty(Store.prototype, k, {
    get(this: { s: State }) {
      return this.s[k];
    },
    set(this: { s: State; changed(): void }, v: never) {
      if (this.s[k] === v) return;
      this.s[k] = v;
      this.changed();
    },
  });
}
