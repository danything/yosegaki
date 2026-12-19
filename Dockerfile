# syntax=docker/dockerfile:1
# サーバは .NET (Native AOT、dotnet/)、埋め込み (src/widget/) は Bun で組む。
#
#   docker build -t yosegaki .
#   docker build --target test .   # .NET の単体テストだけ

ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:11.0.101-resolute-aot@sha256:dcff5b9a2df3503e29e1c906b9ae75644083efc2d4ee723070320a59c7d153f9
ARG RUNTIME_IMAGE=mcr.microsoft.com/dotnet/runtime-deps:11.0.1-resolute-chiseled@sha256:35afbb04b2c3bef1648e794eec329de7124c1bc492fcfd3e600dbd704e5e8f90

# 埋め込み (widget-dist/) と、その中に入る npm のパッケージのライセンス
FROM oven/bun:1.5.0-slim AS widget
WORKDIR /usr/src/app
ENV NODE_ENV=production
COPY package.json bun.lock ./
RUN bun i --frozen-lockfile
COPY . .
RUN bun run build:widget \
 && mkdir -p /out/widget && cp -r widget-dist/. /out/widget/ && cp src/widget/widget.css /out/widget/ \
 && for p in svelte clsx esm-env; do \
      mkdir -p "/out/licenses/npm/$p" && cp node_modules/$p/package.json "/out/licenses/npm/$p/" \
      && find "node_modules/$p" -maxdepth 1 -type f -iname 'license*' -exec cp -t "/out/licenses/npm/$p/" {} + || exit 1; \
    done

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
# 実行ファイルに入る .NET の実行環境と NuGet のパッケージのライセンス (licenses/dotnet/<パッケージ>/)。
# nuspec と同梱のライセンスを写し、文を同梱しないものは上流から文を取る (Microsoft のものは .NET の LICENSE と同じ MIT)
RUN mkdir -p /out/licenses/dotnet/runtime && cp /usr/share/dotnet/LICENSE.txt /usr/share/dotnet/ThirdPartyNotices.txt /out/licenses/dotnet/runtime/ \
 && cd /root/.nuget/packages && for d in */*/; do \
      p="/out/licenses/dotnet/${d%%/*}" && mkdir -p "$p" && cp "$d"*.nuspec "$p/" \
      && find "$d" -maxdepth 1 -type f \( -iname 'license*' -o -iname '*notice*' \) -exec cp -t "$p/" {} + || exit 1; \
    done
ADD --chmod=644 --checksum=sha256:7423242b4ae72bccdf19a06cd3c20790df8519a164a08f37b31cb4a40034d827 https://raw.githubusercontent.com/xoofx/markdig/8b4ffd59be3c5d7e80b5c097ec384e7c583ceb0f/license.txt /out/licenses/dotnet/markdig/
ADD --chmod=644 --checksum=sha256:35b9fc9bfb7a201a6e0b9e3ce71b639a830a2347d4aea55a2b1affbc487a1fb3 https://raw.githubusercontent.com/jstedfast/MailKit/5.1.1/LICENSE /out/licenses/dotnet/mailkit/
ADD --chmod=644 --checksum=sha256:c613af70a219d1cafd732f2cefd4fca9f1462ac5696f8461108a7d643513f3bf https://raw.githubusercontent.com/jstedfast/MimeKit/5.1.1/LICENSE /out/licenses/dotnet/mimekit.core/
ADD --chmod=644 --checksum=sha256:cfc7749b96f63bd31c3c42b5c471bf756814053e847c10f3eb003417bc523d30 https://raw.githubusercontent.com/ericsink/SQLitePCL.raw/v3.0.5/LICENSE.TXT /out/licenses/dotnet/sqlitepclraw/
ADD --chmod=644 --checksum=sha256:5a1ab2f670f86dd2f8d42e40a8459cc278ca6d5225a7e2a5fa3ea0184396a6d9 https://raw.githubusercontent.com/ericsink/SQLitePCL.raw/v3.0.5/NOTICE.TXT /out/licenses/dotnet/sqlitepclraw/

# シェルもパッケージマネージャも無い chiseled。AOT の実行ファイルは .NET の実行環境が要らないので runtime-deps。
# uid は Bun 版のイメージと同じ 1000:1000 (今の PVC をそのまま書ける)
FROM ${RUNTIME_IMAGE}
WORKDIR /usr/src/app
EXPOSE 3000
# 元のイメージの ASPNETCORE_HTTP_PORTS は使わない (PORT で決める。残すと起動のたびに警告が出る)
ENV ASPNETCORE_HTTP_PORTS=
ARG APP_VERSION
ENV APP_VERSION=$APP_VERSION
COPY --from=build --chown=1000:1000 /out/data ./data
COPY --from=build /out/app ./
COPY --from=build /out/licenses ./licenses
COPY --from=widget /out/widget ./widget
COPY --from=widget /out/licenses ./licenses
COPY static/favicon.svg ./static/
COPY LICENSE ./licenses/yosegaki/
USER 1000:1000
ENTRYPOINT ["./Yosegaki"]
