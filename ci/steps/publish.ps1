# CI step: publish distributable outputs (tray app, headless host).
# The tray app and headless host both reference the Web dashboard project,
# so their publish outputs already contain it.
#
# The Windows distributables are published self-contained (win-x64) so they
# carry the .NET runtime and run on a machine without the runtime installed.
# The Linux headless tarball stays framework-dependent (see docs/TEAMCITY-CI.md).
#
# This is the only publish path: the Visual Studio FolderProfile publish profiles
# were removed once TeamCity became the build and deploy channel.
param(
	[string]$BuildNumber,
	[string]$Configuration = 'Release',
	[string]$Runtime = 'win-x64',
	[switch]$IncludeModulePackages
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

# The same trap applies one level further down. A RID publish keeps its own
# restore graph under src\<project>\obj\publish\<rid>, separate from the plain
# build graph. That graph records the target framework and package versions from
# whichever framework first ran it, so after a framework upgrade it still
# resolves the old one (net10.0 with 10.0.x packages after the move to net11.0)
# and the compile falls back to the netstandard2.0 asset of packages that no
# longer match. obj/ is git-ignored, so the agent's checkout carries it across
# builds forever. Delete it and let restore rebuild it from the current pins.
$staleObj = Get-ChildItem (Join-Path $RepoRoot 'src') -Directory -Filter 'publish' -Recurse -ErrorAction SilentlyContinue |
	Where-Object { $_.Parent.Name -eq 'obj' }
foreach ($dir in $staleObj) {
	Write-Host "Cleaning stale publish intermediates: $($dir.FullName)"
	Remove-Item $dir.FullName -Recurse -Force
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

# MCP modules are plugins: no host project references one, and ModuleHost never
# scans a directory, so nothing here is required to run the app. Publishing them
# separately emits an upload-ready .kaeomod per module (ModuleBuild.targets does
# that on Publish), which is how a user installs only the modules they want.
# The flag is opt-in so a module can never gate the app's release by accident --
# but once it is passed the packages *were* asked for, and a module that cannot
# produce one is a real failure and fails the step.
if ($IncludeModulePackages) {
	$moduleRoot = Join-Path $publishRoot 'modules'
	$failed = @()
	$moduleDirs = Get-ChildItem (Join-Path $RepoRoot 'src') -Directory -Filter 'Kaeo LLM Proxy Module*' | Sort-Object Name
	foreach ($dir in $moduleDirs) {
		$proj = Get-ChildItem $dir.FullName -Filter '*.csproj' | Select-Object -First 1
		if (-not $proj) { continue }
		$out = Join-Path $moduleRoot $dir.Name
		Write-Host "Publishing module $($dir.Name) -> $out"
		# -f, not -p:TargetFrameworks: publish does not support the cross-targeting
		# path (NETSDK1129). The portable net11.0 flavor is what both the tray host
		# and the headless/Linux host load, so one package serves both.
		dotnet publish $proj.FullName -c $Configuration -f net11.0 --self-contained false @msbArgs -o $out
		if ($LASTEXITCODE -ne 0) { $failed += $dir.Name; continue }
		$pkg = Get-ChildItem $out -Filter '*.kaeomod' -ErrorAction SilentlyContinue | Select-Object -First 1
		if ($pkg) { Write-Host "  package: $($pkg.Name)" }
		else { Write-Warning "  no .kaeomod produced for $($dir.Name); the folder is still usable with the manual --module-pack CLI" }
	}
	if ($failed.Count -gt 0) {
		Write-Host "Module publish failed: $($failed -join ', ')"
		exit 1
	}
}