# idnet — CLIENT container image (the `idnet` binary: `up`, Linux mesh node).
#   up     → mesh node: needs /dev/net/tun + CAP_NET_ADMIN at RUNTIME (see compose.yaml), not here.
# The SERVER role (coordination + relay + web UI) has its own image — see Dockerfile.server (plan SPLIT T5).
# Build:  docker build -t idnet .        (or podman build; or ./scripts/container.sh build)

ARG DOTNET_VERSION=10.0

FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION} AS build
WORKDIR /src

# restore first — only the client project (+ its Core reference) is needed for this image
COPY Directory.Build.props ./
COPY src/IdNet.Core/IdNet.Core.csproj src/IdNet.Core/
COPY src/IdNet.Client/IdNet.Client.csproj src/IdNet.Client/
RUN dotnet restore src/IdNet.Client/IdNet.Client.csproj --nologo

COPY src/ src/

# Version stamping mirrors scripts/build.sh: exact YYYY.MM.DD.HHMMSS in InformationalVersion, no .pdb.
ARG BUILD_VERSION=container
RUN dotnet publish src/IdNet.Client/IdNet.Client.csproj -c Release -o /app/publish --no-self-contained --nologo \
      -p:InformationalVersion="$BUILD_VERSION" \
      -p:IncludeSourceRevisionInInformationalVersion=false \
      -p:DebugType=none

FROM mcr.microsoft.com/dotnet/runtime:${DOTNET_VERSION}
# iproute2 — the client shells out to `ip` for TUN addressing/routes.
# iptables, procps — only used by `up --as-gateway` (member exit node) NAT/forwarding setup; harmless otherwise.
RUN apt-get update \
 && apt-get install -y --no-install-recommends iproute2 iptables procps \
 && rm -rf /var/lib/apt/lists/*

WORKDIR /app
COPY --from=build /app/publish ./
# Runs as root inside the container: TUN creation and `ip` calls need CAP_NET_ADMIN, which is
# granted per-container (compose.yaml), so no host privileges are implied by this image.
ENV IDNET_PSK_FILE=/etc/idnet/psk.hex
ENTRYPOINT ["/app/idnet"]
CMD ["--help"]
