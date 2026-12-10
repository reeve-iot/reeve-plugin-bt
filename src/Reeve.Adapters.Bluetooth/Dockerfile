# syntax=docker/dockerfile:1@sha256:572cebbc2b15e6f84c077742952674889cb63cd5e9b80abdffcbe587b6f19183

FROM mcr.microsoft.com/dotnet/sdk:11.0@sha256:6a14ece77c00a311b43289dd63ba7ae5aec70242374648fb9c32e629a1434f7d AS dotnet-build

# Native AOT links the adapter with clang (the AOT runtime pack brings its own static zlib). The build runs on a
# runner of the target architecture (see the release workflow), so no cross toolchain is needed.
RUN apt-get update \
    && apt-get install -y --no-install-recommends clang \
    && rm -rf /var/lib/apt/lists/*

WORKDIR /src

COPY nuget.config Directory.Build.props Directory.Build.targets ./
COPY tools/third-party-notices/ThirdPartyNotices.targets tools/third-party-notices/WriteThirdPartyNotices.cs tools/third-party-notices/
COPY tools/third-party-notices/licenses/ tools/third-party-notices/licenses/
COPY src/Reeve.Ble.Decoding/ src/Reeve.Ble.Decoding/
COPY src/Reeve.Adapters.Bluetooth/ src/Reeve.Adapters.Bluetooth/

ARG TARGETARCH
RUN case "$TARGETARCH" in \
      amd64) rid=linux-x64 ;; \
      arm64) rid=linux-arm64 ;; \
      *) echo "unsupported TARGETARCH '$TARGETARCH'" >&2; exit 1 ;; \
    esac \
    && dotnet publish src/Reeve.Adapters.Bluetooth/Reeve.Adapters.Bluetooth.csproj \
      -c Release \
      -r "$rid" \
      -o /app/publish \
    && rm -f /app/publish/*.dbg

FROM mcr.microsoft.com/dotnet/runtime-deps:11.0@sha256:e774335391e7f308817411c09dc2066faf8de8250b1a2ee9cd6611024e366e71 AS final

LABEL org.opencontainers.image.licenses="MIT"

COPY LICENSE /usr/share/licenses/reeve/LICENSE

RUN --mount=type=bind,source=tools/third-party-notices/os-packages.sh,target=/tmp/os-packages.sh \
    apt-get update \
    && apt-get install -y --no-install-recommends bluez dbus libcap2-bin rfkill \
    && sh /tmp/os-packages.sh /usr/share/doc/reeve/OS-PACKAGES.md \
    && rm -rf /var/lib/apt/lists/*

# reeve (65532) is the user of the host variant (reeve-plugin.host.json), which runs the whole container without
# root. The bundled variant starts the container as root and narrows each process's capabilities instead; see the
# entrypoint.
# The image's machine id (/etc/machine-id, which the dbus package links /var/lib/dbus/machine-id to) is fixed at
# build time, so every container of the image shares it and the entrypoint writes nothing under /etc. Only the
# private bus reads it.
RUN groupadd --system --gid 65532 reeve \
    && useradd --system --uid 65532 --gid 65532 --no-create-home --home-dir /nonexistent \
        --shell /usr/sbin/nologin reeve \
    && dbus-uuidgen --ensure=/etc/machine-id

COPY src/Reeve.Adapters.Bluetooth/docker/reeve-dbus-system.conf /etc/reeve-dbus/system.conf
COPY src/Reeve.Adapters.Bluetooth/docker/entrypoint.sh /usr/local/bin/reeve-bt-entrypoint.sh
RUN chmod +x /usr/local/bin/reeve-bt-entrypoint.sh

WORKDIR /app
COPY --from=dotnet-build /app/publish .
RUN printf '%s\n' \
        '' \
        '## Operating system packages' \
        '' \
        'The operating system packages of this image, with their licences and the written offer' \
        'for their source code, are listed in `/usr/share/doc/reeve/OS-PACKAGES.md`.' \
    >> /app/THIRD-PARTY-NOTICES.md

# A runtime that does not set a user starts the image as reeve, which suits the host variant. The bundled BlueZ
# stack needs the container to start as root: reeve-plugin.json declares runAsRoot, and by hand it is docker run --user 0.
USER 65532:65532

ENTRYPOINT ["/usr/local/bin/reeve-bt-entrypoint.sh"]
