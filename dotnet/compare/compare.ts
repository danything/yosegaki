// 今のサーバ (A) と .NET 版 (B) に同じリクエストを投げ、応答を突き合わせる。
//
//   bun dotnet/compare/compare.ts <A の URL> <B の URL> [--shared]
//
// --shared: A と B が同じ DB (同じボリューム) を読む。書き込みは A にだけ投げ、読み出しを比べる
//           (.NET 版に書き込みがまだ無い間の形)。無ければ書き込みも両方に投げて比べる (DB は別々)。
// --wait: 始める前に両方の health が返るまで待つ。
// 両方とも ALLOWED_ORIGINS=https://blog.example・SECRET=$COMPARE_SECRET・MODERATION=links・
// MAX_LINKS=1・RATE_LIMIT_MAX=1000・ADMIN_NAME=kanri で起動しておく (run.sh がそうする)。
import { createHmac } from "node:crypto";

const [a, b] = process.argv.slice(2).filter((x) => !x.startsWith("--"));
const shared = process.argv.includes("--shared");
if (!a || !b) {
  console.error("usage: bun dotnet/compare/compare.ts <A> <B> [--shared]");
  process.exit(2);
}
const secret = process.env.COMPARE_SECRET ?? "compare-secret";

// 管理者トークン (src/lib/server/auth.ts の issueAdminToken と同じ形)
const exp = String(Date.now() + 86400_000);
const admin = `${exp}.${createHmac("sha256", secret).update(`admin:${exp}`).digest("base64url")}`;

const PAGE = "https://blog.example/posts/a";
const PAGE_B = "https://blog.example/posts/b";
const ORIGIN = "https://blog.example";
const enc = encodeURIComponent;

interface Req {
  name: string;
  method?: string;
  path: string;
  visitor?: string;
  admin?: boolean;
  headers?: Record<string, string>;
  body?: unknown;
  /** 生の本文 (JSON でないものを送るとき) */
  raw?: string;
  /** 書き込み。--shared では A にだけ投げる */
  write?: boolean;
}

function post(
  name: string,
  visitor: string,
  body: Record<string, unknown>,
  extra: Partial<Req> = {},
): Req {
  return {
    name,
    method: "POST",
    path: "/api/v1/comments",
    visitor,
    body,
    write: true,
    ...extra,
  };
}

const seed: Req[] = [
  post("投稿 1 (根)", "alice-visitor-01", {
    page: `${PAGE}?utm=1#x`,
    title: "記事 A",
    url: PAGE,
    name: "太郎",
    body: "こんにちは **太字** と <script>alert(1)</script> と https://example.com",
  }),
  post("投稿 2 (返信・メール・通知)", "bob-visitor-001", {
    page: PAGE,
    parent_id: 1,
    name: "bob",
    email: "Bob@Example.com",
    notify: true,
    body: "返信です\n- [x] done\n- [ ] todo",
  }),
  post("投稿 3 (あとで消す)", "carol-visitor-01", {
    page: PAGE,
    name: "carol",
    body: "消す予定",
  }),
  post("投稿 4 (3 への返信)", "alice-visitor-01", {
    page: PAGE,
    parent_id: 3,
    name: "太郎",
    body: "| a | b |\n|---|---|\n| 1 | 2 |\n\n```js\nconst x = 1;\n```",
  }),
  post("投稿 5 (別の記事・website)", "dave-visitor-01", {
    page: PAGE_B,
    title: "記事 B",
    url: PAGE_B,
    name: "dave",
    website: "https://dave.example",
    body: "別の記事",
  }),
  post("投稿 6 (リンク 2 つで承認待ち)", "eve-visitor-001", {
    page: PAGE,
    parent_id: 1,
    name: "eve",
    body: "https://a.example と https://b.example",
  }),
  post("投稿 7 (根)", "frank-visitor-1", {
    page: PAGE,
    name: "frank",
    body: "二つ目の根",
  }),
  post(
    "投稿 8 (管理者)",
    "admin-visitor-1",
    { page: PAGE, name: "kanri", body: "管理者の返事" },
    { admin: true },
  ),
  post("投稿 9 (検索用の 100%_ の名前)", "gina-visitor-01", {
    page: PAGE_B,
    name: "100%_gina",
    body: "検索 50% off_x",
  }),
  {
    name: "削除 3 (返信があるので墓標)",
    method: "DELETE",
    path: "/api/v1/comments/3",
    visitor: "carol-visitor-01",
    write: true,
  },
  {
    name: "いいね 1 (bob)",
    method: "PUT",
    path: "/api/v1/comments/1/like",
    visitor: "bob-visitor-001",
    body: { value: true },
    write: true,
  },
  {
    name: "いいね 1 (dave)",
    method: "PUT",
    path: "/api/v1/comments/1/like",
    visitor: "dave-visitor-01",
    body: {},
    write: true,
  },
  {
    name: "いいね 7 (alice)",
    method: "PUT",
    path: "/api/v1/comments/7/like",
    visitor: "alice-visitor-01",
    body: { value: true },
    write: true,
  },
];

