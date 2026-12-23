# CI step: publish distributable outputs (tray app, headless host).
# The tray app and headless host both reference the Web dashboard project,
# so their publish outputs already contain it.
#
# The Windows distributables are published self-contained (win-x64) to match
# the Visual Studio FolderProfile, so they carry the .NET runtime and run on a
# machine without the runtime installed. The Linux headless tarball stays
# framework-dependent (see docs/TEAMCITY-CI.md).
param(
	[string]$BuildNumber,
	[string]$Configuration = 'Release',
	[string]$Runtime = 'win-x64'
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')
Set-Location $RepoRoot

$msbArgs = Get-KaeoVersionArgs -BuildNumber $BuildNumber
$publishRoot = Join-Path $RepoRoot 'artifacts\publish'

# A self-contained publish must never land in a folder that still holds a
# previous runtime. The publish copy is incremental: it skips a file whose
# destination is newer than the source, and runtime-pack files carry their
# package timestamp. So an old coreclr.dll / System.Runtime.dll survives a
# publish of a newer framework, and the output ships as a new-framework app
# hosted by the old runtime (FileNotFoundException on System.Runtime at
# startup). The agent's checkout persists between builds and artifacts/ is
# git-ignored, so wipe the output root every run.
if (Test-Path $publishRoot) {
	Write-Host "Cleaning stale publish output: $publishRoot"
	Remove-Item $publishRoot -Recurse -Force
}

$projects = @(
	@{ Path = 'src\Kaeo LLM Proxy\Kaeo LLM Proxy.csproj';                  Out = 'tray' },
	@{ Path = 'src\Kaeo LLM Proxy Headless\Kaeo LLM Proxy Headless.csproj'; Out = 'headless' }
)

foreach ($p in $projects) {
	$out = Join-Path $publishRoot $p.Out
	Write-Host "Publishing $($p.Path) -> $out"
	dotnet publish $p.Path -c $Configuration -r $Runtime --self-contained true @msbArgs -o $out
	if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

# The headless host is the cross-platform entry point, so the CI output also
# carries a Linux distributable. A framework-dependent net11.0 app publishes
# for linux-x64 from a Windows agent (the SDK pulls the linux runtime packs
# from NuGet), and the output is what a Linux publish would produce.
$linuxOut = Join-Path $publishRoot 'headless-linux-x64'
Write-Host "Publishing src\Kaeo LLM Proxy Headless\Kaeo LLM Proxy Headless.csproj -> $linuxOut (linux-x64)"
dotnet publish 'src\Kaeo LLM Proxy Headless\Kaeo LLM Proxy Headless.csproj' -c $Configuration -r linux-x64 --self-contained false @msbArgs -o $linuxOut
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }