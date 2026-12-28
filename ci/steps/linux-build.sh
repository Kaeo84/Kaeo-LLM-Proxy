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

# ---------------------------------------------------------------------------
# Version stamping.
#
# Directory.Build.props derives the fourth version field and accepts only a plain integer;
# anything else is ignored and it falls back to days-since-2024-01-01. That fallback is what
# these builds were producing, for two separate reasons:
#
#   * TeamCity exports BUILD_NUMBER as the *resolved build number* ("1.0.0.82"), which is not
#     a plain integer, so the env var the props file reads is always rejected here.
#   * Nothing passed the counter explicitly, the way ci/steps/build.ps1 and image.sh do.
#
# The consequence for modules is worse than an odd-looking number. A module compiles
# Core/Infrastructure through its own ProjectReference, so an unstamped module ends up
# requesting "Kaeo LLM Proxy Core, Version=1.0.0.1090" while the deployed host carries
# 1.0.0.62. ModuleAssemblyLoadContext.Load treats the older host copy as a downgrade, refuses
# to unify with it, and loads the module's own Core -- a second IKaeoModule type identity the
# host's IsAssignableFrom check then rejects. Every assembly built from one revision has to
# agree on the version, which is what this block arranges.
#
# KAEO_BUILD_NUMBER is set by the TeamCity step from %build.counter%, on the host and module
# configurations alike. BUILD_COUNTER is the
# fallback for a configuration that exports it. A local run supplies neither and keeps the
# date-derived number, so nothing about building in Visual Studio changes.
# ---------------------------------------------------------------------------
KAEO_BUILD_NUMBER="${KAEO_BUILD_NUMBER:-${BUILD_COUNTER:-}}"
BUILD_STAMP="${KAEO_BUILD_TIMESTAMP:-}"
VERSION_ARGS=()
if printf '%s' "$KAEO_BUILD_NUMBER" | grep -Eq '^[0-9]+$'; then
	VERSION_ARGS+=("-p:KaeoBuildNumber=$KAEO_BUILD_NUMBER")
	# KaeoBuildTimestamp is what makes Directory.Build.props emit the BuildNumber assembly
	# metadata at all, so stamping the number without it would still leave the dashboard's
	# build card blank. Only set for CI: an always-changing property invalidates the generated
	# AssemblyInfo, which is exactly why the props file leaves it alone for local builds.
	if [ -z "$BUILD_STAMP" ]; then
		BUILD_STAMP="$(date -u '+%Y-%m-%d %H:%M:%S UTC')"
	fi
fi
if [ -n "$BUILD_STAMP" ]; then
	VERSION_ARGS+=("-p:KaeoBuildTimestamp=$BUILD_STAMP")
fi
if [ "${#VERSION_ARGS[@]}" -gt 0 ]; then
	echo "stamping assemblies: ${VERSION_ARGS[*]}"
else
	echo "no plain-integer build number (KAEO_BUILD_NUMBER='${KAEO_BUILD_NUMBER:-unset}'); the revision falls back to days-since-2024-01-01."
fi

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
# named, then re-download past the http cache, then abandon the shared volume for a private
# cache. Restores are also serialised with flock where it can be taken quickly, which narrows
# the race that produces the broken entry -- but the wait is deliberately short, so it is a
# narrowing and not a guarantee, and the escalation ladder is what actually recovers.
CACHE_ROOT="${NUGET_PACKAGES:-$HOME/.nuget/packages}"
# The last-resort cache has to sit on a *different* filesystem from the shared one. $HOME is the
# wrong fallback: on these agents it resolves onto the work volume, which runs at 92% full and
# cannot hold Playwright's ~900 MB unpack. /tmp is the container's own overlay, independent of
# both the shared cache and the work volume.
ISOLATED_ROOT="${KAEO_NUGET_ISOLATED_CACHE:-${TMPDIR:-/tmp}/kaeo-nuget-cache}"
RESTORE_CACHE_ROOT=""	# set by restore() when it had to abandon the shared cache
# How long a restore waits for the shared cache before giving up on it. Three minutes is longer
# than a warm restore takes and shorter than it takes a human to notice the build is stuck.
# It cannot be generous: a lock held by a process nobody can see -- a build stopped from the
# TeamCity UI, or a worker node that outlived the restore that spawned it -- would otherwise
# stall every later build for as long as the wait. Past the wait the restore runs unlocked and
# the escalation ladder below absorbs any half-written entry that results.
LOCK_WAIT="${KAEO_RESTORE_LOCK_WAIT:-180}"
# Where the current restore's output is mirrored so it can be re-read for cache repair after it
# has already been shown. See restore_attempt.
RESTORE_LOG="$(mktemp 2>/dev/null || echo "${TMPDIR:-/tmp}/kaeo-restore-$$.log")"
trap 'rm -f -- "$RESTORE_LOG"' EXIT

