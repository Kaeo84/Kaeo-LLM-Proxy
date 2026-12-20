# CI step: restore + build the full solution (including the net48 VSIX).
param(
	[string]$BuildNumber,
	[string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')
Set-Location $RepoRoot

$msbArgs = Get-KaeoVersionArgs -BuildNumber $BuildNumber

Write-Host "Restoring solution..."
dotnet restore "Kaeo LLM Proxy.slnx"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "Building solution ($Configuration)..."
dotnet build "Kaeo LLM Proxy.slnx" -c $Configuration --no-restore @msbArgs
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }