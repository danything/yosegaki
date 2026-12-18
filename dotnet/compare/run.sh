#!/bin/sh
# Bun 版 (A) と .NET 版 (B) のイメージを並べて起動し、compare.ts で応答を突き合わせる。
# A は既定で Bun 版の最後のイメージ (#130、c25e222)。SvelteKit 版のソースはもう無い。
# 3 つとも専用の網 (10.231.77.0/24) に置き、compare.ts も Bun のコンテナで動かす (手元に Bun は要らない)。
#
#   B_IMAGE=yosegaki dotnet/compare/run.sh [--shared]
#
# DOCKER で docker 互換の CLI を変えられる (手元は DOCKER=wslc)。
# COMPARE_DIR はこのディレクトリをコンテナに見せるときのパス (Windows の wslc では D:/... の形)
set -eu
D=${DOCKER:-docker}
A_IMAGE=${A_IMAGE:-ghcr.io/danything/yosegaki:c25e2228a562aa951cc90ca11e332555a469efa3}
: "${B_IMAGE:?B_IMAGE を指定する}"
dir=${COMPARE_DIR:-$(cd "$(dirname "$0")" && pwd)}
id=$$
net="yosegaki-compare-$id"
va="yosegaki-compare-a-$id"
vb="yosegaki-compare-b-$id"
vc="yosegaki-compare-c-$id"
cleanup() {
  $D rm -f "$va" "$vb" "$vc" >/dev/null 2>&1 || true
  $D volume rm "$va" "$vb" >/dev/null 2>&1 || true
  $D network rm "$net" >/dev/null 2>&1 || true
}
trap cleanup EXIT

shared=""
[ "${1:-}" = "--shared" ] && shared="--shared"
$D network create --subnet 10.231.77.0/24 "$net" >/dev/null
$D volume create "$va" >/dev/null
$D volume create "$vb" >/dev/null
# --shared では同じボリュームを両方に付ける (A が書いた DB を B が読む)
vol_b="$vb"
[ -n "$shared" ] && vol_b="$va"
envs="-e ALLOWED_ORIGINS=https://blog.example -e SECRET=${COMPARE_SECRET:-compare-secret} -e MODERATION=links -e MAX_LINKS=1 -e RATE_LIMIT_MAX=1000 -e ADMIN_NAME=kanri -e BLOCK_WORDS=Casino,spam"
# 知らせ (webhook とメール) は compare.ts のコンテナ (sink.ts) が受ける
notify="-e WEBHOOK_URL=http://$vc:9000/"
mail="-e SMTP_HOST=$vc -e SMTP_FROM=yosegaki@blog.example -e ADMIN_EMAIL=admin@blog.example -e SMTP_PORT="
# shellcheck disable=SC2086
$D run -d --name "$va" --network "$net" -v "$va:/usr/src/app/data" $envs ${notify}a ${mail}2525 "$A_IMAGE" >/dev/null
# shellcheck disable=SC2086
$D run -d --name "$vb" --network "$net" -v "$vol_b:/usr/src/app/data" $envs ${notify}b ${mail}2526 "$B_IMAGE" >/dev/null

status=0
$D run --rm --name "$vc" --network "$net" -v "$dir:/compare:ro" -e "COMPARE_SECRET=${COMPARE_SECRET:-compare-secret}" \
  oven/bun:1.4.5-slim bun /compare/compare.ts "http://$va:3000" "http://$vb:3000" $shared --wait || status=$?
if [ "$status" -ne 0 ]; then
  echo "--- A のログ" && $D logs "$va" 2>&1 | tail -20
  echo "--- B のログ" && $D logs "$vb" 2>&1 | tail -20
fi
exit "$status"
