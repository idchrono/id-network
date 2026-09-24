# idnet — CLIENT container image (the `idnet-desktop` binary: joins from a web-UI config file, headless-safe).
#   --config FILE → mesh node: needs /dev/net/tun + CAP_NET_ADMIN at RUNTIME (see compose.yaml), not here.
# The SERVER role (coordination + relay + web UI) has its own image — see Dockerfile.server (plan SPLIT T5).
# Build:  docker build -t idnet .        (or podman build; or ./scripts/container.sh build)

ARG DOTNET_VERSION=10.0

FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION} AS build
WORKDIR /src

# restore first — only the desktop client project (+ its Core reference) is needed for this image
COPY Directory.Build.props ./
COPY src/IdNet.Core/IdNet.Core.csproj src/IdNet.Core/
COPY src/IdNet.Desktop/IdNet.Desktop.csproj src/IdNet.Desktop/
RUN dotnet restore src/IdNet.Desktop/IdNet.Desktop.csproj --nologo

COPY src/ src/

# Version stamping mirrors scripts/build.sh: exact YYYY.MM.DD.HHMMSS in InformationalVersion, no .pdb.
ARG BUILD_VERSION=container
RUN dotnet publish src/IdNet.Desktop/IdNet.Desktop.csproj -c Release -o /app/publish --no-self-contained --nologo \
      -p:InformationalVersion="$BUILD_VERSION" \
      -p:IncludeSourceRevisionInInformationalVersion=false \
      -p:DebugType=none

# aspnet (not plain runtime): the desktop client embeds its local web UI (Microsoft.AspNetCore.App framework ref).
FROM mcr.microsoft.com/dotnet/aspnet:${DOTNET_VERSION}
# The build stamp as an image label: the deploy scripts compare stamps as plain strings (plan
# container-deploy). Re-declared: ARG does not cross stages.
ARG BUILD_VERSION=container
LABEL org.opencontainers.image.version=$BUILD_VERSION
# iproute2 — the client shells out to `ip` for TUN addressing/routes. iptables — the DNS redirect and
# the exit-node NAT (both run in the HOST's tables under host networking; harmless for the plain node
# profile — plan container-deploy).
RUN apt-get update \
 && apt-get install -y --no-install-recommends iproute2 iptables \
 && rm -rf /var/lib/apt/lists/*

WORKDIR /app
COPY --from=build /app/publish ./
COPY docker/entrypoint-node.sh /entrypoint-node.sh
RUN chmod +x /entrypoint-node.sh
# Runs as root inside the container: TUN creation and `ip` calls need CAP_NET_ADMIN, which is
# granted per-container (compose.yaml), so no host privileges are implied by this image.
# The entrypoint resolves IDNET_NODE_CONFIG (a one-time join link URL or a container config-file path)
# into --config; the profiles volume (/root/.config/idnet) persists across restarts.
ENTRYPOINT ["/entrypoint-node.sh"]
CMD ["--help"]
