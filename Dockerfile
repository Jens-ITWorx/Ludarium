# syntax=docker/dockerfile:1.7
FROM alpine:3.23@sha256:fd791d74b68913cbb027c6546007b3f0d3bc45125f797758156952bc2d6daf40 AS emulator
ARG EMULATORJS_VERSION=4.2.3
ARG EMULATORJS_SHA256=07d451bc06fa3ad04ab30d9b94eb63ac34ad0babee52d60357b002bde8f3850b
COPY .build-inputs/emulatorjs/ /tmp/emulatorjs-input/
RUN fetch() { \
      url="$1"; destination="$2"; attempt=1; \
      while :; do \
        if wget -q -T 60 "$url" -O "${destination}.part"; then mv "${destination}.part" "$destination"; return 0; fi; \
        rm -f "${destination}.part"; \
        [ "$attempt" -lt 5 ] || return 1; \
        sleep "$attempt"; attempt=$((attempt + 1)); \
      done; \
    } \
    && apk add --no-cache p7zip \
    && if [ -f "/tmp/emulatorjs-input/${EMULATORJS_VERSION}.7z" ]; then cp "/tmp/emulatorjs-input/${EMULATORJS_VERSION}.7z" /tmp/emulatorjs.7z; else fetch "https://github.com/EmulatorJS/EmulatorJS/releases/download/v${EMULATORJS_VERSION}/${EMULATORJS_VERSION}.7z" /tmp/emulatorjs.7z; fi \
    && echo "${EMULATORJS_SHA256}  /tmp/emulatorjs.7z" | sha256sum -c - \
    && 7z x -y /tmp/emulatorjs.7z -o/emulatorjs >/dev/null \
    && find /emulatorjs/data/cores -type f ! -path '/emulatorjs/data/cores/reports/*' ! -name 'fceumm-*' ! -name 'snes9x-*' ! -name 'gambatte-*' ! -name 'mgba-*' ! -name 'melonds-*' ! -name 'genesis_plus_gx-*' ! -name 'pcsx_rearmed-*' ! -name 'mednafen_psx_hw-*' ! -name 'ppsspp-*' ! -name 'cores.json' ! -name 'core-README.md' -delete \
    && sed -i 's#https://cdn.emulatorjs.org/stable/data/version.json#/emulatorjs/data/version.json#g' /emulatorjs/data/emulator.min.js /emulatorjs/data/src/emulator.js \
    && ! grep -R -F 'https://cdn.emulatorjs.org/stable/data/version.json' /emulatorjs/data \
    && printf '%s\n' 'EmulatorJS 4.2.3 update metadata is resolved from the bundled same-origin version.json; no runtime CDN request is allowed.' > /emulatorjs/LUDARIUM_PATCHES.txt \
    && rm /tmp/emulatorjs.7z

