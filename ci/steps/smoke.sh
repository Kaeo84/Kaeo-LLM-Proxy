#!/usr/bin/env bash
# CI step: smoke-test the freshly built image.
#
# Proves the things a build cannot prove: that the runtime stage actually has a working ASP.NET
# runtime, that the data-root seam writes into the mounted volume, that the baked modules get
# seeded, and that SIGTERM drains instead of being killed. A green compile means none of those.
#
# No credentials are needed: both probes hit endpoints that bypass dashboard auth.
set -euo pipefail

cd "$(dirname "$0")/../.."

# shellcheck disable=SC1091
[ -f ci/.image-tag ] && . ./ci/.image-tag
IMAGE_TAG="${IMAGE_TAG:-kaeo-llm-proxy:current}"
ENGINE="${ENGINE:-}"

if [ -z "$ENGINE" ]; then
	for candidate in podman docker; do
		if command -v "$candidate" >/dev/null 2>&1 && "$candidate" info >/dev/null 2>&1; then
			ENGINE="$candidate"
			break
		fi
	done
fi
if [ -z "$ENGINE" ]; then echo "No usable container engine found." >&2; exit 1; fi

# High ports so a concurrent build or a real instance on the agent cannot collide.
PROXY_PORT="${SMOKE_PROXY_PORT:-21434}"
DASHBOARD_PORT="${SMOKE_DASHBOARD_PORT:-21435}"
NAME="kaeo-smoke-$$"
DATA_DIR="$(mktemp -d)"
fail() { echo "SMOKE FAIL: $1" >&2; exit 1; }

cleanup() {
	"$ENGINE" rm -f "$NAME" >/dev/null 2>&1 || true
	rm -rf "$DATA_DIR"
}
trap cleanup EXIT

echo "Smoke-testing $IMAGE_TAG"
"$ENGINE" run -d --name "$NAME" \
	-e KAEO_DATA_DIRECTORY=/data \
	-e KAEO_LISTEN_ADDRESS=0.0.0.0 \
	-e KAEO_LISTEN_PORT=11434 \
	-e KAEO_DASHBOARD_PORT=11435 \
	-v "$DATA_DIR:/data" \
	-p "127.0.0.1:${PROXY_PORT}:11434" \
	-p "127.0.0.1:${DASHBOARD_PORT}:11435" \
	"$IMAGE_TAG" >/dev/null

# The first run creates the settings file, the database and the admin prompt, so give it room.
echo "Waiting for the proxy on :${PROXY_PORT}..."
ready=""
for _ in $(seq 1 45); do
	if ! "$ENGINE" inspect -f '{{.State.Running}}' "$NAME" 2>/dev/null | grep -q true; then
		"$ENGINE" logs "$NAME" >&2
		fail "container exited during startup"
	fi
	if curl -fsS "http://127.0.0.1:${PROXY_PORT}/api/version" >/dev/null 2>&1; then ready=yes; break; fi
	sleep 2
done
[ -n "$ready" ] || { "$ENGINE" logs "$NAME" >&2; fail "proxy did not answer /api/version within 90s"; }
echo "  proxy answered /api/version"

# The dashboard is a separate listener; a container that only brought up the proxy would still
# pass the probe above, and an operator would find an unreachable management UI.
if curl -fsS "http://127.0.0.1:${DASHBOARD_PORT}/api/auth/status" >/dev/null 2>&1; then
	echo "  dashboard answered /api/auth/status"
else
	"$ENGINE" logs "$NAME" >&2
	fail "dashboard did not answer /api/auth/status"
fi

# The data-root seam is the whole persistence model, so check it on disk rather than trusting the
# startup log line.
[ -f "$DATA_DIR/settings.jsonc" ] || fail "settings.jsonc was not written into the mounted volume"
echo "  settings.jsonc landed in the volume"

# Module seeding is opt-in via KAEO_MODULE_SEED_DIRECTORY, which the image sets. Four modules are
# baked in. Serilog writes to the volume rather than stdout, so the startup log file is the
# evidence here -- `podman logs` will not contain these lines.
seeded=0
for log in "$DATA_DIR"/logs/startup-*.log; do
	[ -f "$log" ] || continue
	count="$(grep -c 'Seeded module' "$log" || true)"
	seeded=$((seeded + ${count:-0}))
done
echo "  modules seeded: $seeded"
[ "$seeded" -ge 1 ] || fail "no baked modules were seeded (see $DATA_DIR/logs)"

# SIGTERM must reach the app as PID 1 and drain. A non-zero exit or a kill means the entrypoint
# lost the exec and containers would be SIGKILLed on every redeploy.
echo "Checking graceful shutdown..."
"$ENGINE" stop -t 30 "$NAME" >/dev/null
exit_code="$("$ENGINE" inspect -f '{{.State.ExitCode}}' "$NAME" 2>/dev/null || echo '?')"
if [ "$exit_code" != "0" ]; then
	"$ENGINE" logs "$NAME" >&2
	fail "container exited $exit_code after SIGTERM (expected a clean 0)"
fi
echo "  clean shutdown (exit 0)"

echo "SMOKE PASS"
