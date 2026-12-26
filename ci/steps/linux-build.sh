#!/usr/bin/env bash
# CI step: build the cross-platform surface on Linux.
#
# The headless host (net11.0) pulls in Core, Infrastructure, Services, and Web.
# The modules multi-target net11.0 + net11.0-windows; only the portable flavor
# builds on Linux (the Windows flavor carries WinForms UI). -f net11.0 alone is
# not enough: it restricts the build but restore still evaluates the Windows
# flavor, which fails on Linux with NETSDK1100 — so TargetFrameworks is
# overridden instead, keeping restore and build on the portable flavor only.
# The tray app, tests, and VS extension are Windows-only and are not part of
# this build.
set -euo pipefail

cd "$(dirname "$0")/../.."

CONFIGURATION="${1:-Release}"

# Restore is explicit (and the builds below pass --no-restore) so failures can be repaired.
# The agent mounts a global packages folder shared by every container on the host, which is
# where a new package version lands first: concurrent restores extracting the same id/version
# leave a half-written entry behind, and from then on *every* build dies in NuGet.targets with
# "Could not find file '<cache>/<id>/<version>/<random>'" until someone deletes that folder by
# hand. A failed restore therefore drops the package versions the error named and retries.
CACHE_ROOT="${NUGET_PACKAGES:-$HOME/.nuget/packages}"

restore() {
	local project="$1"; shift
	local name attempt output suspect dir
	name="$(basename "$project" .csproj)"

	for attempt in 1 2 3; do
		if output="$(dotnet restore "$project" "$@" 2>&1)"; then
			printf '%s\n' "$output"
			return 0
		fi
		printf '%s\n' "$output" >&2

		# Keep only the "<id>/<version>" folders the error text pointed at, never the root.
		suspect="$(printf '%s\n' "$output" \
			| grep -oE "${CACHE_ROOT}/[^ '\"]+" \
			| sed -E 's/[.,]+$//; s#/[^/]+$##' \
			| sort -u || true)"
		if [ -z "$suspect" ]; then
			break
		fi

		echo "Clearing suspect entries under $CACHE_ROOT and retrying $name restore..." >&2
		while IFS= read -r dir; do
			if [ -n "$dir" ] && [ "$dir" != "$CACHE_ROOT" ]; then
				rm -rf -- "$dir"
			fi
		done <<< "$suspect"
	done

	echo "Restore of $name failed." >&2
	return 1
}

echo "Building headless host ($CONFIGURATION)..."
restore "src/Kaeo LLM Proxy Headless/Kaeo LLM Proxy Headless.csproj"
dotnet build "src/Kaeo LLM Proxy Headless/Kaeo LLM Proxy Headless.csproj" -c "$CONFIGURATION" --no-restore

for module in \
	"src/Kaeo LLM Proxy Module Chat Interface/Kaeo LLM Proxy Module Chat Interface.csproj" \
	"src/Kaeo LLM Proxy Module Code Vector Store/Kaeo LLM Proxy Module Code Vector Store.csproj" \
	"src/Kaeo LLM Proxy Module SSH/Kaeo LLM Proxy Module SSH.csproj" \
	"src/Kaeo LLM Proxy Module TeamCity/Kaeo LLM Proxy Module TeamCity.csproj" \
	"src/Kaeo LLM Proxy Module Web Browsing/Kaeo LLM Proxy Module Web Browsing.csproj" \
	"src/Kaeo LLM Proxy Module Web Search/Kaeo LLM Proxy Module Web Search.csproj"
do
	echo "Building $(basename "$module" .csproj) (net11.0)..."
	restore "$module" -p:TargetFrameworks=net11.0
	dotnet build "$module" -c "$CONFIGURATION" -p:TargetFrameworks=net11.0 --no-restore
done

echo "Linux build complete."