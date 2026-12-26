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
# The agent mounts a global packages folder shared by every container on the host, and that is
# where a new package version lands first. Two distinct things go wrong there:
#
#   * Concurrent restores extract the same id/version into the same folder and leave a
#     half-written entry behind. From then on *every* build dies in NuGet.targets with
#     "Could not find file '<cache>/<id>/<version>/<random>'".
#   * A truncated .nupkg in the http cache replays the identical failure however often the
#     extracted folder is deleted -- each retry just produces a new random temp name. That is
#     what a heavyweight package hits: Microsoft.Playwright unpacks to ~900 MB across 144
#     files, so it has by far the widest window. Deleting the entry alone never recovered it.
#
# A failed restore therefore escalates instead of repeating itself: drop the entry the error
# named, then re-download past the http cache, then abandon the shared volume for a cache on
# the agent's own disk. Restores are also serialised with flock, so the race that produces the
# broken entry in the first place cannot happen between containers on the same host.
CACHE_ROOT="${NUGET_PACKAGES:-$HOME/.nuget/packages}"
ISOLATED_ROOT="${HOME}/.nuget/packages-ci"
RESTORE_CACHE_ROOT=""	# set by restore() when it had to abandon the shared cache

# usage: restore_attempt <cache-root> <bypass-http-cache:0|1> <project> [restore args...]
restore_attempt() {
	local root="$1" nocache="$2"; shift 2
	mkdir -p "$root"
	if [ "$nocache" = "1" ]; then
		set -- "$@" --no-cache
	fi
	if command -v flock >/dev/null 2>&1; then
		(
			export NUGET_PACKAGES="$root"
			# A half-hour wait covers a cold download of the largest package; past that the
			# holder is wedged and this build is better off escalating to its own cache.
			if : 9>"$root/.restore.lock" 2>/dev/null && flock -w 1800 9; then
				exec dotnet restore "$@"
			fi
			exit 1
		) 2>&1
	else
		(
			export NUGET_PACKAGES="$root"
			exec dotnet restore "$@"
		) 2>&1
	fi
}

# The "<id>/<version>" folders a failed restore pointed at, never the cache root itself.
suspect_entries() {
	printf '%s\n' "$1" \
		| grep -oE "${2}/[^ '\"]+" \
		| sed -E 's/[.,]+$//; s#/[^/]+$##' \
		| sort -u || true
}

drop_entries() {
	local dir
	while IFS= read -r dir; do
		if [ -n "$dir" ] && [ "$dir" != "$CACHE_ROOT" ] && [ "$dir" != "$ISOLATED_ROOT" ]; then
			echo "dropping $dir" >&2
			rm -rf -- "$dir"
		fi
	done <<< "$1"
}

restore() {
	local project="$1"; shift
	local name attempt root nocache output suspect
	name="$(basename "$project" .csproj)"
	RESTORE_CACHE_ROOT=""

	for attempt in 1 2 3 4; do
		root="$CACHE_ROOT"
		nocache=0
		if [ "$attempt" -ge 3 ]; then nocache=1; fi
		if [ "$attempt" -ge 4 ]; then root="$ISOLATED_ROOT"; fi

		if output="$(restore_attempt "$root" "$nocache" "$project" "$@")"; then
			printf '%s\n' "$output"
			if [ "$root" != "$CACHE_ROOT" ]; then
				RESTORE_CACHE_ROOT="$root"
				echo "Restored $name from the isolated cache at $root; the shared cache at $CACHE_ROOT is suspect." >&2
			fi
			return 0
		fi
		printf '%s\n' "$output" >&2

		suspect="$(suspect_entries "$output" "$root")"
		{
			echo "Restore of $name failed (attempt $attempt, cache $root)." >&2
			echo "--- diagnostics ---"
			df -h "$root" . 2>&1 || true
			if [ -n "$suspect" ]; then
				printf 'suspect entries:\n%s\n' "$suspect"
			fi
		} >&2

		# Nothing in the cache was named, so this is a real restore error (bad feed, bad
		# package version, offline agent) and no amount of cache surgery will fix it.
		if [ -z "$suspect" ]; then
			break
		fi
		drop_entries "$suspect"
	done

	echo "Restore of $name failed after 4 attempts." >&2
	return 1
}

# A restore that fell back to the isolated cache wrote absolute package paths into that
# project's assets file, so only its own build may see that cache root.
build_project() {
	local project="$1"; shift
	restore "$project" "$@"
	if [ -n "$RESTORE_CACHE_ROOT" ]; then
		NUGET_PACKAGES="$RESTORE_CACHE_ROOT" dotnet build "$project" -c "$CONFIGURATION" --no-restore "$@"
	else
		dotnet build "$project" -c "$CONFIGURATION" --no-restore "$@"
	fi
}

echo "Building headless host ($CONFIGURATION)..."
build_project "src/Kaeo LLM Proxy Headless/Kaeo LLM Proxy Headless.csproj"

for module in \
	"src/Kaeo LLM Proxy Module Chat Interface/Kaeo LLM Proxy Module Chat Interface.csproj" \
	"src/Kaeo LLM Proxy Module Code Vector Store/Kaeo LLM Proxy Module Code Vector Store.csproj" \
	"src/Kaeo LLM Proxy Module SSH/Kaeo LLM Proxy Module SSH.csproj" \
	"src/Kaeo LLM Proxy Module TeamCity/Kaeo LLM Proxy Module TeamCity.csproj" \
	"src/Kaeo LLM Proxy Module Web Browsing/Kaeo LLM Proxy Module Web Browsing.csproj" \
	"src/Kaeo LLM Proxy Module Web Search/Kaeo LLM Proxy Module Web Search.csproj"
do
	echo "Building $(basename "$module" .csproj) (net11.0)..."
	build_project "$module" -p:TargetFrameworks=net11.0
done

echo "Linux build complete."