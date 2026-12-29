# syntax=docker/dockerfile:1

# Kaeo LLM Proxy - headless host + web dashboard + MCP server.
#
# Why the runtime stage is built by hand instead of using mcr.microsoft.com/dotnet/aspnet:
# Microsoft publishes no Debian image for .NET 10 or 11. aspnet:10.0 and aspnet:11.0 are
# Ubuntu (their manifest digests are identical to -noble and -resolute), and the Debian
# flavour of the tag series stopped after .NET 9. Debian is still a supported .NET operating
# system, it just has no image, so this installs the runtime with Microsoft's own
# dotnet-install.sh. Alpine was rejected: this app loads OnnxRuntime, sqlite-vec, LibGit2Sharp
# and SQLitePCLRaw as native assets, and musl is where that class of library fails at dlopen.
#
# Consequence worth knowing: with no scheduled image rebuilds, a .NET runtime security patch
# reaches this image only when the next code change rebuilds it.

ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:11.0
ARG RUNTIME_IMAGE=debian:trixie-slim

# ---------------------------------------------------------------------------
# build
# ---------------------------------------------------------------------------
FROM ${SDK_IMAGE} AS build
WORKDIR /src

# The whole tree rather than a copy-restore-copy dance: Directory.Build.props,
# Directory.Packages.props, src/Version.props and src/ModuleBuild.targets all feed evaluation,
# so a csproj-only restore layer would need every one of them duplicated. .dockerignore keeps
# this to source; stale obj/ from a Windows restore is excluded deliberately, since it would
# carry win-x64 and net48 graph results into a Linux restore.
COPY . .

# Release is not optional: a #if DEBUG branch in Program.cs pins the listen address to
# loopback, which would produce an image that starts but accepts no connections.
ARG KAEO_BUILD_NUMBER=
ARG BUILD_TIMESTAMP=
RUN set -eu; \
    # Accumulated into the positional parameters rather than one string: an unquoted $version_args
    # would word-split a timestamp containing spaces, and MSBuild reads the leftovers as extra
    # projects and dies with MSB1008. image.sh passes a spaceless stamp today, so this is latent
    # rather than live -- but the same arguments are built from a spaced stamp by ci/steps/build.ps1
    # and linux-build.sh, and nothing here should depend on which format a caller chose.
    if [ -n "${KAEO_BUILD_NUMBER}" ]; then set -- "$@" "-p:KaeoBuildNumber=${KAEO_BUILD_NUMBER}"; fi; \
    if [ -n "${BUILD_TIMESTAMP}" ]; then set -- "$@" "-p:KaeoBuildTimestamp=${BUILD_TIMESTAMP}"; fi; \
    # linux-x64 is the glibc RID, which is what Debian wants. Framework-dependent, matching
    # the linux-x64 artifact the Windows CI job already produces.
    dotnet publish "src/Kaeo LLM Proxy Headless/Kaeo LLM Proxy Headless.csproj" \
        -c Release -r linux-x64 --self-contained false \
        "$@" \
        -o /publish/app; \
    # The restore cache has to go in the same RUN that made it. Each RUN commits the difference
    # between its start and end state, so a /root/.nuget/packages left behind becomes part of the
    # layer and is written to the engine's store all over again on every build -- around 1.5 GB of
    # .nupkg files this image never runs. Nothing downstream needs it: the module stage restores
    # for itself, and the runtime stage copies only /publish. Removing it here is what keeps the
    # layer commit small enough that a nearly full agent store cannot fail it mid-write.
    rm -rf /root/.nuget/packages