const list = (q: string) => `/api/v1/comments?page=${enc(PAGE)}${q}`;
const reads: Req[] = [
  { name: "health", path: "/api/v1/health" },
  { name: "config", path: "/api/v1/config" },
  { name: "一覧", path: list("") },
  { name: "一覧 oldest", path: list("&sort=oldest") },
  { name: "一覧 popular limit=1", path: list("&sort=popular&limit=1") },
  { name: "一覧 offset=1", path: list("&offset=1&limit=1") },
  { name: "一覧 limit=0 (丸め)", path: list("&limit=0") },
  { name: "一覧 limit=1e1", path: list("&limit=1e1") },
  { name: "一覧 limit=abc", path: list("&limit=abc") },
  { name: "一覧 limit=1.5", path: list("&limit=1.5") },
  { name: "一覧 sort が不正", path: list("&sort=bad") },
  {
    name: "一覧 本人 (承認待ちが見える)",
    path: list("&sort=oldest"),
    visitor: "eve-visitor-001",
  },
  { name: "一覧 管理者", path: list("&sort=oldest"), admin: true },
  {
    name: "一覧 壊れた管理者トークン",
    path: list(""),
    headers: { authorization: `Bearer ${exp}.xxx` },
  },
  { name: "一覧 短すぎる X-Visitor", path: list(""), visitor: "short" },
  { name: "一覧 page 無し", path: "/api/v1/comments" },
  { name: "一覧 page が URL でない", path: "/api/v1/comments?page=abc" },
  {
    name: "一覧 page が javascript:",
    path: `/api/v1/comments?page=${enc("javascript:alert(1)")}`,
  },
  {
    name: "一覧 許可していないオリジン",
    path: `/api/v1/comments?page=${enc("https://evil.example/a")}`,
  },
  {
    name: "一覧 まだ無いページ",
    path: `/api/v1/comments?page=${enc("https://blog.example/none")}`,
  },
  {
    name: "一覧 日本語のパス",
    path: `/api/v1/comments?page=${enc("https://blog.example/記事/日本語?x=1")}`,
  },
  {
    name: "一覧 %7E と %e6",
    path: `/api/v1/comments?page=${enc("https://blog.example/%7Eu/%e6%97%a5")}`,
  },
  {
    name: "一覧 CORS 許可したオリジン",
    path: list(""),
    headers: { origin: ORIGIN },
  },
  {
    name: "一覧 CORS 許可していないオリジン",
    path: list(""),
    headers: { origin: "https://evil.example" },
  },
  { name: "1 件", path: "/api/v1/comments/1" },
  { name: "1 件 墓標", path: "/api/v1/comments/3" },
  { name: "1 件 承認待ち (他人)", path: "/api/v1/comments/6" },
  {
    name: "1 件 承認待ち (本人)",
    path: "/api/v1/comments/6",
    visitor: "eve-visitor-001",
  },
  { name: "1 件 承認待ち (管理者)", path: "/api/v1/comments/6", admin: true },
  { name: "1 件 無い", path: "/api/v1/comments/999" },
  { name: "1 件 0", path: "/api/v1/comments/0" },
  { name: "1 件 abc", path: "/api/v1/comments/abc" },
  { name: "1 件 0x1", path: "/api/v1/comments/0x1" },
  {
    name: "件数 page 2 つ",
    path: `/api/v1/count?page=${enc(PAGE)}&page=${enc(PAGE_B)}`,
  },
  {
    name: "件数 pages=",
    path: `/api/v1/count?pages=${enc(`${PAGE_B},${PAGE},${PAGE}?x=1`)}`,
  },
  {
    name: "件数 無いページ",
    path: `/api/v1/count?page=${enc("https://blog.example/none")}`,
  },
  { name: "件数 page 無し", path: "/api/v1/count" },
  {
    name: "件数 101 件",
    path: `/api/v1/count?pages=${Array.from({ length: 101 }, (_, i) => enc(`${ORIGIN}/${i}`)).join(",")}`,
  },
  {
    name: "件数 許可していないオリジン",
    path: `/api/v1/count?page=${enc("https://evil.example/")}`,
  },
  { name: "新着", path: "/api/v1/recent" },
  { name: "新着 limit=2", path: "/api/v1/recent?limit=2" },
  { name: "新着 before=5", path: "/api/v1/recent?before=5" },
  { name: "新着 before=abc", path: "/api/v1/recent?before=abc" },
  { name: "新着 before=0 (丸め)", path: "/api/v1/recent?before=0" },
  { name: "自分の投稿 (無し)", path: "/api/v1/me/comments" },
  {
    name: "自分の投稿 alice",
    path: "/api/v1/me/comments",
    visitor: "alice-visitor-01",
  },
  {
    name: "自分の投稿 eve (承認待ち)",
    path: "/api/v1/me/comments",
    visitor: "eve-visitor-001",
  },
  {
    name: "自分への返信 太郎",
    path: "/api/v1/me/replies",
    visitor: "alice-visitor-01",
  },
  {
    name: "自分への返信 carol (墓標の下)",
    path: "/api/v1/me/replies",
    visitor: "carol-visitor-01",
  },
  { name: "管理者 me (無し)", path: "/api/v1/admin/me" },
  { name: "管理者 me", path: "/api/v1/admin/me", admin: true },
  { name: "承認待ち (無し)", path: "/api/v1/admin/pending" },
  { name: "承認待ち", path: "/api/v1/admin/pending", admin: true },
  { name: "検索 (無し)", path: "/api/v1/admin/comments" },
  { name: "検索 全部", path: "/api/v1/admin/comments", admin: true },
  {
    name: "検索 q=太字",
    path: `/api/v1/admin/comments?q=${enc("  太字 ")}`,
    admin: true,
  },
  {
    name: "検索 q=%_",
    path: `/api/v1/admin/comments?q=${enc("%_")}`,
    admin: true,
  },
  {
    name: "検索 q=メール",
    path: "/api/v1/admin/comments?q=example.com",
    admin: true,
  },
  {
    name: "検索 status=pending",
    path: "/api/v1/admin/comments?status=pending",
    admin: true,
  },
  {
    name: "検索 status=deleted",
    path: "/api/v1/admin/comments?status=deleted",
    admin: true,
  },
  {
    name: "検索 status が不正",
    path: "/api/v1/admin/comments?status=x",
    admin: true,
  },
  {
    name: "プリフライト 許可",
    method: "OPTIONS",
    path: "/api/v1/comments",
    headers: { origin: ORIGIN, "access-control-request-method": "POST" },
  },
  {
    name: "プリフライト 拒否",
    method: "OPTIONS",
    path: "/api/v1/comments",
    headers: { origin: "https://evil.example" },
  },
  {
    name: "許可していないオリジンからの書き込み",
    method: "POST",
    path: "/api/v1/comments",
    headers: { origin: "https://evil.example", "content-type": "text/plain" },
    raw: "{}",
  },
  { name: "embed.js", path: "/embed.js" },
  {
    name: "embed.js br",
    path: "/embed.js",
    headers: { "accept-encoding": "br" },
  },
  {
    name: "embed.js gzip",
    path: "/embed.js",
    headers: { "accept-encoding": "gzip;q=1, br;q=0" },
  },
  {
    name: "embed/app.js",
    path: "/embed/app.js",
    headers: { "accept-encoding": "gzip, br" },
  },
  { name: "embed/ 無いファイル", path: "/embed/none.js" },
  { name: "widget.css", path: "/widget.css" },
  { name: "HEAD embed.js", method: "HEAD", path: "/embed.js" },
  { name: "HEAD health", method: "HEAD", path: "/api/v1/health" },
  { name: "405 DELETE health", method: "DELETE", path: "/api/v1/health" },
  {
    name: "405 POST recent",
    method: "POST",
    path: "/api/v1/recent",
    raw: "{}",
  },
  { name: "405 OPTIONS embed.js", method: "OPTIONS", path: "/embed.js" },
  { name: "末尾の / health", path: "/api/v1/health/" },
  { name: "末尾の / embed.js?x=1", path: "/embed.js/?x=1" },
];

