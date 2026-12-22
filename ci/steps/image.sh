#!/usr/bin/env bash
# CI step: build the container image on a Linux agent.
#
# Runs under podman (rootless is fine) or docker, whichever the agent provides. The agent needs
# a working container engine and nothing else: the SDK lives inside the build stage, so the host
# does not need .NET installed.
#
# The image is built but not pushed here. Pushing is a separate step so a failed smoke test never
# leaves a half-trusted tag in the registry.
set -euo pipefail

cd "$(dirname "$0")/../.."

IMAGE_NAME="${IMAGE:-kaeo-llm-proxy}"
REGISTRY="${REGISTRY:-}"
BUILD_NUMBER="${BUILD_NUMBER:-}"
VERSION="${VERSION:-}"

if [ -z "$VERSION" ]; then
	if [ -n "$BUILD_NUMBER" ]; then
		VERSION="1.0.0.${BUILD_NUMBER}"
	else
		VERSION="dev"
	fi
fi

ENGINE=""
for candidate in podman docker; do
	if command -v "$candidate" >/dev/null 2>&1 && "$candidate" info >/dev/null 2>&1; then
		ENGINE="$candidate"
		break
	fi
done
if [ -z "$ENGINE" ]; then
	echo "No usable container engine found (looked for podman, docker)." >&2
	echo "The Linux agent needs one; see ci/agent/README.md." >&2
	exit 1
fi
echo "Using container engine: $ENGINE"

# Both names are written so the smoke step can find the image by either.
LOCAL_TAG="kaeo-llm-proxy:${VERSION}"
COMMIT="$(git rev-parse HEAD 2>/dev/null || echo unknown)"

# --format docker: podman defaults to OCI, which silently drops the image HEALTHCHECK.
"$ENGINE" build \
	--format docker \
	--build-arg KAEO_BUILD_NUMBER="${BUILD_NUMBER:-}" \
	--build-arg BUILD_TIMESTAMP="$(date -u +%Y-%m-%dT%H:%M:%SZ)" \
	--build-arg IMAGE_VERSION="$VERSION" \
	--build-arg GIT_COMMIT="$COMMIT" \
	-t "$LOCAL_TAG" \
	-t "kaeo-llm-proxy:current" \
	.

echo
"$ENGINE" images kaeo-llm-proxy
echo "Built $LOCAL_TAG"

# Hand the tag to the next steps through TeamCity's build-system message channel when present.
echo "##teamcity[buildNumber '${VERSION}']"
echo "IMAGE_TAG=$LOCAL_TAG" > ci/.image-tag
echo "IMAGE_VERSION=$VERSION" >> ci/.image-tag
echo "ENGINE=$ENGINE" >> ci/.image-tag
