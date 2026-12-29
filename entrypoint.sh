#!/bin/sh
# Container entrypoint.
#
# exec is the point of this file: it makes the app PID 1, so the SIGTERM from `docker stop`
# reaches the PosixSignalRegistration handler that drains in-flight requests. A plain `dotnet`
# invocation here would leave the shell as PID 1 and turn a graceful drain into a SIGKILL after
# the grace period.
#
# No settings are generated. The app writes its own annotated settings.jsonc on first run, and
# the container-specific values come from the KAEO_* defaults set in the image — rewriting JSON
# with sed here would be the fragile version of this.
set -e

# A bind mount over /data replaces the image's directory (and its ownership) with whatever the
# host path has, so make sure it exists before the app tries to create files in it.
data_dir="${KAEO_DATA_DIRECTORY:-/data}"
mkdir -p "$data_dir"

# Seed bundled modules onto the volume. When the image was built with BUNDLE_MODULES, the
# modules sit read-only in /app/modules; the seed folder the app scans is on the data volume
# (/data/modules) so the operator can inspect, replace, or delete them without a rebuild.
# Each module folder is copied only when the volume does not already hold one by that name:
# a copy you edited, or one the app imported through the GUI, wins over the image's copy.
# That also means an image upgrade does not silently overwrite a customised module — delete
# the volume copy to get the newly bundled one back. Failures here are warnings, not fatal:
# the proxy must still start with whatever modules it can find.
seed_dir="${KAEO_MODULE_SEED_DIRECTORY:-$data_dir/modules}"
mkdir -p "$seed_dir" 2>/dev/null || true
if [ -d /app/modules ]; then
    for mod in /app/modules/*; do
        [ -d "$mod" ] || continue
        dest="$seed_dir/$(basename "$mod")"
        [ -e "$dest" ] && continue
        cp -R "$mod" "$dest" 2>/dev/null || \
            echo "warning: could not seed $(basename "$mod") into $seed_dir" >&2
    done
fi

exec dotnet "Kaeo LLM Proxy Headless.dll" "$@"
