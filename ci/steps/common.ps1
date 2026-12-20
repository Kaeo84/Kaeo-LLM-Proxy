# Shared helpers for the Kaeo LLM Proxy CI steps. Dot-source from each step script:
#   . (Join-Path $PSScriptRoot 'common.ps1')

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path

<#
.SYNOPSIS
  Builds the MSBuild property arguments that feed Directory.Build.props.

.DESCRIPTION
  Directory.Build.props derives the assembly version (1.0.0.<rev>) from
  KaeoBuildNumber, but only accepts a plain integer. TeamCity's BUILD_NUMBER
  env var is the resolved pattern (e.g. "1.0.0.42"), so the counter is passed
  explicitly by the TeamCity steps (-BuildNumber %teamcity.build.counter%);
  the last segment of BUILD_NUMBER is used as a fallback, and local runs
  fall back to days since 2024-01-01 (same default as Directory.Build.props).
#>
function Get-KaeoVersionArgs {
	param(
		[string]$BuildNumber,
		[string]$BuildTimestamp
	)

	if (-not $BuildNumber -and $env:BUILD_NUMBER -match '(\d+)\s*$') {
		$BuildNumber = $Matches[1]
	}

	$msbArgs = @()
	if ($BuildNumber -match '^\d+$') {
		$msbArgs += "-p:KaeoBuildNumber=$BuildNumber"
	}
	if (-not $BuildTimestamp) {
		$BuildTimestamp = (Get-Date).ToUniversalTime().ToString('yyyy-MM-dd HH:mm:ss') + ' UTC'
	}
	$msbArgs += "-p:KaeoBuildTimestamp=$BuildTimestamp"
	return $msbArgs
}