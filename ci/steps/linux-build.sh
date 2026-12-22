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

echo "Building headless host ($CONFIGURATION)..."
dotnet build "src/Kaeo LLM Proxy Headless/Kaeo LLM Proxy Headless.csproj" -c "$CONFIGURATION"

for module in \
	"src/Kaeo LLM Proxy Module Chat Interface/Kaeo LLM Proxy Module Chat Interface.csproj" \
	"src/Kaeo LLM Proxy Module Code Vector Store/Kaeo LLM Proxy Module Code Vector Store.csproj" \
	"src/Kaeo LLM Proxy Module SSH/Kaeo LLM Proxy Module SSH.csproj" \
	"src/Kaeo LLM Proxy Module Web Search/Kaeo LLM Proxy Module Web Search.csproj"
do
	echo "Building $(basename "$module" .csproj) (net11.0)..."
	dotnet build "$module" -c "$CONFIGURATION" -p:TargetFrameworks=net11.0
done

echo "Linux build complete."