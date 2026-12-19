// 埋め込みを widget-dist/ に組む (bun run build:widget)。サーバ (dotnet/src/Yosegaki/Asset.cs) が起動時に読んで配る。
//
// - embed/*.js: 本体 (app.ts) と、通知パネルなどの後から読むチャンク。ファイル名にハッシュが入るので immutable で配れる
// - embed/app.js: 古い embed.js がキャッシュに残ったまま本体だけ入れ替わったときの逃げ道 (今の本体を再輸出する)
// - embed.js: <script> で貼る入口 (main.ts)。currentScript と data-* を読むためにクラシックスクリプト (IIFE) で、
//   本体とその依存のファイル名を埋め込む
import { rm } from "node:fs/promises";
import { basename } from "node:path";

import pkg from "../../package.json";

const out = "widget-dist";
// 前のビルドのハッシュ付きチャンクを残すと、サーバがそれも抱え込んでしまう
await rm(out, { recursive: true, force: true });

async function build(config: Bun.BuildConfig) {
  const r = await Bun.build({ minify: true, metafile: true, ...config });
  if (!r.success) throw new AggregateError(r.logs, "build failed");
  return r;
}

// CSS は縮めて本体に文字列で抱え込み、実行時に <style> として差す
const css = (await build({ entrypoints: ["src/widget/widget.css"] }))
  .outputs[0]!;
const define = {
  __VERSION__: JSON.stringify(pkg.version),
  __CSS__: JSON.stringify(await css.text()),
};

const app = await build({
  entrypoints: ["src/widget/app.ts"],
  outdir: `${out}/embed`,
  format: "esm",
  splitting: true,
  naming: "[name]-[hash].[ext]",
  define,
});
const file = basename(app.outputs.find((o) => o.kind === "entry-point")!.path);
await Bun.write(`${out}/embed/app.js`, `export*from"./${file}";\n`);
// 本体が静的に import するチャンク (通知パネルと共有する部品)。本体を読んでから見つけると
// 1 往復遅れるので、入口から同時に取りに行かせる
const deps = app
  .metafile!.outputs[`./${file}`]!.imports.filter(
    (i) => i.kind === "import-statement",
  )
  .map((i) => `embed/${basename(i.path)}`);
// 通知パネルと部品を共有しているので必ずある。無ければ metafile の形が変わった
if (!deps.length) throw new Error("本体が import するチャンクが見つからない");

await build({
  entrypoints: ["src/widget/main.ts"],
  outdir: out,
  format: "iife",
  naming: "embed.js",
  define: {
    ...define,
    __APP__: JSON.stringify(`embed/${file}`),
    __APP_DEPS__: JSON.stringify(deps),
  },
});