# Serialises restores against the other containers sharing this cache.
#
# Best-effort on purpose: a cache without a lock is still a usable cache, whereas a lock that
# cannot be opened must never take the build down. The descriptor has to be opened with `exec`
# in the shell that will run flock -- the shorter-looking `: 9>file && flock 9` opens fd 9 only
# for the duration of the no-op, so flock always saw a closed descriptor and died with
# "flock: 9: Bad file descriptor", which failed every single restore in a build.
lock_restore() {
	local lock="$1/.kaeo-restore.lock"
	command -v flock >/dev/null 2>&1 || return 0
	touch "$lock" 2>/dev/null || return 0
	exec 9>"$lock" || return 0
	# Try without blocking first so the common case stays silent. Announcing the wait matters:
	# a build queued behind another one used to produce no output at all for minutes on end,
	# which was indistinguishable from a hang.
	if flock -n 9; then
		return 0
	fi
	echo "waiting up to ${LOCK_WAIT}s for the shared NuGet cache (another build holds it)..." >&2
	if ! flock -w "$LOCK_WAIT" 9; then
		echo "warning: shared NuGet cache still busy after ${LOCK_WAIT}s; restoring unlocked." >&2
	fi
	return 0
}

# usage: restore_attempt <cache-root> <bypass-http-cache:0|1> <project> [restore args...]
restore_attempt() {
	local root="$1" nocache="$2"; shift 2
	mkdir -p "$root"
	if [ "$nocache" = "1" ]; then
		set -- "$@" --no-cache
	fi
	# tee, not command substitution: the output has to reach the build log *while* the restore
	# runs. Buffering it to replay on failure is what made a lock-blocked restore silent.
	# pipefail keeps dotnet's exit status even though tee always succeeds.
	(
		export NUGET_PACKAGES="$root"
		lock_restore "$root"
		# 9>&- closes the lock descriptor for dotnet and everything it spawns. Without it the
		# fd is inherited by the persistent MSBuild worker nodes a node-reuse restore leaves
		# running for their ~15-minute lifetime, and they keep the flock held long after the
		# restore itself is done -- every later build on the host then pays the full LOCK_WAIT
		# (observed: one build per push ran ~10s, all the rest ~190s of pure lock timeout).
		# The subshell keeps the lock itself until dotnet exits, so restores stay serialised.
		dotnet restore "$@" 9>&-
	) 2>&1 | tee "$RESTORE_LOG"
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

		: > "$RESTORE_LOG"
		if restore_attempt "$root" "$nocache" "$project" "$@"; then
			if [ "$root" != "$CACHE_ROOT" ]; then
				RESTORE_CACHE_ROOT="$root"
				echo "Restored $name from the isolated cache at $root; the shared cache at $CACHE_ROOT is suspect." >&2
			fi
			return 0
		fi

		# Already streamed to the log by tee; re-read purely to work out what to repair.
		output="$(cat "$RESTORE_LOG")"
		suspect="$(suspect_entries "$output" "$root")"
		{
			echo "Restore of $name failed (attempt $attempt of 4, cache $root)." >&2
			# The tail is what distinguishes a cache problem from a tooling or disk problem; without
			# it a broken lock looked exactly like a genuine restore failure.
			echo "--- restore output (tail) ---"
			printf '%s\n' "$output" | tail -n 25
			echo "--- diagnostics ---"
			df -h "$root" . 2>&1 || true
			ls -l "$root/.kaeo-restore.lock" 2>&1 || true
			if [ -n "$suspect" ]; then
				printf 'suspect entries:\n%s\n' "$suspect"
			else
				echo "the error named no cache entry, so cache repair cannot help here." >&2
			fi
		} >&2

		# Nothing in the cache was named, so this is a real restore error (bad feed, bad
		# package version, offline agent) and no amount of cache surgery will fix it.
		if [ -z "$suspect" ]; then
			break
		fi
		drop_entries "$suspect"
	done

	echo "Restore of $name failed after $attempt attempt(s)." >&2
	return 1
}

