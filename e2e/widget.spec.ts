// 埋め込み (embed.js) を、別オリジンのページ (http://blog.test、route で作る) に貼って動かす。
// サーバは e2e/run.sh が立てる。SNAP=1 なら要所の DOM と画面を widget.spec.ts-snapshots/ と突き合わせる
// (run.sh が A の版で撮っておく)。
import { createHmac } from "node:crypto";

import { type Page, expect, test } from "@playwright/test";

const BASE = process.env.BASE ?? "http://localhost:3000";
const TS_BASE = process.env.TS_BASE ?? "";
const SECRET = process.env.SECRET ?? "e2e-secret";
const SNAP = !!process.env.SNAP;
const HOST = "http://blog.test";

test.use({
  viewport: { width: 800, height: 900 },
  locale: "ja-JP",
  timezoneId: "Asia/Tokyo",
  // blog.test (route で作る、外のアドレス扱い) からコンテナの網のサーバを読むので、Private Network Access を切る
  launchOptions: {
    args: [
      "--disable-features=BlockInsecurePrivateNetworkRequests,PrivateNetworkAccessSendPreflights,LocalNetworkAccessChecks",
    ],
  },
});

// 1x1 の灰色の PNG (Gravatar の代わり)
const PNG = Buffer.from(
  "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAAAAAA6fptVAAAACklEQVR4nGNoaAAAAYIBAPSA1wQAAAAASUVORK5CYII=",
  "base64",
);

function adminToken(): string {
  const exp = String(Date.now() + 86400_000);
  return `${exp}.${createHmac("sha256", SECRET).update(`admin:${exp}`).digest("base64url")}`;
}

interface Open {
  attrs?: Record<string, string>;
  /** 描画先の上に置く余白 (遅延読み込みを見るとき) */
  spacer?: number;
  lang?: string;
  hash?: string;
  server?: string;
}

/** blog.test/<path> に embed.js を貼ったページを開く */
async function open(page: Page, path: string, o: Open = {}) {
  const server = o.server ?? BASE;
  const attrs = {
    page: `${HOST}/${path}`,
    title: `記事 ${path}`,
    lazy: "false",
    ...o.attrs,
  };
  const data = Object.entries(attrs)
    .map(([k, v]) => ` data-${k}="${v}"`)
    .join("");
  const html = `<!doctype html><html lang="${o.lang ?? "ja"}"><head><meta charset="utf-8"><title>${path}</title></head>
<body style="margin:0;font-family:sans-serif"><main style="max-width:44rem;margin:0 auto;padding:1rem">
<h1>${path}</h1>${o.spacer ? `<div style="height:${o.spacer}px"></div>` : ""}<div id="yosegaki"></div></main>
<script src="${server}/embed.js"${data}></script></body></html>`;
  await page.route(`${HOST}/**`, (r) =>
    r.fulfill({ contentType: "text/html; charset=utf-8", body: html }),
  );
  await page.route("https://www.gravatar.com/**", (r) =>
    r.fulfill({ contentType: "image/png", body: PNG }),
  );
  await page.goto(`${HOST}/${path}${o.hash ?? ""}`);
}

// 落ちたときに分かるよう、ページのエラーと失敗したリクエストを出す
test.beforeEach(({ page }) => {
  page.on("pageerror", (e) => console.log("[pageerror]", e.message));
  page.on("requestfailed", (r) =>
    console.log("[requestfailed]", r.url(), r.failure()?.errorText),
  );
});

