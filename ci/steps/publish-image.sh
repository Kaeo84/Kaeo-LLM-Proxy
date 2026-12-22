#!/usr/bin/env bash
# TeamCity step: push the image to the Gitea container registry.
#
# Runs only after the smoke test passes, so an unverified build never lands in the registry.
# There is deliberately no deploy step: nothing here restarts a running container, because pulling
# and restarting stays a deliberate act on the host.
set -euo pipefail
cd "$(dirname "$0")/../.."

# shellcheck disable=SC1091
[ -f ci/.image-env ] && . ./ci/.image-env
IMAGE="${IMAGE:-}"
VERSION="${VERSION:-}"

CONTAINER_CLI="${CONTAINER_CLI:-$(command -v podman || command -v docker || true)}"
if [ -z "$CONTAINER_CLI" ]; then
	echo "neither podman nor docker CLI found on PATH" >&2
	exit 1
fi

if [ -z "$IMAGE" ] || [ -z "$VERSION" ]; then
	echo "IMAGE and VERSION must be resolved (did the image step run?)" >&2
	exit 1
fi
# Only the first path segment can be a registry host, and what marks it as one is a dot or a
# port. Without that, a bare owner/name is a Docker Hub tag and pushing it would publish the
# image somewhere nobody intended.
REGISTRY_HOST="${IMAGE%%/*}"
case "$REGISTRY_HOST" in
	*.*) : ;;
	*:*) : ;;
	*) echo "IMAGE='$IMAGE' has no registry host (first segment '$REGISTRY_HOST' has no dot or port); refusing to push" >&2; exit 1 ;;
esac
if [ -z "${REGISTRY_USER:-}" ] || [ -z "${REGISTRY_TOKEN:-}" ]; then
	echo "REGISTRY_USER and REGISTRY_TOKEN must be set (TeamCity parameters)." >&2
	echo "Create a Gitea token with the package (write) scope." >&2
	exit 1
fi

# The docker CLI writes whatever it is given into a config file, and on these agents that file is
# /root/.docker/config.json, which outlives the build. Pointing it at a scratch directory keeps an
# admin token off a shared agent even if the logout below is somehow skipped.
if [ "$(basename "$CONTAINER_CLI")" = "docker" ]; then
	DOCKER_CONFIG_DIR="$(mktemp -d)"
	export DOCKER_CONFIG="$DOCKER_CONFIG_DIR"
fi

# Logout on every exit path, not just the happy one. Without the trap a failed push leaves the
# token sitting in the config file.
cleanup() {
	"$CONTAINER_CLI" logout "$REGISTRY_HOST" >/dev/null 2>&1 || true
	[ -n "${DOCKER_CONFIG_DIR:-}" ] && rm -rf "$DOCKER_CONFIG_DIR"
	return 0
}
trap cleanup EXIT

echo "logging in to ${REGISTRY_HOST}..."
# Token on stdin only. On the command line it would be visible in the agent's process list and in
# the step log.
printf '%s' "$REGISTRY_TOKEN" | "$CONTAINER_CLI" login -u "$REGISTRY_USER" --password-stdin "$REGISTRY_HOST"

echo "pushing ${IMAGE}:${VERSION}..."
"$CONTAINER_CLI" push "${IMAGE}:${VERSION}"

# :latest is applied here rather than at build time, so it can only ever move to an image that
# actually passed the smoke test and is being published. The build step tags :current, which is
# what the smoke step consumes; nothing tags :latest for it to push blindly.
"$CONTAINER_CLI" tag "${IMAGE}:${VERSION}" "${IMAGE}:latest"
echo "pushing ${IMAGE}:latest..."
"$CONTAINER_CLI" push "${IMAGE}:latest"

echo
echo "published:"
echo "  ${IMAGE}:${VERSION}"
echo "  ${IMAGE}:latest"
echo
echo "nothing was deployed. On the host:"
echo "  podman pull ${IMAGE}:${VERSION}"