// 時刻と版はサーバごとに違うので伏せる
const MASK = new Set(["created_at", "updated_at", "version", "expires_at"]);
function mask(v: unknown): unknown {
  if (Array.isArray(v)) return v.map(mask);
  if (v && typeof v === "object")
    return Object.fromEntries(
      Object.entries(v).map(([k, x]) => [k, MASK.has(k) ? "*" : mask(x)]),
    );
  return v;
}

const HEADERS = [
  "content-type",
  "cache-control",
  "etag",
  "content-encoding",
  "vary",
  "allow",
  "location",
  "access-control-allow-origin",
  "access-control-allow-methods",
  "access-control-allow-headers",
  "access-control-max-age",
];

async function send(base: string, r: Req) {
  const headers: Record<string, string> = { ...r.headers };
  if (r.visitor) headers["x-visitor"] = r.visitor;
  if (r.admin) headers.authorization = `Bearer ${admin}`;
  let body: string | undefined = r.raw;
  if (r.body !== undefined) {
    body = JSON.stringify(r.body);
    headers["content-type"] ??= "application/json";
  }
  const res = await fetch(base + r.path, {
    method: r.method ?? "GET",
    headers,
    body,
    decompress: false,
    redirect: "manual",
  } as RequestInit);
  const bytes = new Uint8Array(await res.arrayBuffer());
  const h: Record<string, string> = {};
  for (const name of HEADERS) {
    let v = res.headers.get(name);
    if (v === null) continue;
    if (name === "content-type") v = v.replace(/\s+/g, "").toLowerCase();
    if (name === "vary")
      v = [...new Set(v.split(",").map((s) => s.trim().toLowerCase()))]
        .sort()
        .join(", ");
    h[name] = v;
  }
  let text: string;
  if (
    (h["content-type"] ?? "").startsWith("application/json") &&
    !h["content-encoding"]
  ) {
    try {
      text = JSON.stringify(
        mask(JSON.parse(new TextDecoder().decode(bytes))),
        null,
        1,
      );
    } catch {
      text = new TextDecoder().decode(bytes);
    }
  } else if (h["content-encoding"]) {
    text = `<${h["content-encoding"]} ${bytes.length} bytes ${new Bun.CryptoHasher("sha1").update(bytes).digest("hex")}>`;
  } else {
    text = new TextDecoder().decode(bytes);
  }
  return { status: res.status, headers: h, text };
}