/** 属性を並べ直し、時刻を伏せた DOM。入力欄の値も載せる */
async function dom(page: Page): Promise<string> {
  return page.locator("#yosegaki").evaluate((root) => {
    const out: string[] = [];
    const walk = (n: Node, depth: number) => {
      const pad = "  ".repeat(depth);
      if (n.nodeType === Node.TEXT_NODE) {
        if (n.textContent?.trim())
          out.push(`${pad}${JSON.stringify(n.textContent)}`);
        return;
      }
      if (n.nodeType !== Node.ELEMENT_NODE) return;
      const el = n as HTMLElement;
      const time = el.tagName === "TIME";
      const attrs = Array.from(el.attributes)
        // 時刻・空の style は比べない。class は並びを問わない (付け外しの順で変わる)
        .filter(
          (a) =>
            !(time && (a.name === "datetime" || a.name === "title")) &&
            !(a.name === "style" && !a.value),
        )
        .map(
          (a) =>
            `${a.name}=${JSON.stringify(a.name === "class" ? a.value.split(" ").sort().join(" ") : a.value)}`,
        )
        .sort();
      if (
        el instanceof HTMLInputElement ||
        el instanceof HTMLTextAreaElement ||
        el instanceof HTMLSelectElement
      )
        attrs.push(`.value=${JSON.stringify(el.value)}`);
      if (el instanceof HTMLInputElement && el.type === "checkbox")
        attrs.push(`.checked=${el.checked}`);
      if (el === document.activeElement) attrs.push(".focused");
      out.push(`${pad}<${el.tagName.toLowerCase()} ${attrs.join(" ")}>`);
      if (time) out.push(`${pad}  "T"`);
      else {
        // 隣り合うテキストはまとめて比べる (分け方は描き方の都合)
        let text = "";
        const flush = () => {
          // 要素の間の空白だけのテキストは見た目に効かないので比べない
          if (text.trim()) out.push(`${pad}  ${JSON.stringify(text)}`);
          text = "";
        };
        for (const k of Array.from(el.childNodes)) {
          if (k.nodeType === Node.TEXT_NODE) text += k.textContent;
          else if (k.nodeType === Node.ELEMENT_NODE) {
            flush();
            walk(k, depth + 1);
          }
        }
        flush();
      }
    };
    for (const k of Array.from(root.childNodes)) walk(k, 0);
    return out.join("\n");
  });
}

/** 要所の DOM と見た目を A の版と比べる (SNAP が無ければ何もしない) */
async function snap(page: Page, name: string) {
  if (!SNAP) return;
  // 描き直しと画像の読み込みが落ち着くのを待つ
  await page.waitForLoadState("networkidle");
  expect(await dom(page)).toMatchSnapshot(`${name}.txt`);
  // 経った時間で幅が変わるので、時刻は同じ文字にしてから撮る
  await page
    .locator(".ysg-time")
    .evaluateAll((els) => els.forEach((e) => (e.textContent = "T")));
  await expect(page.locator("#yosegaki")).toHaveScreenshot(`${name}.png`, {
    animations: "disabled",
    caret: "hide",
  });
}

// サーバが起きるのを待つ
test.beforeAll(async () => {
  for (const base of [BASE, TS_BASE].filter(Boolean)) {
    await expect
      .poll(
        () =>
          fetch(`${base}/api/v1/health`).then(
            (r) => r.status,
            () => 0,
          ),
        { timeout: 30_000 },
      )
      .toBe(200);
  }
});

const w = (page: Page) => page.locator("#yosegaki .ysg");
const editor = (page: Page) => w(page).locator(":scope > form.ysg-editor");

async function post(page: Page, body: string, name = "たろう") {
  const f = editor(page);
  await f.getByPlaceholder("名前").fill(name);
  await f.locator("textarea").fill(body);
  await f.getByRole("button", { name: "送信" }).click();
}

