import type { Center } from "./Center";
import { CommentItem } from "./CommentItem";
import { attr, cls, h, keyed, place, text } from "./dom";
import { Editor } from "./Editor";
import type { Store } from "./store";
import type { Sort } from "./types";

const sorts: Sort[] = ["newest", "oldest", "popular"];

// 通知パネルは開くまで要らないので別チャンク。ボタンに触れた時点で取りに行き始める。
// 失敗したら覚えておかず、開き直したときに取り直す。デプロイを挟んで古い本体が
// 使われているとチャンクがもう無いことがあるが、そのときは失敗を出すだけ (読み直せば直る)
let centerModule: Promise<typeof import("./Center")> | null = null;
function loadCenter() {
  centerModule ??= import("./Center").catch((e) => {
    centerModule = null;
    throw e;
  });
  return centerModule;
}
const prefetchCenter = () => loadCenter().catch(() => {});

/** コメント欄全体を target に描く。戻り値で片付ける */
export function mountWidget(target: Element, store: Store): () => void {
  const t = store.t;
  const count = h("span", { class: "ysg-count" });
  const select = h(
    "select",
    {
      class: "ysg-select",
      onchange: () => {
        store.sort = select.value as Sort;
        store.load(true);
      },
    },
    ...sorts.map((s) => h("option", { value: s }, t.sort[s])),
  );
  const badge = h("span", { class: "ysg-badge" });
  const bellText = document.createTextNode(`${t.notifications} `);
  const bell = h(
    "button",
    {
      type: "button",
      onpointerenter: prefetchCenter,
      onfocus: prefetchCenter,
      onclick: () => store.toggleCenter(),
    },
    bellText,
  );
  const tools = h("div", { class: "ysg-tools" });
  const head = h("div", { class: "ysg-head" }, count, " ", tools);
  const centerError = h("p", { class: "ysg-error" }, t.failed);
  const editor = new Editor(store);
  const error = h("p", { class: "ysg-error" });
  const list = h("ul", { class: "ysg-list" });
  const items = new Map<number, CommentItem>();
  const empty = h("p", { class: "ysg-empty" }, t.noComments);
  const more = h(
    "button",
    {
      type: "button",
      class: "ysg-btn ysg-more",
      onclick: () => store.load(false),
    },
    t.loadMore,
  );
  const root = h("div", { class: "ysg", lang: store.lang });

  // 開いている間の通知パネル。閉じたら捨て、開くたびに作り直す
  let center: Center | null = null;
  let centerState: "closed" | "loading" | "open" | "failed" = "closed";
  let opening = 0;

  function update() {
    text(count, t.count(store.count));
    if (select.value !== store.sort) select.value = store.sort;
    cls(bell, "ysg-btn ysg-bell", { "ysg-active": store.centerOpen });
    attr(bell, "aria-expanded", String(store.centerOpen));
    text(badge, String(store.unread));
    place(bell, [bellText, store.unread > 0 && badge], false);
    place(tools, [store.count > 1 && select, bell]);

    if (store.centerOpen && centerState === "closed") {
      centerState = "loading";
      const n = ++opening;
      loadCenter().then(
        (m) => {
          if (n !== opening) return;
          center = new m.Center(store);
          centerState = "open";
          store.changed();
        },
        () => {
          if (n !== opening) return;
          centerState = "failed";
          store.changed();
        },
      );
    } else if (!store.centerOpen && centerState !== "closed") {
      opening++;
      center?.destroy();
      center = null;
      centerState = "closed";
    }
    center?.update();
    editor.update();
    text(error, store.error);
    place(
      list,
      keyed(items, store.roots, () => new CommentItem(store, true)),
      false,
    );
    attr(more, "disabled", store.loading);
    place(root, [
      head,
      center?.el,
      centerState === "failed" && centerError,
      editor.el,
      !!store.error && error,
      list,
      store.comments.length === 0 && !store.loading && !store.error && empty,
      store.hasMore && more,
    ]);
  }

  target.append(root);
  const unsubscribe = store.subscribe(update);
  update();
  const unwatch = store.watchHash();
  store.init().then(() => {
    // 描き終えてから飛ぶ
    store.flush();
    // 管理者用のリンクで来たら、ログインボタンのある通知パネルを開いておく
    if (store.adminHint && !store.admin) store.centerOpen = true;
    // #ysg-<id> で来たらそこまで飛ぶ
    const m = location.hash.match(/^#ysg-(\d+)$/);
    if (!m) return;
    const el = document.getElementById(`ysg-${m[1]}`);
    if (!el) return;
    el.scrollIntoView({ block: "center" });
    el.classList.add("ysg-flash");
    setTimeout(() => el.classList.remove("ysg-flash"), 2000);
  });

  return () => {
    unsubscribe();
    unwatch();
    opening++;
    center?.destroy();
    editor.destroy();
    for (const p of items.values()) p.destroy();
    root.remove();
  };
}
