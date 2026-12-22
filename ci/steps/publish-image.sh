#!/usr/bin/env bash
# CI step: push the image to the Gitea container registry on git.kaeo.us.
#
# Runs only after the smoke test passes, so an unverified build never lands in the registry.
#
# There is deliberately no deploy step. Nothing here restarts a running container: pulling and
# restarting stays a deliberate, manual act on the host.
set -euo pipefail

cd "$(dirname "$0")/../.."

# shellcheck disable=SC1091
[ -f ci/.image-tag ] && . ./ci/.image-tag
IMAGE_TAG="${IMAGE_TAG:-kaeo-llm-proxy:current}"
IMAGE_VERSION="${IMAGE_VERSION:-dev}"
ENGINE="${ENGINE:-}"

REGISTRY="${REGISTRY:-git.kaeo.us}"
IMAGE="${IMAGE:-robnchad/kaeo-llm-proxy}"
REGISTRY_USER="${REGISTRY_USER:-}"
REGISTRY_TOKEN="${REGISTRY_TOKEN:-}"

if [ -z "$REGISTRY_USER" ] || [ -z "$REGISTRY_TOKEN" ]; then
	echo "REGISTRY_USER and REGISTRY_TOKEN must be set (TeamCity password parameters)." >&2
	echo "Create a Gitea token with write_package_upload scope for the robot user." >&2
	exit 1
fi

if [ -z "$ENGINE" ]; then
	for candidate in podman docker; do
		if command -v "$candidate" >/dev/null 2>&1 && "$candidate" info >/dev/null 2>&1; then
			ENGINE="$candidate"
			break
		fi
	done
fi
if [ -z "$ENGINE" ]; then echo "No usable container engine found." >&2; exit 1; fi

REMOTE="${REGISTRY}/${IMAGE}"
echo "Logging in to ${REGISTRY}..."
# Password on stdin only: never on the command line, where it would show in the process list.
printf '%s' "$REGISTRY_TOKEN" | "$ENGINE" login -u "$REGISTRY_USER" --password-stdin "$REGISTRY"

"$ENGINE" tag "$IMAGE_TAG" "${REMOTE}:${IMAGE_VERSION}"
"$ENGINE" tag "$IMAGE_TAG" "${REMOTE}:latest"

echo "Pushing ${REMOTE}:${IMAGE_VERSION}..."
"$ENGINE" push "$IMAGE_TAG" "docker://${REMOTE}:${IMAGE_VERSION}"

echo "Pushing ${REMOTE}:latest..."
"$ENGINE" push "$IMAGE_TAG" "docker://${REMOTE}:latest"

echo
echo "Published:"
echo "  ${REMOTE}:${IMAGE_VERSION}"
echo "  ${REMOTE}:latest"
echo
echo "Deploy manually on the host:"
echo "  podman pull ${REMOTE}:${IMAGE_VERSION}"
echo "  podman-compose -f compose.yml up -d   # or your usual restart"