# Modules are discovered by ModuleSeeder as <seedDir>/<Name>/<Name>.dll, so each one is
# published into a folder named after its own assembly. -p:TargetFrameworks= keeps restore on
# the portable flavor (the projects multi-target net11.0 + net11.0-windows, and restore would
# otherwise evaluate the Windows flavor and fail with NETSDK1100), while -f is what the Publish
# target additionally requires, since it errors with NETSDK1129 without it. PackModuleOnBuild=false
# skips .kaeomod generation: loose assemblies are the idempotent seed form, because the registry
# stores exactly the path it was given and so recognises its own work on the next start.
#
# -r linux-x64 is what keeps the image honest. Without a RID, publish copies every native
# runtime asset the dependency graph mentions: the Code Vector Store alone pulled in android,
# ios, linux-ppc64le, win-arm64 and win-x86 binaries, 327 MB of which this image can never use.
# Scoping to the RID flattens the remaining linux-x64 .so files next to the module DLL, which
# is the first path ModuleAssemblyLoadContext.LoadUnmanagedDll probes. Verified: 327 MB -> 57 MB.
#
# BUNDLE_MODULES decides which modules this image carries. The default is "none": the proxy, the
# dashboard and the MCP endpoint all start and work with zero modules, MCP is disabled until you
# turn it on, and a module is a plugin rather than a dependency -- so the base image ships none of
# them and stays small. Set it to "all", or to a comma/space-separated list of name fragments
# matched case-sensitively against the name after "Kaeo LLM Proxy Module " ("SSH,TeamCity", or "Web"
# for both Web modules).
#
# A deployment that wants the modules in the image itself must ask for them explicitly:
#     --build-arg BUNDLE_MODULES=all
# Leaving KAEO_MODULE_SEED_DIRECTORY empty at runtime is the alternative that needs no rebuild.
ARG BUNDLE_MODULES=none
RUN set -eu; \
    mkdir -p /publish/modules; \
    # The modules have to be stamped with the host's version, not their own. KAEO_BUILD_NUMBER
    # and BUILD_TIMESTAMP are stage-wide ARGs already declared above, but a shell variable set
    # in an earlier RUN is gone, so rebuild the same arguments here (same positional-parameter
    # reasoning as the host stage above).
    #
    # Omitting them was not cosmetic. Each module compiles Core/Infrastructure through its own
    # ProjectReference, so an unstamped module build resolves the days-since-epoch fallback
    # (~1.0.0.1090) while the host beside it says 1.0.0.28. The module's reference to
    # "Kaeo LLM Proxy Core, Version=1.0.0.1090" is then a downgrade the load context refuses to
    # unify with the host's older copy, so the module gets a second IKaeoModule type identity
    # and the host's IsAssignableFrom check on it fails. Same number, same type identity.
    if [ -n "${KAEO_BUILD_NUMBER}" ]; then set -- "$@" "-p:KaeoBuildNumber=${KAEO_BUILD_NUMBER}"; fi; \
    if [ -n "${BUILD_TIMESTAMP}" ]; then set -- "$@" "-p:KaeoBuildTimestamp=${BUILD_TIMESTAMP}"; fi; \
    if [ -z "${BUNDLE_MODULES}" ] || [ "${BUNDLE_MODULES}" = "none" ]; then \
        echo "BUNDLE_MODULES=${BUNDLE_MODULES:-none}: publishing no modules"; \
    else \
        wanted="$(printf '%s' "${BUNDLE_MODULES}" | tr ',' ' ')"; \
        for project in src/Kaeo\ LLM\ Proxy\ Module*/*.csproj; do \
            name="$(basename "$project" .csproj)"; \
            short="${name#Kaeo LLM Proxy Module }"; \
            selected=0; \
            if [ "${BUNDLE_MODULES}" = "all" ]; then \
                selected=1; \
            else \
                for word in $wanted; do \
                    case "$short" in *"$word"*) selected=1 ;; esac; \
                done; \
            fi; \
            if [ "$selected" -eq 0 ]; then \
                echo "skipping module $name (not selected by BUNDLE_MODULES=${BUNDLE_MODULES})"; \
                continue; \
            fi; \
            echo "Publishing module $name"; \
            dotnet publish "$project" \
                -c Release -f net11.0 -p:TargetFrameworks=net11.0 -p:PackModuleOnBuild=false \
                -r linux-x64 --self-contained false \
                "$@" \
                -o "/publish/modules/$name"; \
        done; \
    fi; \
    rm -rf /root/.nuget/packages

# ---------------------------------------------------------------------------
# runtime
# ---------------------------------------------------------------------------
FROM ${RUNTIME_IMAGE} AS runtime

ARG DOTNET_CHANNEL=11.0
# Re-declared so the stage can record it in the base-name annotation; a global ARG is not
# automatically in scope inside a stage.
ARG RUNTIME_IMAGE=debian:trixie-slim
ENV DOTNET_ROOT=/usr/share/dotnet \
    PATH=/usr/share/dotnet:$PATH \
    DOTNET_CLI_TELEMETRY_OPTOUT=1

# curl is needed both to fetch dotnet-install.sh and by the health probe. ICU has no
# unversioned package name in Debian, so resolve whatever the release ships rather than
# hard-coding a soname that breaks the day Debian bumps it.
RUN set -eux; \
    apt-get update; \
    apt-get install -y --no-install-recommends ca-certificates curl; \
    icu_package="$(apt-cache search --names-only '^libicu[0-9]+$' | awk 'NR==1 { print $1 }')"; \
    test -n "$icu_package"; \
    echo "Installing $icu_package"; \
    apt-get install -y --no-install-recommends "$icu_package"; \
    rm -rf /var/lib/apt/lists/*

RUN set -eux; \
    curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh; \
    # No --version: the channel resolves to the newest patch at build time, which is what
    # keeps the runtime current given the rebuild-only-on-code-change policy above.
    bash /tmp/dotnet-install.sh --runtime aspnetcore --channel "$DOTNET_CHANNEL" --install-dir /usr/share/dotnet; \
    rm -f /tmp/dotnet-install.sh; \
    /usr/share/dotnet/dotnet --list-runtimes

WORKDIR /app
COPY --from=build /publish/app/ ./
COPY --from=build /publish/modules/ ./modules/
COPY entrypoint.sh /app/entrypoint.sh

# .gitattributes pins *.sh to LF, but a Windows working tree still holds CRLF, which would
# surface as "/bin/sh^M: bad interpreter". Normalise at build time so the image is correct
# regardless of which checkout built it.
RUN set -eux; \
    sed -i 's/\r$//' /app/entrypoint.sh; \
    chmod +x /app/entrypoint.sh; \
    useradd --system --create-home --uid 10001 kaeo; \
    mkdir -p /data /data/modules; \
    chown -R kaeo:kaeo /data /app

USER kaeo

# Everything the application writes: settings.jsonc, the SQLite database (and the module
# packages that extract beside it), and the rolling logs. /app stays read-only.
# The modules seed folder lives on the volume (/data/modules) rather than in the read-only app
# dir, so the operator can drop .kaeomod packages or module folders in via a bind mount, and the
# entrypoint seeds any image-bundled modules (BUNDLE_MODULES) into it on first start. The Web
# Settings "Modules folder" field overrides this at runtime; KAEO_MODULE_SEED_DIRECTORY is the
# headless fallback the GUI setting does not replace.
# DOTNET_RUNNING_IN_CONTAINER is what the runtime stage tells the app it is containerised. The
# base image would set it, but this stage is plain Debian, and the fallback markers (/.dockerenv,
# /run/.containerenv) only exist on some runtimes. Without one of them a fresh container kept the
# desktop's loopback-only first-run rule and could not be claimed from a remote browser.
ENV DOTNET_RUNNING_IN_CONTAINER=true \
    KAEO_DATA_DIRECTORY=/data \
    KAEO_LISTEN_ADDRESS=0.0.0.0 \
    KAEO_LISTEN_PORT=11434 \
    KAEO_MODULE_SEED_DIRECTORY=/data/modules
VOLUME ["/data"]

# 11434 = Ollama-compatible proxy, 11435 = web dashboard (proxy port + 1 by default).
EXPOSE 11434 11435

# /api/version is served by the proxy and bypasses dashboard auth, so the probe needs no
# credentials. It answers a fixed version string, so it proves liveness only, not currency.
HEALTHCHECK --interval=30s --timeout=5s --start-period=45s --retries=3 \
    CMD curl -fsS "http://127.0.0.1:${KAEO_LISTEN_PORT}/api/version" || exit 1

ARG IMAGE_VERSION=dev
ARG GIT_COMMIT=unknown
ARG BUILD_TIMESTAMP=
LABEL org.opencontainers.image.title="Kaeo LLM Proxy" \
      org.opencontainers.image.description="Ollama-compatible LLM proxy with a web dashboard and MCP server" \
      org.opencontainers.image.source="https://github.com/Kaeo84/Kaeo-LLM-Proxy" \
      org.opencontainers.image.revision="${GIT_COMMIT}" \
      org.opencontainers.image.version="${IMAGE_VERSION}" \
      org.opencontainers.image.created="${BUILD_TIMESTAMP}" \
      org.opencontainers.image.base.name="${RUNTIME_IMAGE}"

ENTRYPOINT ["/app/entrypoint.sh"]
