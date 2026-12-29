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

# The image carries no modules -- they are plugins the operator installs through the dashboard
# or by dropping packages into the seed folder on the volume. Nothing to seed here.

exec dotnet "Kaeo LLM Proxy Headless.dll" "$@"
