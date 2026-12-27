#!/usr/bin/env bash
# TeamCity step: smoke-test the image that was just built.
#
# Proves what a green compile cannot: that the runtime stage has a working ASP.NET runtime, that
# the data-root seam writes into the mounted volume, that the modules the image was told to carry
# were seeded (and that one told to carry none seeded nothing), and that SIGTERM drains instead of
# being killed.
#
# Two constraints come from the agents themselves. The published port is created by the host
# engine, so it is NOT reachable on the agent container's own loopback -- the probe walks a list
# of candidate hosts. And the agent image ships neither iproute2 nor a guaranteed curl, so probes
# use bash's /dev/tcp and the in-container checks use exec rather than the filesystem.
set -euo pipefail
cd "$(dirname "$0")/../.."

# shellcheck disable=SC1091
[ -f ci/.image-env ] && . ./ci/.image-env
IMAGE="${IMAGE:-kaeo-llm-proxy}"
VERSION="${VERSION:-current}"

CONTAINER_CLI="${CONTAINER_CLI:-$(command -v podman || command -v docker || true)}"
if [ -z "$CONTAINER_CLI" ]; then
	echo "neither podman nor docker CLI found on PATH" >&2
	exit 1
fi

PROXY_PORT="${SMOKE_PROXY_PORT:-21434}"
DASHBOARD_PORT="${SMOKE_DASHBOARD_PORT:-21435}"
container="kaeo-ci-smoke-$$"
volume="kaeo-ci-smoke-$$"
# Every failure path dumps the same block, because the useful signal is usually not in the line
# that failed: whether the app bound its listeners, what landed in /data, and what the startup log
# says together decide between a broken image and an agent that cannot reach its own ports.
diagnose() {
	echo "--- diagnose: container state ---" >&2
	"$CONTAINER_CLI" inspect -f 'running={{.State.Running}} exit={{.State.ExitCode}} oom={{.State.OOMKilled}} error={{.State.Error}}' "$container" 2>&1 >&2 || true
	echo "--- diagnose: engine logs (tail 40) ---" >&2
	"$CONTAINER_CLI" logs "$container" 2>&1 | tail -n 40 >&2 || true
	echo "--- diagnose: /data inside the container ---" >&2
	"$CONTAINER_CLI" exec "$container" sh -c 'ls -laR /data 2>&1 | head -n 40' >&2 || true
	echo "--- diagnose: startup log tail ---" >&2
	"$CONTAINER_CLI" exec "$container" sh -c 'tail -n 40 /data/logs/startup-*.log 2>&1' >&2 || true
	echo "--- diagnose: listeners the app reports ---" >&2
	"$CONTAINER_CLI" exec "$container" sh -c 'grep -Ei "listen|dashboard|proxy started|error|exception" /data/logs/app/*.log 2>/dev/null | tail -n 20' >&2 || true
}

fail() { echo "SMOKE FAIL: $1" >&2; diagnose; exit 1; }

cleanup() {
	"$CONTAINER_CLI" rm -f "$container" >/dev/null 2>&1 || true
	"$CONTAINER_CLI" volume rm "$volume" >/dev/null 2>&1 || true
}
trap cleanup EXIT

echo "smoke-testing ${IMAGE}:${VERSION}"
"$CONTAINER_CLI" volume create "$volume" >/dev/null
"$CONTAINER_CLI" run -d --name "$container" \
	-v "${volume}:/data" \
	-p "${PROXY_PORT}:11434" \
	-p "${DASHBOARD_PORT}:11435" \
	"${IMAGE}:${VERSION}" >/dev/null

# Default gateway of the agent container, read from procfs so the script does not need iproute2.
# The gateway column is little-endian hex.
gateway=''
while read -r iface dest gw_hex rest; do
	if [ "$dest" = "00000000" ] && [ "$gw_hex" != "00000000" ]; then
		gateway="$((16#${gw_hex:6:2})).$((16#${gw_hex:4:2})).$((16#${gw_hex:2:2})).$((16#${gw_hex:0:2}))"
		break
	fi
done < /proc/net/route

hosts=()
[ -n "${SMOKE_BASE_URL:-}" ] && hosts+=("${SMOKE_BASE_URL#http://}")
hosts+=("host.containers.internal")
[ -n "$gateway" ] && hosts+=("$gateway")
hosts+=("localhost" "127.0.0.1")