test("空のスレッドと投稿・プレビュー・並び替え", async ({ page }) => {
  await open(page, "posts/a");
  await expect(w(page).locator(".ysg-count")).toHaveText("コメント");
  await expect(w(page).locator(".ysg-empty")).toHaveText(
    "まだコメントはありません",
  );
  await expect(page.locator("#yosegaki-style")).toHaveCount(1);
  await snap(page, "empty");

  const f = editor(page);
  await expect(f.getByRole("button", { name: "送信" })).toBeDisabled();
  await f.getByPlaceholder("名前").fill("たろう");
  await f.getByPlaceholder("メール (任意・非公開)").fill("taro@example.com");
  await f.getByPlaceholder("サイト (任意)").fill("https://taro.example");
  // メールを入れると返信の知らせのチェックが出る
  await expect(f.locator(".ysg-check")).toHaveText("返信をメールで受け取る");
  await f.locator(".ysg-check input").check();
  await f.locator("textarea").fill("**こんにちは** 世界");
  await f.getByRole("button", { name: "プレビュー" }).click();
  await expect(f.locator(".ysg-preview strong")).toHaveText("こんにちは");
  await snap(page, "preview");
  await f.getByRole("button", { name: "書く" }).click();
  await expect(f.locator("textarea")).toHaveValue("**こんにちは** 世界");
  await f.getByRole("button", { name: "送信" }).click();

  const first = w(page).locator(".ysg-list > li").first();
  await expect(first.locator(".ysg-body strong")).toHaveText("こんにちは");
  await expect(first.locator("a.ysg-name")).toHaveAttribute(
    "href",
    "https://taro.example",
  );
  await expect(first).toHaveClass("ysg-comment ysg-root ysg-mine");
  await expect(w(page).locator(".ysg-count")).toHaveText("1 件のコメント");
  await expect(f.locator("textarea")).toHaveValue("");
  await expect(w(page).locator(".ysg-select")).toHaveCount(0);

  // Ctrl+Enter でも送れる
  await f.locator("textarea").fill("ふたつめ");
  await f.locator("textarea").press("Control+Enter");
  await expect(w(page).locator(".ysg-list > li")).toHaveCount(2);
  await expect(
    w(page).locator(".ysg-list > li").first().locator(".ysg-body"),
  ).toHaveText("ふたつめ");
  await expect(w(page).locator(".ysg-count")).toHaveText("2 件のコメント");
  await snap(page, "two");

  await w(page).locator(".ysg-select").selectOption("oldest");
  await expect(
    w(page).locator(".ysg-list > li").first().locator(".ysg-body"),
  ).toContainText("こんにちは");

  // 名前などは覚えている
  await page.reload();
  await expect(editor(page).getByPlaceholder("名前")).toHaveValue("たろう");
  await expect(editor(page).locator(".ysg-check input")).toBeChecked();
});

test("返信・いいね・編集・削除", async ({ page }) => {
  page.on("dialog", (d) => d.accept());
  await open(page, "posts/b");
  await post(page, "根のコメント");
  const root = w(page).locator(".ysg-list > li").first();
  await expect(root.locator(".ysg-body")).toHaveText("根のコメント");

  // 返信の投稿欄はフォーカスを持って開き、キャンセルで閉じる
  await root.getByRole("button", { name: "返信" }).click();
  const reply = root.locator("form.ysg-editor-reply");
  await expect(reply.locator("textarea")).toBeFocused();
  await expect(reply.locator("textarea")).toHaveAttribute(
    "placeholder",
    "たろう さんへ返信",
  );
  await snap(page, "reply-open");
  await reply.getByRole("button", { name: "キャンセル" }).click();
  await expect(reply).toHaveCount(0);

  await root.getByRole("button", { name: "返信" }).click();
  await reply.locator("textarea").fill("返信です");
  await reply.getByRole("button", { name: "送信" }).click();
  await expect(reply).toHaveCount(0);
  const r1 = root.locator(".ysg-replies > li").first();
  await expect(r1.locator(".ysg-body")).toHaveText("返信です");
  await expect(r1.locator(".ysg-replyto")).toHaveCount(0);

  // 返信への返信は根の下に平らに並び、@宛先が付く
  await r1.getByRole("button", { name: "返信" }).click();
  await r1.locator("textarea").fill("返信の返信");
  await r1.locator("textarea").press("Control+Enter");
  const r2 = root.locator(".ysg-replies > li").nth(1);
  await expect(r2.locator(".ysg-replyto")).toHaveText("@たろう");
  await expect(w(page).locator(".ysg-count")).toHaveText("3 件のコメント");

  // いいね
  const like = root.locator(":scope > .ysg-row .ysg-like");
  await expect(like).toHaveText("♡ 0");
  await like.click();
  await expect(like).toHaveText("♥ 1");
  await expect(like).toHaveClass("ysg-act ysg-like ysg-liked");
  await snap(page, "thread");
  await like.click();
  await expect(like).toHaveText("♡ 0");

  // 編集
  await r1.getByRole("button", { name: "編集" }).click();
  const edit = r1.locator("form.ysg-editor-edit");
  await expect(edit.locator("textarea")).toBeFocused();
  await expect(edit.locator("textarea")).toHaveValue("返信です");
  await expect(edit.locator(".ysg-fields")).toHaveCount(0);
  await snap(page, "edit-open");
  await edit.locator("textarea").fill("直した返信");
  await edit.getByRole("button", { name: "保存" }).click();
  await expect(edit).toHaveCount(0);
  await expect(r1.locator(".ysg-body")).toHaveText("直した返信");
  await expect(r1.locator(".ysg-edited")).toHaveText("(編集済み)");

  // 返信のある根は墓標になり、返信の無いものは消える
  await root
    .locator(":scope > .ysg-row")
    .getByRole("button", { name: "削除" })
    .click();
  await expect(root).toHaveClass(/ysg-deleted/);
  await expect(root.locator(":scope > .ysg-row .ysg-name")).toHaveText(
    "削除されたコメント",
  );
  await expect(root.locator(":scope > .ysg-row .ysg-actions")).toHaveCount(0);
  await r2.getByRole("button", { name: "削除" }).click();
  await expect(root.locator(".ysg-replies > li")).toHaveCount(1);
  await snap(page, "tombstone");
});

