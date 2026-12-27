# CI step: stage the distributable outputs to the TeamCity build-output share.
#
# Layout produced under <ShareRoot>\<Subfolder>\<build number>\:
#   Kaeo LLM Proxy <build number> win-x64.zip
#   Kaeo LLM Proxy Headless <build number> win-x64.zip
#   Kaeo LLM Proxy Headless <build number> linux-x64.tar.gz
#   <Module Name> <build number>.kaeomod   (one per module, when publish.ps1 ran
#                                           with -IncludeModulePackages)
#   BUILD-INFO.txt
# Versioned folders beyond -KeepVersions are pruned (newest kept).
#
# Credentials are read from SHARE_USER / SHARE_PASSWORD (TeamCity typed
# parameters on _Root, exposed as environment variables). Without them the
# current user's Windows token is used, which suits local runs.
param(
	[Parameter(Mandatory = $true)][string]$ShareRoot,
	[Parameter(Mandatory = $true)][string]$Subfolder,
	[string]$BuildNumber,
	[int]$KeepVersions = 10,
	[string]$AgentName,
	[string]$Configuration = 'Release',
	[string]$Runtime = 'win-x64'
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')
Set-Location $RepoRoot

$version = $BuildNumber
if (-not $version) { $version = $env:BUILD_NUMBER }
if (-not $version) { throw 'No build number: pass -BuildNumber or set BUILD_NUMBER.' }

$publishRoot = Join-Path $RepoRoot 'artifacts\publish'
if (-not (Test-Path (Join-Path $publishRoot 'tray'))) {
	throw "Publish output missing under $publishRoot; run publish.ps1 first."
}

$shareUser = $env:SHARE_USER
$sharePass = $env:SHARE_PASSWORD

$drive = $null
try {
	if ($shareUser -and $sharePass) {
		$credential = New-Object System.Management.Automation.PSCredential(
			$shareUser,
			(ConvertTo-SecureString $sharePass -AsPlainText -Force))
		$driveName = 'KaeoStage{0}' -f (Get-Random -Maximum 9999)
		$drive = New-PSDrive -Name $driveName -PSProvider FileSystem -Root $ShareRoot -Credential $credential -ErrorAction Stop
	}
	else {
		$destRoot = Join-Path $ShareRoot $Subfolder
	}

	# Operate on the UNC path directly: the credentialed PSDrive only
	# establishes the authenticated connection, and drive-qualified paths get
	# mangled when core cmdlets resolve them against a UNC root.
	$destRoot = Join-Path $ShareRoot $Subfolder

	New-Item -ItemType Directory -Force -Path $destRoot | Out-Null
	$dest = Join-Path $destRoot $version
	if (Test-Path $dest) { Remove-Item $dest -Recurse -Force }
	New-Item -ItemType Directory -Force -Path $dest | Out-Null
	Write-Host "Staging build $version to $dest"

	$zips = @(
		@{ Source = Join-Path $publishRoot 'tray';     Name = "Kaeo LLM Proxy $version $Runtime.zip" },
		@{ Source = Join-Path $publishRoot 'headless'; Name = "Kaeo LLM Proxy Headless $version $Runtime.zip" }
	)
	foreach ($z in $zips) {
		if (Test-Path $z.Source) {
			Compress-Archive -Path (Join-Path $z.Source '*') -DestinationPath (Join-Path $dest $z.Name) -Force
		}
	}

	# MCP modules are optional plugins, and publish.ps1 only produces them when asked to.
	# Each module folder holds the upload-ready .kaeomod that ModuleBuild.targets packs on
	# Publish; the dashboard's MCP tab -> Modules -> Upload package consumes it verbatim.
	# They go in the same versioned folder as the host archives so one folder is the whole
	# release, and they carry the host's build number in the filename -- the package's own
	# manifest version comes from the same stamp, which is what keeps a module from ever
	# asking for a Core newer than the host it is dropped next to.
	$moduleRoot = Join-Path $publishRoot 'modules'
	$modulePackages = @()
	if (Test-Path $moduleRoot) {
		Add-Type -AssemblyName System.IO.Compression.FileSystem
		# One level deeper than the root: publish.ps1 gives every module its own folder.
		foreach ($pkg in Get-ChildItem $moduleRoot -Recurse -Filter '*.kaeomod' -File | Sort-Object Name) {
			# A .kaeomod is a zip. A pack step that was interrupted leaves a truncated one, and
			# staging it silently ships a package the proxy rejects at upload with "End of Central
			# Directory record could not be found" -- fail here, where it is actionable, instead.
			# The staged copy is checked too, so a short write over SMB is caught as well.
			$zip = $null
			try {
				$zip = [System.IO.Compression.ZipFile]::OpenRead($pkg.FullName)
			} catch {
				throw "$($pkg.Name) is not a readable zip archive ($($_.Exception.Message)). Re-run the module publish step."
			} finally {
				if ($zip) { $zip.Dispose() }
			}

			$name = "{0} {1}.kaeomod" -f $pkg.BaseName, $version
			$stagedPath = Join-Path $dest $name
			Copy-Item $pkg.FullName -Destination $stagedPath -Force

			$zip = $null
			try {
				$zip = [System.IO.Compression.ZipFile]::OpenRead($stagedPath)
			} catch {
				throw "Staged $($name) is not a readable zip archive ($($_.Exception.Message)). The copy to $dest was incomplete."
			} finally {
				if ($zip) { $zip.Dispose() }
			}

			$modulePackages += $name
		}
	}
	if ($modulePackages.Count -gt 0) {
		Write-Host "Staging $($modulePackages.Count) module package(s): $($modulePackages -join ', ')"
	}

	$linuxPublish = Join-Path $publishRoot 'headless-linux-x64'
	if (Test-Path $linuxPublish) {
		$linuxTar = Join-Path $RepoRoot 'artifacts\headless-linux-x64.tar.gz'
		# bsdtar ships with Windows 10+; -C keeps entries at the archive root,
		# matching how the win-x64 zips are laid out.
		tar -czf $linuxTar -C $linuxPublish .
		if ($LASTEXITCODE -ne 0) { throw "tar failed with exit code $LASTEXITCODE" }
		Copy-Item $linuxTar -Destination (Join-Path $dest "Kaeo LLM Proxy Headless $version linux-x64.tar.gz") -Force
	}

	$agentName = if ($AgentName) { $AgentName } else { $env:AGENT_NAME }
	$infoLines = @(
		"Build number:  $version",
		"VCS revision:  $env:BUILD_VCS_NUMBER",
		"Configuration: $Configuration",
		"Runtime:       $Runtime",
		"Agent:         $agentName",
		"Staged (UTC):  $((Get-Date).ToUniversalTime().ToString('yyyy-MM-dd HH:mm:ss'))",
		"Modules:       $(if ($modulePackages.Count -gt 0) { $modulePackages -join ', ' } else { 'none published' })"
	)
	$infoPath = Join-Path $dest 'BUILD-INFO.txt'
	$infoLines -join "`r`n" | Set-Content -Path $infoPath -Encoding UTF8
	Copy-Item $infoPath -Destination (Join-Path $RepoRoot 'artifacts') -Force

	$all = Get-ChildItem $destRoot -Directory | Where-Object { $_.Name -match '^\d+\.\d+\.\d+\.\d+$' }
	$old = $all | Sort-Object { [version]$_.Name } -Descending | Select-Object -Skip $KeepVersions
	foreach ($d in $old) {
		Write-Host "Pruning old build output: $($d.Name)"
		Remove-Item $d.FullName -Recurse -Force
	}

	Write-Host "Staged: $((Get-ChildItem $dest | Select-Object -ExpandProperty Name) -join ', ')"
}
finally {
	if ($drive) { Remove-PSDrive -Name $drive.Name -Force -ErrorAction SilentlyContinue }
}