# GET without curl: bash's /dev/tcp plus a hand-rolled request, in a subshell so a refused
# connection cannot trip set -e.
probe() {
	local host="$1" port="$2" path="$3" line
	(
		exec 3<>"/dev/tcp/$host/$port" || exit 1
		printf 'GET %s HTTP/1.0\r\nHost: %s\r\n\r\n' "$path" "$host" >&3 || exit 1
		IFS= read -r -t 10 line <&3 || exit 1
		[[ "$line" == *" 200"* ]]
	) 2>/dev/null
}

# The proxy listener first. The image creates the settings file, database and admin prompt on
# first run, so allow a generous window.
# A C-style for (( )) is arithmetic context, so it cannot carry a [ -z ] test; the loop condition
# has to be spelled in shell form.
base=''
attempt=1
while [ "$attempt" -le 45 ] && [ -z "$base" ]; do
	if ! "$CONTAINER_CLI" inspect -f '{{.State.Running}}' "$container" 2>/dev/null | grep -q true; then
		fail "container exited during startup"
	fi
	for host in "${hosts[@]}"; do
		if probe "$host" "$PROXY_PORT" /api/version; then base="$host"; break; fi
	done
	[ -z "$base" ] && sleep 2
	attempt=$((attempt + 1))
done

# If nothing outside answered, find out whether the app itself is serving before blaming it. The
# published port is created on the host engine, so an agent that cannot route back to its own
# published ports would fail here with a perfectly healthy container. The image ships curl, so
# asking from inside needs no extra tooling.
if [ -z "$base" ]; then
	echo "no external host answered; probing from inside the container to tell agent networking apart from a broken image" >&2
	if "$CONTAINER_CLI" exec "$container" curl -fsS http://127.0.0.1:11434/api/version >/dev/null 2>&1; then
		echo "  the app IS serving inside the container; the published port is unreachable from this agent" >&2
		echo "  continuing, but set SMOKE_BASE_URL on this agent to actually exercise the mapped port" >&2
		base='container'
	else
		fail "proxy never answered /api/version (tried: ${hosts[*]}, and in-container curl also failed)"
	fi
else
	echo "  proxy answered /api/version via ${base}:${PROXY_PORT}"
fi

# The dashboard is a second, separate listener. A container that brought up only the proxy would
# pass the check above and leave an unreachable management UI, so probe it explicitly.
if [ "$base" = 'container' ]; then
	"$CONTAINER_CLI" exec "$container" curl -fsS http://127.0.0.1:11435/api/auth/status >/dev/null 2>&1 \
		|| fail "dashboard did not answer /api/auth/status from inside the container"
	echo "  dashboard answered /api/auth/status (in-container)"
elif probe "$base" "$DASHBOARD_PORT" /api/auth/status; then
	echo "  dashboard answered /api/auth/status via ${base}:${DASHBOARD_PORT}"
else
	fail "dashboard did not answer /api/auth/status on ${base}:${DASHBOARD_PORT}"
fi

# The data-root seam is the whole persistence model, so check it inside the container against the
# named volume rather than trusting a startup log line.
"$CONTAINER_CLI" exec "$container" test -f /data/settings.jsonc \
	|| fail "settings.jsonc was not written into the mounted volume"
echo "  settings.jsonc landed in the volume"

# Serilog writes to the volume, not stdout, so podman logs will not contain these lines.
seeded="$("$CONTAINER_CLI" exec "$container" sh -c "grep -hc 'Seeded module' /data/logs/startup-*.log 2>/dev/null | awk '{s+=\$1} END {print s+0}'" || echo 0)"
echo "  modules seeded: $seeded (BUNDLE_MODULES=${BUNDLE_MODULES:-none})"
case "${BUNDLE_MODULES:-none}" in
	""|none)
		# The image was told to carry no modules, so seeding nothing is the pass condition -- and
		# seeding something would mean the build arg was ignored, which is worth failing on.
		[ "$seeded" -eq 0 ] || fail "BUNDLE_MODULES=none but $seeded modules were seeded"
		echo "  no modules expected, none seeded"
		;;
	*)
		[ "$seeded" -ge 1 ] || fail "no baked modules were seeded (BUNDLE_MODULES=${BUNDLE_MODULES})"
		;;
esac

# SIGTERM must reach the app as PID 1 and drain. A non-zero exit means the entrypoint lost its
# exec, and every redeploy would become a SIGKILL after the grace period.
echo "checking graceful shutdown..."
"$CONTAINER_CLI" stop -t 30 "$container" >/dev/null
exit_code="$("$CONTAINER_CLI" inspect -f '{{.State.ExitCode}}' "$container" 2>/dev/null || echo '?')"
[ "$exit_code" = "0" ] || fail "container exited $exit_code after SIGTERM (expected 0)"
echo "  clean shutdown (exit 0)"

echo "SMOKE PASS"