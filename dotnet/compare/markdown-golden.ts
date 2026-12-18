// SvelteKit 版の Markdown (marked + sanitize-html) で markdown-cases.json を描き、.NET 版のテストが読む正解を書き出す。
//
//   bun dotnet/compare/markdown-golden.ts > dotnet/tests/Yosegaki.Tests/markdown-golden.json
//
// ALLOW_IMAGES は env.ts が import の時点で読むので、画像あり/なしは子プロセスを分けて描く
import cases from "./markdown-cases.json";

if (process.env.GOLDEN_CHILD) {
  const { render, countLinks } = await import("../../src/lib/server/markdown");
  const out = (cases as string[]).map((md) => {
    const html = render(md);
    return { md, html, links: countLinks(html) };
  });
  process.stdout.write(JSON.stringify(out));
  process.exit(0);
}

async function run(allowImages: boolean) {
  const p = Bun.spawn([process.execPath, import.meta.path], {
    env: {
      ...process.env,
      GOLDEN_CHILD: "1",
      ALLOW_IMAGES: allowImages ? "true" : "",
    },
    stdout: "pipe",
  });
  const text = await new Response(p.stdout).text();
  if ((await p.exited) !== 0) throw new Error("描けなかった");
  return JSON.parse(text) as { md: string; html: string; links: number }[];
}

const [plain, images] = await Promise.all([run(false), run(true)]);
const out = plain.map((p, i) => ({
  md: p.md,
  html: p.html,
  links: p.links,
  html_images: images[i].html,
}));
process.stdout.write(`${JSON.stringify(out, null, 2)}\n`);
