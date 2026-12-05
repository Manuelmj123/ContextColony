# syntax=docker/dockerfile:1
#
# ContextColony production image.
#
#   docker build -t contextcolony:local .
#
# One image contains three entry points:
#   * API + dashboard + MCP Streamable HTTP (default):  dotnet ContextColony.Api.dll
#   * Background worker (scale-out):                     dotnet /app/worker/ContextColony.Worker.dll
#   * MCP stdio server (for `docker exec -i`):           /app/mcp/contextcolony-mcp  (also on PATH as contextcolony-mcp)
#
# Multi-arch: the SDK stages run on the build platform and cross-publish for $TARGETARCH,
# so `docker buildx build --platform linux/amd64,linux/arm64` does not need emulation for compilation.

ARG DOTNET_VERSION=10.0
ARG NODE_VERSION=22

# --------------------------------------------------------------------------------------------
# Stage 1: dashboard (React + TypeScript, Vite) -> /src/web/dist
# --------------------------------------------------------------------------------------------
FROM --platform=$BUILDPLATFORM node:${NODE_VERSION}-alpine AS web
WORKDIR /src/web
ENV CI=true \
    NPM_CONFIG_UPDATE_NOTIFIER=false \
    NPM_CONFIG_FUND=false \
    NPM_CONFIG_AUDIT=false
# Dependency layer: only re-runs when the manifest/lockfile change.
COPY web/package.json web/package-lock.json* ./
RUN --mount=type=cache,target=/root/.npm \
    if [ -f package-lock.json ]; then npm ci; else npm install; fi
COPY web/ ./
RUN npm run build

# --------------------------------------------------------------------------------------------
# Stage 2: .NET build/publish
# --------------------------------------------------------------------------------------------
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION} AS build
ARG TARGETARCH
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1

# Restore layer: copy only solution-level props and project files so restore is cached
# until a dependency changes. Keep this list in sync when projects are added.
COPY ContextColony.slnx Directory.Build.props Directory.Packages.props ./
COPY src/ContextColony.Domain/ContextColony.Domain.csproj                 src/ContextColony.Domain/
COPY src/ContextColony.Application/ContextColony.Application.csproj       src/ContextColony.Application/
COPY src/ContextColony.Infrastructure/ContextColony.Infrastructure.csproj src/ContextColony.Infrastructure/
COPY src/ContextColony.Mcp/ContextColony.Mcp.csproj                       src/ContextColony.Mcp/
COPY src/ContextColony.McpStdio/ContextColony.McpStdio.csproj             src/ContextColony.McpStdio/
COPY src/ContextColony.Worker/ContextColony.Worker.csproj                 src/ContextColony.Worker/
COPY src/ContextColony.Api/ContextColony.Api.csproj                       src/ContextColony.Api/

RUN --mount=type=cache,id=nuget,target=/root/.nuget/packages \
    dotnet restore src/ContextColony.Api/ContextColony.Api.csproj -a "$TARGETARCH" \
 && dotnet restore src/ContextColony.Worker/ContextColony.Worker.csproj -a "$TARGETARCH" \
 && dotnet restore src/ContextColony.McpStdio/ContextColony.McpStdio.csproj -a "$TARGETARCH"

COPY src/ ./src/

RUN --mount=type=cache,id=nuget,target=/root/.nuget/packages \
    dotnet publish src/ContextColony.Api/ContextColony.Api.csproj \
        -c "$BUILD_CONFIGURATION" -a "$TARGETARCH" --no-restore --self-contained false \
        -o /app /p:UseAppHost=false \
 && dotnet publish src/ContextColony.Worker/ContextColony.Worker.csproj \
        -c "$BUILD_CONFIGURATION" -a "$TARGETARCH" --no-restore --self-contained false \
        -o /app/worker /p:UseAppHost=false \
 && dotnet publish src/ContextColony.McpStdio/ContextColony.McpStdio.csproj \
        -c "$BUILD_CONFIGURATION" -a "$TARGETARCH" --no-restore --self-contained false \
        -o /app/mcp /p:UseAppHost=true

# --------------------------------------------------------------------------------------------
# Stage 3: runtime
# --------------------------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/aspnet:${DOTNET_VERSION} AS runtime

ARG VERSION=0.1.0
ARG REVISION=unknown
LABEL org.opencontainers.image.title="ContextColony" \
      org.opencontainers.image.description="Shared, persistent, continuously-learning engineering knowledge for AI coding agents (MCP)." \
      org.opencontainers.image.licenses="MIT" \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.revision="${REVISION}"

# git: cloning/fetching remote repositories (the CLI is used; hooks are never executed).
# curl: container HEALTHCHECK. ca-certificates: HTTPS to Git hosts and optional AI providers.
# hadolint ignore=DL3008
RUN apt-get update \
 && apt-get install -y --no-install-recommends git ca-certificates curl \
 && rm -rf /var/lib/apt/lists/* \
 # Repositories are cloned by the app user into a volume; allow git to operate on them.
 && git config --system --add safe.directory '*' \
 # Never run repository-provided hooks, even if a clone ends up containing some.
 && git config --system core.hooksPath /dev/null

WORKDIR /app

COPY --from=build /app ./
COPY --from=web /src/web/dist ./wwwroot

RUN ln -s /app/mcp/contextcolony-mcp /usr/local/bin/contextcolony-mcp \
 && mkdir -p /data/repos \
 && chown -R "$APP_UID":"$APP_UID" /data

ENV ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_ROOT=/usr/share/dotnet \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    Storage__RepositoriesPath=/data/repos \
    GIT_TERMINAL_PROMPT=0

VOLUME ["/data"]
EXPOSE 8080

# Non-root user "app" provided by the .NET base images (uid 1654 = $APP_UID).
USER 1654

HEALTHCHECK --interval=30s --timeout=5s --start-period=60s --retries=3 \
    CMD ["curl", "-fsS", "--max-time", "4", "http://localhost:8080/health/live"]

ENTRYPOINT ["dotnet", "ContextColony.Api.dll"]
