# CI step: restore + build the solution, minus the net48 VS extension.
#
# The VS extension is incomplete and has no bearing on what this build ships, so
# it is excluded; when it is ready it gets its own, fully independent build
# configuration. The project list is read from the solution rather than hard-
# coded, so a project added to Kaeo LLM Proxy.slnx is built here without this
# script needing an edit.
#
# Only the VSIX container is excluded. Kaeo VS Extension.Core is a plain
# netstandard2.0 library that the test project covers directly, so it stays in.
param(
	[string]$BuildNumber,
	[string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')
Set-Location $RepoRoot

$msbArgs = Get-KaeoVersionArgs -BuildNumber $BuildNumber

$excluded = 'Kaeo VS Extension/Kaeo VS Extension.csproj'

[xml]$solution = Get-Content (Join-Path $RepoRoot 'Kaeo LLM Proxy.slnx')
$projects = @($solution.SelectNodes('//Project') |
	ForEach-Object { $_.Path } |
	Where-Object { $_ -and $_ -notlike "*$excluded" })
if ($projects.Count -lt 2) { throw "Solution parse looks wrong: only $($projects.Count) project(s) selected" }

Write-Host "Restoring solution..."
dotnet restore "Kaeo LLM Proxy.slnx"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "Building $($projects.Count) projects ($Configuration), excluding $excluded..."
foreach ($project in $projects) {
	Write-Host "  $project"
	dotnet build $project -c $Configuration --no-restore @msbArgs
	if ($LASTEXITCODE -ne 0) {
		Write-Host "Build failed: $project"
		exit $LASTEXITCODE
	}
}