test("承認待ち・サーバのエラー・もっと見る", async ({ page }) => {
  await open(page, "posts/c", { attrs: { limit: "2" } });
  // リンクがあると承認待ち (MODERATION=links、MAX_LINKS=0)
  await post(page, "[見て](https://example.com)");
  const f = editor(page);
  await expect(f.locator(".ysg-notice")).toHaveText(
    "管理者が承認すると表示されます",
  );
  const pending = w(page).locator(".ysg-list > li").first();
  await expect(pending).toHaveClass(/ysg-pending/);
  await expect(pending.locator(".ysg-tag-pending")).toHaveText("承認待ち");
  await expect(pending.locator(".ysg-like")).toBeDisabled();
  await expect(pending.getByRole("button", { name: "返信" })).toHaveCount(0);
  await expect(w(page).locator(".ysg-count")).toHaveText("コメント");

  // サーバに断られたらその言葉を出す (サイトの形はブラウザでは通るがサーバが断る)
  await f.getByPlaceholder("サイト (任意)").fill("ftp://example.com");
  await post(page, "断られる");
  await expect(f.locator(".ysg-error")).toHaveText("website は http(s) の URL");
  await f.getByPlaceholder("サイト (任意)").fill("");
  await snap(page, "server-error");

  for (const body of ["いち", "に", "さん"]) {
    await post(page, body);
    await expect(
      w(page).locator(".ysg-list .ysg-body", { hasText: body }),
    ).toHaveCount(1);
  }
  await page.reload();
  await expect(w(page).locator(".ysg-list > li")).toHaveCount(2);
  await snap(page, "more");
  await w(page).getByRole("button", { name: "もっと見る" }).click();
  await expect(w(page).locator(".ysg-list > li")).toHaveCount(4);
});

test("通知パネル・自分宛ての返信・#ysg- で飛ぶ", async ({ page, browser }) => {
  await open(page, "posts/d");
  await post(page, "返信を待つ");
  const id = (await w(page)
    .locator(".ysg-list > li")
    .first()
    .getAttribute("id"))!;

  // 別の人 (別の端末) が返信する
  const other = await browser.newPage();
  await open(other, "posts/d");
  const root = w(other).locator(`#${id}`);
  await root.getByRole("button", { name: "返信" }).click();
  await root.locator("textarea").fill("お返事");
  await root.getByPlaceholder("名前").fill("じろう");
  await root.getByRole("button", { name: "送信" }).click();
  await expect(root.locator(".ysg-replies > li")).toHaveCount(1);
  await other.close();

  await page.reload();
  const bell = w(page).locator(".ysg-bell");
  await expect(bell.locator(".ysg-badge")).toHaveText("1");
  await expect(bell).toHaveAttribute("aria-expanded", "false");
  await snap(page, "bell-unread");
  // キーボードで開く。未読があるので返信タブから
  await bell.focus();
  await page.keyboard.press("Enter");
  await expect(bell).toHaveAttribute("aria-expanded", "true");
  const center = w(page).locator(".ysg-center");
  await expect(center.getByRole("tab", { name: "返信" })).toHaveAttribute(
    "aria-selected",
    "true",
  );
  await expect(center.locator(".ysg-feed-item")).toHaveCount(1);
  await expect(center.locator(".ysg-feed-text")).toHaveText("お返事");
  await expect(bell.locator(".ysg-badge")).toHaveCount(0);
  await expect(center.getByRole("tab")).toHaveText(["最近", "返信", "自分"]);
  await snap(page, "center-replies");

  await center.getByRole("tab", { name: "自分" }).click();
  await expect(center.locator(".ysg-feed-item")).not.toHaveCount(0);
  await center.getByRole("tab", { name: "最近" }).click();
  await expect(
    center.locator(".ysg-feed-item").first().locator(".ysg-feed-text"),
  ).toHaveText("お返事");
  // 同じページのものは移動せずにそこへ飛ぶ
  await center.locator(".ysg-feed-page").first().click();
  await expect(page).toHaveURL(`${HOST}/posts/d`);
  await expect(w(page).locator(".ysg-flash")).toHaveCount(1);
  await expect(w(page).locator(".ysg-flash")).toHaveCount(0, { timeout: 4000 });

  await bell.click();
  await expect(center).toHaveCount(0);

  // #ysg-<id> で開くとそこへ飛んで光る (hash だけ変えると読み直さないので、一度よそへ行く)
  await page.goto("about:blank");
  await page.goto(`${HOST}/posts/d#${id}`);
  await expect(page.locator(`#${id}`)).toHaveClass(/ysg-flash/);
});

test("管理者: 承認・検索・ログアウト・ポップアップでログイン", async ({
  page,
  context,
}) => {
  page.on("dialog", (d) => d.accept());
  await open(page, "posts/e");
  await post(page, "承認して [x](https://example.com/x)");
  await expect(w(page).locator(".ysg-list > li").first()).toHaveClass(
    /ysg-pending/,
  );

  // #yosegaki-admin で来るとログインのある通知パネルが開く。OIDC の行き来はポップアップの中で済ませる
  const token = adminToken();
  await context.route(`${BASE}/admin/login**`, (r) =>
    r.fulfill({
      contentType: "text/html",
      body: `<script>opener.postMessage({type:"yosegaki:admin",token:${JSON.stringify(token)},name:"admin"},"*");close()</script>`,
    }),
  );
  await page.goto(`${HOST}/posts/e#yosegaki-admin`);
  const center = w(page).locator(".ysg-center");
  await expect(
    center.getByRole("button", { name: "SSO でログイン" }),
  ).toBeVisible();
  await snap(page, "admin-login");
  await center.getByRole("button", { name: "SSO でログイン" }).click();
  await expect(center.locator(".ysg-center-foot")).toContainText(
    "admin としてログイン中",
  );
  await expect(center.getByRole("tab")).toHaveText([
    "最近",
    "返信",
    "自分",
    "承認待ち",
    "検索",
  ]);

  // 一覧の承認ボタン
  const item = w(page).locator(".ysg-list > li").first();
  await expect(item.getByRole("button", { name: "承認" })).toBeVisible();
  await snap(page, "admin");

  // 通知パネルの承認待ちから承認する
  await center.getByRole("tab", { name: "承認待ち" }).click();
  const feedItem = center.locator(".ysg-feed-item", { hasText: "承認して" });
  await feedItem.getByRole("button", { name: "承認" }).click();
  await expect(feedItem).toHaveCount(0);
  await expect(item).not.toHaveClass(/ysg-pending/);
  await expect(w(page).locator(".ysg-count")).toHaveText("1 件のコメント");

  await center.getByRole("tab", { name: "検索" }).click();
  await center.locator(".ysg-search input").fill("承認して");
  await center
    .locator(".ysg-search")
    .getByRole("button", { name: "検索" })
    .click();
  await expect(center.locator(".ysg-feed-item")).toHaveCount(1);
  await snap(page, "admin-search");

  // 管理者のトークンは sessionStorage にあり、開き直しても残る
  await page.reload();
  await w(page).locator(".ysg-bell").click();
  await expect(w(page).locator(".ysg-center-foot")).toContainText(
    "admin としてログイン中",
  );
  await w(page)
    .locator(".ysg-center-foot")
    .getByRole("button", { name: "ログアウト" })
    .click();
  await expect(w(page).locator(".ysg-center").getByRole("tab")).toHaveText([
    "最近",
    "返信",
    "自分",
  ]);
  // hash がまだ #yosegaki-admin なのでログインボタンに戻る
  await expect(
    w(page).getByRole("button", { name: "SSO でログイン" }),
  ).toBeVisible();
});

test("英語・CSS なし・読めないサーバ", async ({ page }) => {
  await open(page, "posts/f", { lang: "en", attrs: { css: "false" } });
  await expect(w(page)).toHaveAttribute("lang", "en");
  await expect(w(page).locator(".ysg-count")).toHaveText("Comments");
  await expect(page.locator("#yosegaki-style")).toHaveCount(0);
  await editor(page).getByPlaceholder("Name").fill("Taro");
  await editor(page).locator("textarea").fill("hello");
  await editor(page).getByRole("button", { name: "Post" }).click();
  await expect(w(page).locator(".ysg-count")).toHaveText("1 comment");
  await expect(w(page).getByRole("button", { name: "Like" })).toHaveText("♡ 0");
  await snap(page, "english-nocss");
  await w(page).locator(".ysg-bell").click();
  await expect(w(page).getByRole("tab", { name: "Recent" })).toHaveAttribute(
    "aria-selected",
    "true",
  );
  await expect(w(page).locator(".ysg-feed-item")).not.toHaveCount(0);
  await snap(page, "english-nocss-center");

  await page.unrouteAll();
  await open(page, "posts/g", { attrs: { server: "http://127.0.0.1:9" } });
  await expect(w(page).locator(":scope > .ysg-error")).toBeVisible();
  await expect(w(page).locator(".ysg-empty")).toHaveCount(0);
  await snap(page, "load-error");
});

test("遅延読み込みと公開 API (init・counts・reload・destroy)", async ({
  page,
}) => {
  const app: string[] = [];
  page.on("request", (r) => {
    if (r.url().includes("/embed/")) app.push(r.url());
  });
  await open(page, "posts/a", { spacer: 4000, attrs: { lazy: "true" } });
  await page.waitForTimeout(500);
  expect(app).toEqual([]);
  await page.locator("#yosegaki").scrollIntoViewIfNeeded();
  await expect(w(page).locator(".ysg-count")).toHaveText("2 件のコメント");
  expect(app.length).toBeGreaterThan(0);

  await page.unrouteAll();
  await open(page, "posts/x", { attrs: { auto: "false" } });
  await expect(w(page)).toHaveCount(0);
  const r = await page.evaluate(
    async ([host, base]) => {
      const Y = (window as unknown as { Yosegaki: any }).Yosegaki; // oxlint-disable-line typescript/no-explicit-any
      const i = Y.init({ page: `${host}/posts/b`, lazy: false });
      await i.ready;
      await i.reload();
      const count = i.store.count as number;
      const counts = await Y.counts(
        [`${host}/posts/a?q=1#x`, `${host}/posts/b`, `${host}/none`],
        base,
      );
      const had = !!document.querySelector("#yosegaki .ysg");
      i.destroy();
      return {
        count,
        counts,
        had,
        after: document.querySelector("#yosegaki")!.innerHTML,
      };
    },
    [HOST, BASE],
  );
  expect(r.counts).toEqual({
    [`${HOST}/posts/a?q=1#x`]: 2,
    [`${HOST}/posts/b`]: r.count,
    [`${HOST}/none`]: 0,
  });
  expect(r.count).toBeGreaterThan(0);
  expect(r.had).toBe(true);
  expect(r.after).toBe("");
});

test("Turnstile (Cloudflare のテスト用の鍵)", async ({ page }) => {
  test.skip(!TS_BASE, "TS_BASE が無い");
  const loaded: string[] = [];
  page.on("request", (r) => {
    if (r.url().startsWith("https://challenges.cloudflare.com/"))
      loaded.push(r.url());
  });
  await open(page, "posts/t", { server: TS_BASE });
  await expect(w(page).locator(".ysg-count")).toHaveText("コメント");
  expect(loaded).toEqual([]);
  // 投稿欄に触れたら読み、送るときにトークンを取る
  await editor(page).getByPlaceholder("名前").fill("たろう");
  await expect.poll(() => loaded.length).toBeGreaterThan(0);
  await editor(page).locator("textarea").fill("人間です");
  await editor(page).getByRole("button", { name: "送信" }).click();
  await expect(w(page).locator(".ysg-list > li")).toHaveCount(1, {
    timeout: 30_000,
  });
});
