# syntax=docker/dockerfile:1.7

# Default image for this fork: ArchiSteamFarm with its configuration stored in an S3 (or S3-compatible)
# bucket and everything driven by environment variables - fully stateless, no persistent disk required.
#
# Dockerfiles in this repository:
#   Dockerfile           this file - the stateless S3 variant, used by default (PaaS auto-detection picks it up)
#   Dockerfile.s3        byte-identical alias, kept because .github/workflows/docker-publish-s3.yml builds it explicitly
#   Dockerfile.upstream  upstream-style image (configuration in a local volume, no S3 support)
#
# The ASF-ui submodule may be missing from the build context (plain "git clone" without --recurse-submodules);
# in that case the build clones ASF-ui from GitHub, so .git/modules is never required.
#
# Build:
#   docker build -t asf-s3 .

ARG IMAGESUFFIX=

FROM --platform=$BUILDPLATFORM node:22-bookworm${IMAGESUFFIX} AS build-ui

ARG ASF_UI_REF=main
ARG ASF_UI_REPOSITORY=https://github.com/JustArchiNET/ASF-ui.git

WORKDIR /app

# The build context ships ASF-ui as a git submodule, which may be empty (or even absent) when the submodule was
# not initialized. Copy the whole context and fall back to fetching the same repository in that case.
COPY --link . /app

RUN --mount=type=cache,target=/root/.npm,sharing=locked <<EOF
    set -eu

    if [ ! -f /app/ASF-ui/package.json ]; then
        rm -rf /app/ASF-ui
        git clone --depth 1 --branch "$ASF_UI_REF" "$ASF_UI_REPOSITORY" /app/ASF-ui
    fi

    cd /app/ASF-ui

    echo "node: $(node --version)"
    echo "npm: $(npm --version)"

    npm ci --no-audit --no-fund --no-progress --prefer-offline
    npm run deploy
EOF

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0${IMAGESUFFIX} AS build-dotnet

ARG CONFIGURATION=Release
ARG TARGETARCH
ARG TARGETOS=linux

ENV DOTNET_CLI_TELEMETRY_OPTOUT=true
ENV DOTNET_NOLOGO=true

# Official plugins bundled in the image, mirroring the upstream Dockerfile
ENV PLUGINS_BUNDLED="ArchiSteamFarm.OfficialPlugins.ItemsMatcher ArchiSteamFarm.OfficialPlugins.MobileAuthenticator ArchiSteamFarm.OfficialPlugins.SteamTokenDumper"

WORKDIR /app

COPY --link . .

# Always take the UI bundle from the node stage, the context copy above may not contain one
COPY --from=build-ui --link /app/ASF-ui/dist ASF-ui/dist

RUN --mount=type=cache,target=/root/.nuget/packages,sharing=locked <<EOF
    set -eu

    dotnet --info

    # TARGETARCH/TARGETOS are injected by BuildKit; fall back to host defaults for classic builders
    arch="${TARGETARCH:-amd64}"
    os="${TARGETOS:-linux}"

    case "$arch" in
        "amd64") asf_variant="${os}-x64" ;;
        "arm") asf_variant="${os}-${arch}" ;;
        "arm64") asf_variant="${os}-${arch}" ;;
        *) echo "ERROR: Unsupported CPU architecture: ${arch}"; exit 1 ;;
    esac

    dotnet publish ArchiSteamFarm -c "$CONFIGURATION" -o "out" -p:ASFVariant=docker -p:ContinuousIntegrationBuild=true -p:UseAppHost=false -r "$asf_variant" --no-self-contained --nologo

    for plugin in $PLUGINS_BUNDLED; do
        dotnet publish "$plugin" -c "$CONFIGURATION" -o "out/plugins/$plugin" -p:ASFVariant=docker -p:ContinuousIntegrationBuild=true -p:UseAppHost=false -r "$asf_variant" --nologo
    done
EOF

FROM mcr.microsoft.com/dotnet/aspnet:11.0${IMAGESUFFIX} AS runtime

ENV ASF_PATH=/app \
    ASF_HEADLESS=1 \
    ASPNETCORE_URLS= \
    DOTNET_CLI_TELEMETRY_OPTOUT=true \
    DOTNET_EnableDiagnostics=0 \
    DOTNET_NOLOGO=true

LABEL maintainer="JustArchi <JustArchi@JustArchi.net>" \
    org.opencontainers.image.authors="JustArchi <JustArchi@JustArchi.net>" \
    org.opencontainers.image.url="https://github.com/JustArchiNET/ArchiSteamFarm/wiki/Docker" \
    org.opencontainers.image.documentation="https://github.com/JustArchiNET/ArchiSteamFarm/wiki" \
    org.opencontainers.image.source="https://github.com/JustArchiNET/ArchiSteamFarm" \
    org.opencontainers.image.vendor="JustArchiNET" \
    org.opencontainers.image.licenses="Apache-2.0" \
    org.opencontainers.image.title="ArchiSteamFarm" \
    org.opencontainers.image.description="ASF with S3-backed configuration storage and environment-driven setup"

EXPOSE 1242

RUN <<EOF
    set -eu

    # The base image may already use GID/UID 1000, in which case we reuse the existing entries
    if ! getent group 1000 >/dev/null; then
        groupadd -r -g 1000 asf
    fi

    if ! getent passwd 1000 >/dev/null; then
        useradd -r -d /app -g "$(getent group 1000 | cut -d: -f1)" -u 1000 -s /usr/sbin/nologin asf
    fi

    mkdir -p /app
EOF

COPY --from=build-dotnet --link /app/out /app
COPY --link docker/entrypoint.sh /usr/local/bin/asf-entrypoint.sh

RUN <<EOF
    set -eu

    chmod +x /usr/local/bin/asf-entrypoint.sh
    mkdir -p /app/config /app/logs
    chown -hR 1000:1000 /app
EOF

USER 1000:1000

WORKDIR /app

# No curl in the runtime image: a plain TCP connect to the IPC port is enough to know the process is alive.
# PORT is honoured so the same image works locally (1242) and on PaaS platforms that inject their own port (Render).
HEALTHCHECK --interval=30s --timeout=10s --start-period=90s --retries=3 CMD bash -c "exec 3<>/dev/tcp/127.0.0.1/${PORT:-1242}"

ENTRYPOINT ["/usr/local/bin/asf-entrypoint.sh"]