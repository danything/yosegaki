// 埋め込みの本体。embed.js (main.ts) が init のときに import() で読む。
// 描画はここから先にだけあり、通知パネルと Turnstile はさらに使うときに読む。
import { detectLang, type Lang } from "./i18n";
import { Store } from "./store";
import type { Sort } from "./types";
import { mountWidget } from "./Widget";

/** build.ts が縮めた widget.css を入れる */
declare const __CSS__: string;

/** main.ts が解決し終えた設定。server は末尾の / を落としてある */
export interface MountOptions {
  server: string;
  page: string;
  title: string;
  url: string;
  lang?: Lang;
  sort?: Sort;
  limit?: number;
  css: boolean;
  adminHash?: string;
}

function injectCss(): void {
  if (document.getElementById("yosegaki-style")) return;
  const style = document.createElement("style");
  style.id = "yosegaki-style";
  style.textContent = __CSS__;
  document.head.appendChild(style);
}

export function start(
  target: Element,
  opts: MountOptions,
): { store: Store; destroy(): void } {
  if (opts.css) injectCss();
  target.innerHTML = "";
  const store = new Store({
    server: opts.server,
    page: opts.page,
    title: opts.title,
    url: opts.url,
    lang: detectLang(opts.lang),
    sort: opts.sort,
    limit: opts.limit,
    adminHash: opts.adminHash,
  });
  return { store, destroy: mountWidget(target, store) };
}
