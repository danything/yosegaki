#!/bin/sh
# 埋め込みの e2e。サーバのイメージを立て、Playwright のコンテナで widget.spec.ts を回す。
#
#   B_IMAGE=yosegaki e2e/run.sh
#   A_IMAGE=<前の版> B_IMAGE=yosegaki e2e/run.sh   # A で要所の DOM と画面を撮り、B をそれと突き合わせる
#
# DOCKER で docker 互換の CLI を変えられる (手元は DOCKER=wslc)。E2E_DIR はこのディレクトリを
# コンテナに見せるときのパス (Windows の wslc では D:/... の形)。TURNSTILE=1 なら
# Cloudflare のテスト用の鍵を入れたサーバも立てる (外へ出られる網が要る)。
set -eu
D=${DOCKER:-docker}
: "${B_IMAGE:?B_IMAGE を指定する}"
dir=${E2E_DIR:-$(cd "$(dirname "$0")" && pwd)}
id=$$
net="yosegaki-e2e-$id"
names=""
cleanup() {
  for n in $names; do $D rm -f "$n" >/dev/null 2>&1 || true; done
  $D network rm "$net" >/dev/null 2>&1 || true
}
trap cleanup EXIT
$D network create --subnet 10.231.88.0/24 "$net" >/dev/null
envs="-e ALLOWED_ORIGINS=http://blog.test -e SECRET=e2e-secret -e MODERATION=links -e MAX_LINKS=0 -e RATE_LIMIT_MAX=1000 -e OIDC_ISSUER=http://oidc.invalid -e OIDC_CLIENT_ID=e2e -e OIDC_CLIENT_SECRET=e2e -e SMTP_HOST=smtp.invalid"

# run <a|b> <イメージ> [playwright の引数...]: 空の DB のサーバを立てて一通り回す
run() {
  label=$1 name="yosegaki-e2e-$1-$id" image=$2
  shift 2
  names="$names $name $name-ts"
  # shellcheck disable=SC2086
  $D run -d --name "$name" --network "$net" $envs "$image" >/dev/null
  ts=""
  if [ "${TURNSTILE:-}" = 1 ]; then
    # shellcheck disable=SC2086
    $D run -d --name "$name-ts" --network "$net" $envs -e TURNSTILE_SITE_KEY=1x00000000000000000000AA \
      -e TURNSTILE_SECRET=1x0000000000000000000000000000000AA "$image" >/dev/null
    ts="http://$name-ts:3000"
  fi
  # e2e/package.json の @playwright/test と同じ版
  $D run --rm --network "$net" -v "$dir:/e2e" -w /e2e -e "BASE=http://$name:3000" -e "TS_BASE=$ts" -e "SNAP=${A_IMAGE:-}" \
    mcr.microsoft.com/playwright:v1.66.1-noble sh -c 'npm ci --no-audit --no-fund --loglevel=error && npx playwright test "$@"' sh "$@" ||
    { echo "--- $label のサーバのログ" && $D logs "$name" 2>&1 | tail -20 && exit 1; }
}

[ -n "${A_IMAGE:-}" ] && run a "$A_IMAGE" --update-snapshots=all
run b "$B_IMAGE"