# Play!.js is compiled from one immutable upstream source revision with the same Emscripten version
# used by upstream's JavaScript workflow. Runtime bytes never come from the mutable production CDN.
FROM emscripten/emsdk:4.0.1@sha256:b768192dc2511004995863f9ef910c3e22f700e24d587f0a092d65b872d3b29f AS playjs
ARG PLAYJS_SOURCE_COMMIT=d44bfa1814b729d4a3ed3c6c3a945432d5ee5bbe
# Play!'s CMakePresets.json uses preset schema 4 (CMake >= 3.23); the emsdk image ships CMake 3.22.
ARG CMAKE_VERSION=3.31.6
ARG CMAKE_SHA256=5a1133ff103c71eb5120e2cc3de922733e7d8a26a98ae716397e8676adb367bf
USER root
RUN apt-get update \
    && apt-get install -y --no-install-recommends git ninja-build ca-certificates curl \
    && rm -rf /var/lib/apt/lists/* \
    && curl --fail --location --silent --show-error --retry 5 \
      "https://github.com/Kitware/CMake/releases/download/v${CMAKE_VERSION}/cmake-${CMAKE_VERSION}-linux-x86_64.tar.gz" \
      -o /tmp/cmake.tar.gz \
    && echo "${CMAKE_SHA256}  /tmp/cmake.tar.gz" | sha256sum -c - \
    && tar -xzf /tmp/cmake.tar.gz -C /opt \
    && rm /tmp/cmake.tar.gz
ENV PATH="/opt/cmake-3.31.6-linux-x86_64/bin:${PATH}"
WORKDIR /src
RUN git init play \
    && cd play \
    && git remote add origin https://github.com/jpd002/Play-.git \
    && git fetch --depth 1 origin "${PLAYJS_SOURCE_COMMIT}" \
    && git checkout --detach FETCH_HEAD \
    && test "$(git rev-parse HEAD)" = "${PLAYJS_SOURCE_COMMIT}" \
    && git config url.https://github.com/.insteadOf git://github.com/ \
    && git submodule sync --recursive \
    && git submodule update --init --recursive
WORKDIR /src/play
RUN emcmake cmake --preset wasm-ninja \
    && cmake --build --preset wasm-ninja-release --parallel 2 \
    && mkdir -p /playjs \
    && cp build_cmake/build/wasm-ninja/Source/ui_js/Release/Play.js /playjs/Play.js \
    && cp build_cmake/build/wasm-ninja/Source/ui_js/Release/Play.wasm /playjs/Play.wasm \
    && cp License.txt /playjs/LICENSE.txt \
    && printf '%s\n' \
      "runtime_source=https://github.com/jpd002/Play-" \
      "source_commit=${PLAYJS_SOURCE_COMMIT}" \
      "emscripten_version=4.0.1" \
      "cmake_version=${CMAKE_VERSION}" \
      "emscripten_image=emscripten/emsdk@sha256:b768192dc2511004995863f9ef910c3e22f700e24d587f0a092d65b872d3b29f" \
      "Play.js.sha256=$(sha256sum /playjs/Play.js | awk '{print $1}')" \
      "Play.wasm.sha256=$(sha256sum /playjs/Play.wasm | awk '{print $1}')" \
      "License.txt.sha256=$(sha256sum /playjs/LICENSE.txt | awk '{print $1}')" > /playjs/PROVENANCE.txt

FROM alpine:3.23@sha256:fd791d74b68913cbb027c6546007b3f0d3bc45125f797758156952bc2d6daf40 AS n64wasm
ARG N64WASM_COMMIT=bfac222f8a27287022844b47000328531834e9c1
ARG N64WASM_JS_SHA256=1db1dce5e356d1a1673d5dab6f73afd30bf4b69523c3292b1d44e33ff8f4d22e
ARG N64WASM_WASM_SHA256=c829ac2ac2a620816a3906af1135c1203f606b92ae7a6e118ea8a90749f028ea
ARG N64WASM_ASSETS_SHA256=72f8b414469d0b40630c82ca193b6f67dba906bd84ccc43991ee1ac3e4b900a2
ARG N64WASM_LICENSE_SHA256=46f8e130794f92e25e5865be3a363c3fb30210a428303c27262690cfc375c3d4
RUN fetch() { \
      url="$1"; destination="$2"; attempt=1; \
      while :; do \
        if wget -q -T 60 "$url" -O "${destination}.part"; then mv "${destination}.part" "$destination"; return 0; fi; \
        rm -f "${destination}.part"; \
        [ "$attempt" -lt 5 ] || return 1; \
        sleep "$attempt"; attempt=$((attempt + 1)); \
      done; \
    } \
    && mkdir -p /n64wasm \
    && fetch "https://raw.githubusercontent.com/nbarkhina/N64Wasm/${N64WASM_COMMIT}/dist/n64wasm.js" /n64wasm/n64wasm.js \
    && fetch "https://raw.githubusercontent.com/nbarkhina/N64Wasm/${N64WASM_COMMIT}/dist/n64wasm.wasm" /n64wasm/n64wasm.wasm \
    && fetch "https://raw.githubusercontent.com/nbarkhina/N64Wasm/${N64WASM_COMMIT}/dist/assets.zip" /n64wasm/assets.zip \
    && fetch "https://raw.githubusercontent.com/nbarkhina/N64Wasm/${N64WASM_COMMIT}/LICENSE" /n64wasm/LICENSE \
    && echo "${N64WASM_JS_SHA256}  /n64wasm/n64wasm.js" | sha256sum -c - \
    && echo "${N64WASM_WASM_SHA256}  /n64wasm/n64wasm.wasm" | sha256sum -c - \
    && echo "${N64WASM_ASSETS_SHA256}  /n64wasm/assets.zip" | sha256sum -c - \
    && echo "${N64WASM_LICENSE_SHA256}  /n64wasm/LICENSE" | sha256sum -c -

FROM node:24.4.1-alpine@sha256:820e86612c21d0636580206d802a726f2595366e1b867e564cbc652024151e8a AS web
WORKDIR /src
COPY src/Ludarium.Web/package.json src/Ludarium.Web/package-lock.json ./
RUN npm ci --ignore-scripts
COPY src/Ludarium.Web/ ./
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0.302@sha256:72dd743782f2ae7e5476fd64f6a460045e3998dc862218b80e6944cba79a01b0 AS build
WORKDIR /src
COPY NuGet.config global.json Directory.Build.props VERSION Ludarium.slnx ./
COPY src/ ./src/
RUN dotnet restore src/Ludarium.Api/Ludarium.Api.csproj --locked-mode \
    && dotnet restore src/Ludarium.HealthCheck/Ludarium.HealthCheck.csproj --locked-mode
COPY --from=web /artifacts/web/ ./src/Ludarium.Api/wwwroot/
COPY --from=emulator /emulatorjs/ ./src/Ludarium.Api/wwwroot/emulatorjs/
COPY --from=playjs /playjs/ ./src/Ludarium.Api/wwwroot/playjs/
COPY --from=n64wasm /n64wasm/ ./src/Ludarium.Api/wwwroot/n64wasm/
RUN dotnet publish src/Ludarium.Api/Ludarium.Api.csproj -c Release --no-restore -o /app/publish /p:UseAppHost=false \
    && dotnet publish src/Ludarium.HealthCheck/Ludarium.HealthCheck.csproj -c Release --no-restore -o /app/health /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0.15-azurelinux3.0-distroless@sha256:cc62624ed65e094785e3a5efc2a85da2635204b383fd619f2c50df59fdb14260 AS final
WORKDIR /app
ENV ASPNETCORE_URLS=http://0.0.0.0:8734 \
    LUDARIUM_LIBRARY_ROOT=/library \
    DOTNET_EnableDiagnostics=0 \
    DOTNET_hostBuilder__reloadConfigOnChange=false \
    LUDARIUM_EXPORTS=/app/exports
COPY --from=build --chown=$APP_UID:0 /app/publish ./
COPY --from=build --chown=$APP_UID:0 /app/health ./health/
USER $APP_UID
EXPOSE 8734
HEALTHCHECK --interval=30s --timeout=10s --start-period=120s --start-interval=5s --retries=3 CMD ["dotnet", "/app/health/Ludarium.HealthCheck.dll"]
ENTRYPOINT ["dotnet", "Ludarium.Api.dll"]
# Release identity goes last: it changes on every commit, and declaring it earlier would invalidate
# every later layer (including the patched apt layer) and produce a new image for docs-only changes.
ARG LUDARIUM_SOURCE_REVISION=local
ARG LUDARIUM_RELEASE_VERSION=unversioned
LABEL org.opencontainers.image.revision="${LUDARIUM_SOURCE_REVISION}"
LABEL org.opencontainers.image.version="${LUDARIUM_RELEASE_VERSION}"
