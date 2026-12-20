# CI step: publish distributable outputs (tray app, headless host, VSIX).
# The tray app and headless host both reference the Web dashboard project,
# so their publish outputs already contain it.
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
	dotnet publish $p.Path -c $Configuration -r $Runtime --self-contained false @msbArgs -o $out
	if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

$vsixDir = Join-Path $RepoRoot 'artifacts\vsix'
New-Item -ItemType Directory -Force -Path $vsixDir | Out-Null
Get-ChildItem (Join-Path $RepoRoot 'src\Kaeo VS Extension') -Recurse -Filter *.vsix |
	Where-Object { $_.FullName -match '\\bin\\Release\\' -and $_.FullName -notmatch '\\obj\\' } |
	ForEach-Object { Copy-Item $_.FullName -Destination $vsixDir -Force }
Write-Host "VSIX artifacts: $((Get-ChildItem $vsixDir -Filter *.vsix).Name -join ', ')"