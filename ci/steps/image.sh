#!/usr/bin/env bash
# TeamCity step: build the container image.
#
# Runs on a containerized Linux agent whose engine lives on the host, so the CLI here is only a
# client. Prefer podman and fall back to the docker CLI, which agents point at the host's podman
# socket through DOCKER_HOST. The docker CLI defaults to BuildKit, which podman's compatibility
# API does not serve, so BuildKit is turned off explicitly.
set -euo pipefail
cd "$(dirname "$0")/../.."

CONTAINER_CLI="$(command -v podman || command -v docker || true)"
if [ -z "$CONTAINER_CLI" ]; then
	echo "neither podman nor docker CLI found on PATH" >&2
	exit 1
fi
export DOCKER_BUILDKIT=0
echo "using container cli: $CONTAINER_CLI"

# Full registry path, e.g. git.kaeo.us/robnchad/kaeo-llm-proxy. Overridable so the same step can
# build a throwaway tag locally.
IMAGE="${IMAGE:-kaeo-llm-proxy}"

# The fourth version field has to be a plain integer: Directory.Build.props rejects anything else
# and silently falls back to days-since-epoch. TeamCity's BUILD_NUMBER is the *build number*
# (already "1.0.0.N"), so the counter is what belongs here.
BUILD_NUM="${KAEO_BUILD_NUMBER:-${BUILD_COUNTER:-}}"
if [ -n "$BUILD_NUM" ] && printf '%s' "$BUILD_NUM" | grep -Eq '^[0-9]+$'; then
	VERSION="${VERSION:-1.0.0.${BUILD_NUM}}"
else
	VERSION="${VERSION:-dev}"
	BUILD_NUM=""
fi
COMMIT="$(git rev-parse HEAD 2>/dev/null || echo unknown)"
STAMP="$(date -u +%Y-%m-%dT%H:%M:%SZ)"

# --format docker is podman-only: podman's default OCI format silently drops the image
# HEALTHCHECK. The docker CLI has no such flag, and its native format keeps it anyway.
format_args=()
if [ "$(basename "$CONTAINER_CLI")" = "podman" ]; then
	format_args=(--format docker)
fi

# Which modules the image carries. Empty means "whatever the Dockerfile defaults to" (all), so
# this only has to be set to slim an image down or to ship a subset.
BUNDLE_MODULES="${BUNDLE_MODULES:-all}"

echo "building ${IMAGE}:${VERSION} (BUNDLE_MODULES=${BUNDLE_MODULES})"
"$CONTAINER_CLI" build \
	"${format_args[@]}" \
	--build-arg BUNDLE_MODULES="$BUNDLE_MODULES" \
	${BUILD_NUM:+--build-arg KAEO_BUILD_NUMBER="$BUILD_NUM"} \
	--build-arg BUILD_TIMESTAMP="$STAMP" \
	--build-arg IMAGE_VERSION="$VERSION" \
	--build-arg GIT_COMMIT="$COMMIT" \
	-t "${IMAGE}:${VERSION}" \
	-t "${IMAGE}:current" \
	.

"$CONTAINER_CLI" images "${IMAGE%%/*}" 2>/dev/null || true

# Hand the resolved names to the later steps. Written to the checkout, which TeamCity wipes on the
# next build, so no stale tag can leak between runs.
{
	echo "IMAGE=${IMAGE}"
	echo "VERSION=${VERSION}"
	echo "CONTAINER_CLI=${CONTAINER_CLI}"
} > ci/.image-env
echo "##teamcity[buildNumber '${VERSION}']"