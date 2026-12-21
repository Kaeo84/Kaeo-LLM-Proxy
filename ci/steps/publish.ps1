# CI step: publish distributable outputs (tray app, headless host, VSIX).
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
# carries a Linux distributable. A framework-dependent net10.0 app publishes
# for linux-x64 from a Windows agent (the SDK pulls the linux runtime packs
# from NuGet), and the output is what a Linux publish would produce.
$linuxOut = Join-Path $publishRoot 'headless-linux-x64'
Write-Host "Publishing src\Kaeo LLM Proxy Headless\Kaeo LLM Proxy Headless.csproj -> $linuxOut (linux-x64)"
dotnet publish 'src\Kaeo LLM Proxy Headless\Kaeo LLM Proxy Headless.csproj' -c $Configuration -r linux-x64 --self-contained false @msbArgs -o $linuxOut
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$vsixDir = Join-Path $RepoRoot 'artifacts\vsix'
New-Item -ItemType Directory -Force -Path $vsixDir | Out-Null
Get-ChildItem (Join-Path $RepoRoot 'src\Kaeo VS Extension') -Recurse -Filter *.vsix |
	Where-Object { $_.FullName -match '\\bin\\Release\\' -and $_.FullName -notmatch '\\obj\\' } |
	ForEach-Object { Copy-Item $_.FullName -Destination $vsixDir -Force }
Write-Host "VSIX artifacts: $((Get-ChildItem $vsixDir -Filter *.vsix).Name -join ', ')"