# syntax=docker/dockerfile:1
# .NET (Native AOT) 版のスパイク。今のサーバ (../Dockerfile) の置き換えではない。
# コンテキストはリポジトリの一番上 (ウィジェットのソースを読む)。
#
#   docker build -f dotnet/Dockerfile -t yosegaki-dotnet .
#   docker build -f dotnet/Dockerfile --target test .

ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:11.0.101-resolute-aot@sha256:dcff5b9a2df3503e29e1c906b9ae75644083efc2d4ee723070320a59c7d153f9
ARG RUNTIME_IMAGE=mcr.microsoft.com/dotnet/runtime-deps:11.0.1-resolute-chiseled@sha256:35afbb04b2c3bef1648e794eec329de7124c1bc492fcfd3e600dbd704e5e8f90

# ウィジェット (widget-dist/) だけを Bun で組む。サーバのビルド (vite build) はしない
FROM oven/bun:1.4.5-slim AS widget
WORKDIR /usr/src/app
ENV NODE_ENV=production
COPY package.json bun.lock ./
RUN bun i --frozen-lockfile
COPY . .
RUN bun run build:widget \
 && mkdir -p /out/widget && cp -r widget-dist/. /out/widget/ && cp src/widget/widget.css /out/widget/

FROM ${SDK_IMAGE} AS test
WORKDIR /src
COPY dotnet/ ./
RUN dotnet run --project tests/Yosegaki.Tests

# AOT は動かす CPU と同じ CPU で組む
FROM ${SDK_IMAGE} AS build
WORKDIR /src
COPY dotnet/global.json dotnet/Directory.Build.props ./
COPY dotnet/src/Yosegaki/Yosegaki.csproj src/Yosegaki/
ARG TARGETARCH
RUN case "$TARGETARCH" in \
      amd64|"") echo linux-x64 ;; \
      arm64) echo linux-arm64 ;; \
      *) echo "対応していない TARGETARCH: $TARGETARCH" >&2; exit 1 ;; \
    esac > /rid \
 && dotnet restore src/Yosegaki/Yosegaki.csproj -r "$(cat /rid)"
COPY dotnet/src/ src/
RUN dotnet publish src/Yosegaki/Yosegaki.csproj -c Release --no-restore -r "$(cat /rid)" -p:CopyOutputSymbolsToPublishDirectory=false -o /out/app
# 実行の段にはシェルが無いので、PVC を被せる data/ はここで作って持ち主ごと写す
RUN mkdir -p /out/data

# シェルもパッケージマネージャも無い chiseled。AOT の実行ファイルは .NET の実行環境が要らないので runtime-deps。
# uid は今のイメージと同じ 1000:1000 (今の PVC をそのまま書ける)
FROM ${RUNTIME_IMAGE}
WORKDIR /usr/src/app
EXPOSE 3000
# 元のイメージの ASPNETCORE_HTTP_PORTS は使わない (PORT で決める。残すと起動のたびに警告が出る)
ENV ASPNETCORE_HTTP_PORTS=
ARG APP_VERSION
ENV APP_VERSION=$APP_VERSION
COPY --from=build --chown=1000:1000 /out/data ./data
COPY --from=build /out/app ./
COPY --from=widget /out/widget ./widget
COPY static/favicon.svg ./static/
USER 1000:1000
ENTRYPOINT ["./Yosegaki"]
