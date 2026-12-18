import { error } from "@sveltejs/kit";

import { asset } from "#lib/server/asset.js";

import type { RequestHandler } from "./$types";

// embed.js が import() で読む本体とチャンク。ビルド時に全部抱え込む
// (イメージには build/ しか入らない)
const files = import.meta.glob<string>("../../../../widget-dist/embed/*.js", {
  query: "?raw",
  import: "default",
  eager: true,
});

const handlers = new Map(
  Object.entries(files).map(([path, js]) => {
    const name = path.slice(path.lastIndexOf("/") + 1);
    // embed/app.js だけはハッシュの無い別名 (古い embed.js の逃げ道)。
    // これが古いままだと逃げ道ごと消えたハッシュを指すので、毎回確かめさせる
    const policy = name === "app.js" ? "revalidate" : "immutable";
    return [name, asset(js, "text/javascript; charset=utf-8", policy)];
  }),
);

export const GET: RequestHandler = ({ params, request }) => {
  const serve = handlers.get(params.file);
  if (!serve) error(404, "not found");
  return serve(request);
};