let diffs = 0;
async function compare(r: Req) {
  const [x, y] = [await send(a, r), await send(b, r)];
  const sx = JSON.stringify({ status: x.status, headers: x.headers });
  const sy = JSON.stringify({ status: y.status, headers: y.headers });
  if (sx === sy && x.text === y.text) {
    console.log(`  同じ  ${r.name} (${x.status})`);
    return;
  }
  diffs++;
  console.log(`✗ 違う  ${r.name}`);
  if (sx !== sy) console.log(`    A: ${sx}\n    B: ${sy}`);
  if (x.text !== y.text)
    console.log(
      `    A: ${x.text.slice(0, 600)}\n    B: ${y.text.slice(0, 600)}`,
    );
}

// --wait: 両方の health が返るまで 60 秒待つ
if (process.argv.includes("--wait")) {
  for (const base of [a, b]) {
    for (let i = 0; ; i++) {
      const ok = await fetch(`${base}/api/v1/health`).then(
        (r) => r.ok,
        () => false,
      );
      if (ok) break;
      if (i > 60) {
        console.error(`起動しない: ${base}`);
        process.exit(1);
      }
      await Bun.sleep(1000);
    }
  }
}

console.log(shared ? "書き込み (A だけ):" : "書き込み (両方):");
for (const r of seed) {
  if (shared) {
    const res = await send(a, r);
    console.log(`  ${res.status} ${r.name}`);
    if (res.status >= 400) {
      console.error(res.text);
      process.exit(1);
    }
  } else {
    await compare(r);
  }
}
console.log("読み出し:");
for (const r of reads) await compare(r);
console.log(diffs === 0 ? "全部同じ" : `${diffs} 件違う`);
process.exit(diffs === 0 ? 0 : 1);