# A restore that fell back to the isolated cache wrote absolute package paths into that
# project's assets file, so only its own build may see that cache root.
#
# The restore status is checked explicitly rather than left to errexit: build_project is called
# as the operand of an `if`, which disables errexit for the whole call tree, and a
# `dotnet build --no-restore` after a failed restore produces a confusing second failure (or,
# worse, silently builds against stale assets from a previous run).
build_project() {
	local project="$1"; shift
	# The version arguments go to restore as well as build so both evaluate the project with
	# the same properties; a mismatch would make restore write assets for a different version.
	restore "$project" ${VERSION_ARGS[@]+"${VERSION_ARGS[@]}"} "$@" || return 1
	if [ -n "$RESTORE_CACHE_ROOT" ]; then
		NUGET_PACKAGES="$RESTORE_CACHE_ROOT" dotnet build "$project" -c "$CONFIGURATION" --no-restore ${VERSION_ARGS[@]+"${VERSION_ARGS[@]}"} "$@"
	else
		dotnet build "$project" -c "$CONFIGURATION" --no-restore ${VERSION_ARGS[@]+"${VERSION_ARGS[@]}"} "$@"
	fi
}

# ---------------------------------------------------------------------------
# What to build.
#
# Every module is a separate build with its own restore, its own output and its own verdict. A
# module that fails is recorded and the loop carries on, so one broken module no longer hides
# whether the other five and the host are healthy. The host references none of the modules, so a
# module can never block it; the reverse is not true, and a host failure still stops the run.
#
# The selector is the second argument, or KAEO_BUILD_TARGET:
#   all      the host, then every module (default)
#   host     the headless host only
#   modules  every module, skipping the host
#   none     nothing (validates the selector wiring without compiling)
#   changed  only what this changeset actually touched -- see changed_files below
#   <text>   only modules whose path contains <text>, e.g. "Web Browsing"
# Pointing a dedicated TeamCity step at one module name is what gives a module its own build and
# its own red/green, without a separate script per module.
#
# Modules are discovered from the tree rather than listed here, so adding or removing a module
# project cannot leave this script silently out of sync. KAEO_MODULES overrides discovery with a
# newline-separated list of project paths.
# ---------------------------------------------------------------------------
SELECTOR="${2:-${KAEO_BUILD_TARGET:-all}}"

BUILD_HOST=0
WANT_MODULES=0
WANT_CHANGED=0
case "$SELECTOR" in
	all)     BUILD_HOST=1; WANT_MODULES=1 ;;
	host)    BUILD_HOST=1 ;;
	modules) WANT_MODULES=1 ;;
	none)    ;;
	changed) WANT_MODULES=1; WANT_CHANGED=1 ;;
	*)       WANT_MODULES=1 ;;
esac

discover_modules() {
	if [ -n "${KAEO_MODULES:-}" ]; then
		printf '%s\n' "$KAEO_MODULES"
	else
		find src -maxdepth 2 -type f -path '*/Kaeo LLM Proxy Module*/*.csproj' | sort
	fi
}

# ---------------------------------------------------------------------------
# Change-based selection ("changed").
#
# Lets one build configuration, or a fan of per-module configurations, skip work that a changeset
# provably cannot affect. TeamCity exports GIT_PREVIOUS_SUCCESSFUL_COMMIT and GIT_COMMIT, which is
# exactly the range we want; KAEO_CHANGED_FROM/TO override it for local runs and for GitHub Actions
# style environments.
#
# With no usable range -- the first build on a configuration, or a shallow checkout that does not
# contain the previous commit -- everything is treated as changed. Guessing "nothing changed" would
# silently skip a build that was needed, which is the one failure mode worth paying a slow build to
# avoid.
# ---------------------------------------------------------------------------
changed_files() {
	local from="${KAEO_CHANGED_FROM:-${GIT_PREVIOUS_SUCCESSFUL_COMMIT:-}}"
	local to="${KAEO_CHANGED_TO:-${GIT_COMMIT:-HEAD}}"
	if [ -n "$from" ] && git rev-parse --verify -q "${from}^{commit}" >/dev/null 2>&1; then
		git diff --name-only "$from" "${to:-HEAD}"
		return
	fi
	if [ "${KAEO_CHANGED_STRICT:-0}" = "1" ]; then
		echo "No usable change range (KAEO_CHANGED_FROM/GIT_PREVIOUS_SUCCESSFUL_COMMIT), and KAEO_CHANGED_STRICT is set." >&2
		return 1
	fi
	echo "No usable change range; treating every tracked file as changed." >&2
	git ls-files
}

# Anything shared: if it moves, every module has to be rebuilt because each one compiles against it.
SHARED_PREFIXES=(
	"src/Kaeo LLM Proxy Core/"
	"src/Kaeo LLM Proxy Infrastructure/"
	"src/Kaeo LLM Proxy Services/"
	"src/Kaeo LLM Proxy Web/"
	"src/Kaeo LLM Proxy Headless/"
	"ci/"
)
SHARED_EXACT=(
	"Dockerfile"
	"global.json"
	"src/ModuleBuild.targets"
)

under_shared() {
	local f="$1" prefix exact
	for prefix in "${SHARED_PREFIXES[@]}"; do
		case "$f" in "$prefix"*) return 0 ;; esac
	done
	for exact in "${SHARED_EXACT[@]}"; do
		[ "$f" = "$exact" ] && return 0
	done
	return 1
}

MODULES=()
if [ "$WANT_MODULES" = "1" ]; then
	if [ "$WANT_CHANGED" = "1" ]; then
		CHANGED="$(changed_files)" || exit 1
		SHARED_HIT=0
		while IFS= read -r file; do
			[ -n "$file" ] || continue
			if under_shared "$file"; then SHARED_HIT=1; break; fi
		done <<< "$CHANGED"

		if [ "$SHARED_HIT" = "1" ]; then
			echo "Shared sources changed -> rebuilding the host and every module."
			BUILD_HOST=1
			while IFS= read -r project; do
				[ -n "$project" ] && MODULES+=("$project")
			done < <(discover_modules)
		else
			# Only module folders moved. Each module compiles Core/Infrastructure through its own
			# ProjectReference, so the host adds nothing here and is skipped.
			BUILD_HOST=0
			while IFS= read -r project; do
				[ -n "$project" ] || continue
				dir="${project%/*}/"
				hit=0
				while IFS= read -r file; do
					# Quoting the pattern makes the match literal, so spaces in the directory name
					# are data rather than syntax.
					case "$file" in "$dir"*) hit=1; break ;; esac
				done <<< "$CHANGED"
				[ "$hit" = "1" ] && MODULES+=("$project")
			done < <(discover_modules)
		fi
	else
		while IFS= read -r project; do
			[ -n "$project" ] || continue
			if [ "$SELECTOR" = "all" ] || [ "$SELECTOR" = "modules" ] || [[ "$project" == *"$SELECTOR"* ]]; then
				MODULES+=("$project")
			fi
		done < <(discover_modules)
	fi
fi

HOST_PROJECT="src/Kaeo LLM Proxy Headless/Kaeo LLM Proxy Headless.csproj"
FAILED=()

if [ "$BUILD_HOST" = "1" ]; then
	echo "Building headless host ($CONFIGURATION)..."
	if ! build_project "$HOST_PROJECT"; then
		echo "The headless host failed to build; every module depends on it, stopping." >&2
		exit 1
	fi
	echo "Headless host OK."
	echo
fi

for module in ${MODULES[@]+"${MODULES[@]}"}; do
	name="$(basename "$module" .csproj)"
	echo "Building module $name (net11.0)..."
	# The subshell scopes RESTORE_CACHE_ROOT, which restore() sets when it falls back to the
	# isolated cache. Leaking it into the next module would point that build at the wrong assets.
	if ( build_project "$module" -p:TargetFrameworks=net11.0 ); then
		echo "$name OK."
	else
		FAILED+=("$name")
		echo "$name FAILED." >&2
	fi
	echo
done

echo "=== Linux build summary ==="
if [ "${#FAILED[@]}" -gt 0 ]; then
	printf 'failed modules: %s\n' "${FAILED[*]}" >&2
	exit 1
fi
if [ "$WANT_MODULES" = "1" ] && [ "${#MODULES[@]}" -eq 0 ]; then
	# Under "changed" an empty set is the expected answer to a changeset that touched no module, so
	# it is a pass. Any other selector matching nothing is a typo worth failing on.
	if [ "$WANT_CHANGED" = "1" ]; then
		echo "no module was affected by this changeset."
	else
		echo "no module matched selector '$SELECTOR'." >&2
		exit 1
	fi
fi
echo "Linux build complete."
