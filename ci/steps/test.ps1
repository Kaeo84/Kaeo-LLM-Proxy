# CI step: run the xUnit test suite and emit a TRX report for TeamCity import.
param(
	[string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')
Set-Location $RepoRoot

$resultsDir = Join-Path $RepoRoot 'artifacts\test-results'
New-Item -ItemType Directory -Force -Path $resultsDir | Out-Null

Write-Host "Running tests ($Configuration)..."
dotnet test "src\Kaeo LLM Proxy.Tests\Kaeo LLM Proxy.Tests.csproj" -c $Configuration --no-build `
	--logger "trx;LogFileName=results.trx" `
	--results-directory $resultsDir
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }