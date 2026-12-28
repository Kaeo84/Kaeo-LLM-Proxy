<#
.SYNOPSIS
  Idempotently provisions the Kaeo LLM Proxy CI project on a TeamCity server.

.DESCRIPTION
  Creates or updates:
	- _Root shared parameters for the build-output share: its location
	  (teamcity.output.share), credentials (env.SHARE_USER, env.SHARE_PASSWORD
	  stored as a typed password parameter) and retention (stage.keepVersions).
	  These live on _Root so any project can reuse the same output share.
	- Project "Kaeo LLM Proxy" (id KaeoLlmProxy) with an output.subfolder
	  parameter naming the subfolder this project stages into.
	- A VCS root for the GitHub repository (anonymous checkout; repo is public).
	- Build configuration "Build": build number pattern 1.0.0.<counter>, four
	  PowerShell steps (build / test / publish / stage), a VCS trigger on every
	  push to main, TRX test-report import, and a Windows-agent requirement.
	- Build configuration "Build (Linux)": cross-platform compile check of the
	  headless host on Linux agents, triggered on every push.
	- Build configurations "Module: <name>" for each of the six MCP modules:
	  each compiles only that module against Core on the Linux agents, stamped
	  with its own build counter, triggered on every push.
	- Build configuration "Container Image": builds the Debian container image,
	  smoke-tests it, and pushes it to the Gitea container registry. Triggered on
	  every push like the other two, but held by a snapshot dependency until
	  Build (Linux) succeeds, and only on agents advertising container=podman.
	  Skipped when -RegistryToken is not supplied.

  Safe to re-run: existing objects are updated in place; steps, triggers,
  features and agent requirements are replaced wholesale.

  The API token, share password and registry token are used in memory only and
  are never written to disk or echoed.

.PARAMETER TeamCityUrl
  Server base URL, e.g. https://teamcity.kaeo.us

.PARAMETER Token
  TeamCity API token (Bearer authentication).

.PARAMETER SharePassword
  Password for the build-output share account. Optional: omit it to leave the
  existing _Root share parameters untouched, which is what you want when only
  provisioning the Container Image configuration.

.EXAMPLE
  $tok = Read-Host 'TeamCity token'
  $pwd = Read-Host 'Share password'
  .\setup-teamcity.ps1 -TeamCityUrl https://teamcity.kaeo.us -Token $tok -SharePassword $pwd
#>
[CmdletBinding()]
param(
	[Parameter(Mandatory)][string]$TeamCityUrl,
	[Parameter(Mandatory)][string]$Token,
	[string]$SharePassword = '',
	[string]$ShareRoot = '\\WIN25-SERVER\TeamCity Build Output',
	[string]$ShareUser = 'teamcity',
	[string]$GitHubUrl = 'https://github.com/Kaeo84/Kaeo-LLM-Proxy.git',
	[string]$Branch = 'refs/heads/main',
	[string]$ProjectId = 'KaeoLlmProxy',
	[string]$ProjectName = 'Kaeo LLM Proxy',
	[string]$OutputSubfolder = 'Kaeo LLM Proxy',
	[string]$Image = 'git.kaeo.us/robnchad/kaeo-llm-proxy',
	[string]$RegistryUser = 'Chad',
	[string]$RegistryToken = '',
	[int]$KeepVersions = 10
)

$ErrorActionPreference = 'Stop'
$base = $TeamCityUrl.TrimEnd('/') + '/app/rest/latest'
$headers = @{ Authorization = "Bearer $Token"; Accept = 'application/json' }

function Invoke-TcRest {
	param(
		[Parameter(Mandatory)][string]$Method,
		[Parameter(Mandatory)][string]$Path,
		[string]$Body,
		[string]$ContentType = 'application/json',
		[string]$Accept = 'application/json',
		[switch]$AllowNotFound
	)
	# The server occasionally drops a connection mid-response ("unexpected EOF or 0
	# bytes from the transport stream"). Idempotent verbs are safe to retry; a POST
	# create is not (a lost response may still have created the object), so it fails
	# fast and the idempotent re-run picks the step back up.
	$maxAttempts = if ($Method -eq 'Post') { 1 } else { 3 }
	for ($attempt = 1; $attempt -le $maxAttempts; $attempt++) {
		try {
			$h = @{ Authorization = $headers.Authorization; Accept = $Accept }
			if ($Body) {
				return Invoke-RestMethod -Method $Method -Uri "$base$Path" -Headers $h -ContentType $ContentType -Body $Body
			}
			return Invoke-RestMethod -Method $Method -Uri "$base$Path" -Headers $h
		}
		catch {
			$code = $null
			if ($_.Exception.Response) { $code = [int]$_.Exception.Response.StatusCode }
			if ($AllowNotFound -and $code -eq 404) { return $null }
			# An HTTP status answer means the server saw the request; only transport
			# failures (dropped stream, reset, timeout) are worth another attempt.
			if (-not $_.Exception.Response -and $attempt -lt $maxAttempts) {
				Start-Sleep -Seconds (2 * $attempt)
				continue
			}
			throw
		}
	}
}

function Set-ProjectParameter {
	param([string]$ProjectLocator, [string]$Name, [string]$Value, [string]$Type)
	$existing = Invoke-TcRest -Method Get -Path "/projects/$ProjectLocator/parameters/$Name" -AllowNotFound
	$prop = @{ name = $Name; value = $Value }
	if ($Type) { $prop.type = @{ rawValue = $Type } }
	$json = $prop | ConvertTo-Json -Depth 5
	if ($existing) {
		Invoke-TcRest -Method Put -Path "/projects/$ProjectLocator/parameters/$Name" -Body $json | Out-Null
	}
	else {
		Invoke-TcRest -Method Post -Path "/projects/$ProjectLocator/parameters" -Body $json | Out-Null
	}
}

# 0. Connectivity check.
$server = Invoke-TcRest -Method Get -Path '/server'
Write-Host "Connected to TeamCity $($server.version) at $TeamCityUrl"

# 1. _Root shared parameters: the output share and its credentials, reusable
#    by any project. The password is a typed password parameter.
#    Skipped entirely when no password was supplied, so a container-only run
#    cannot blank credentials another project depends on.
if ($SharePassword) {
	Set-ProjectParameter -ProjectLocator 'id:_Root' -Name 'teamcity.output.share' -Value $ShareRoot
	Set-ProjectParameter -ProjectLocator 'id:_Root' -Name 'env.SHARE_USER' -Value $ShareUser
	Set-ProjectParameter -ProjectLocator 'id:_Root' -Name 'env.SHARE_PASSWORD' -Value $SharePassword -Type 'password'
	Set-ProjectParameter -ProjectLocator 'id:_Root' -Name 'stage.keepVersions' -Value ([string]$KeepVersions)
	Write-Host "Root parameters set (share location, credentials, retention)."
}
else {
	Write-Host 'No -SharePassword supplied: leaving the _Root share parameters as they are.'
}

# 2. Project.
$project = Invoke-TcRest -Method Get -Path "/projects/id:$ProjectId" -AllowNotFound
if (-not $project) {
	try {
		$project = Invoke-TcRest -Method Post -Path '/projects' -Body (@{ name = $ProjectName; id = $ProjectId } | ConvertTo-Json)
	}
	catch {
		$project = Invoke-TcRest -Method Post -Path '/projects' -Body (@{ name = $ProjectName } | ConvertTo-Json)
	}
	Write-Host "Created project $($project.id)"
}
else {
	Write-Host "Project $($project.id) already exists."
}
Set-ProjectParameter -ProjectLocator "id:$ProjectId" -Name 'output.subfolder' -Value $OutputSubfolder

# 3. VCS root (anonymous checkout; the repository is public).
# The vcs-roots list view omits properties, so fetch each candidate in full
# and match on its url property.
$vcsRoot = $null
$listEntries = Invoke-TcRest -Method Get -Path "/vcs-roots?locator=project:(id:$ProjectId)"
foreach ($entry in (@($listEntries.'vcs-root') | Where-Object { $_ })) {
	$full = Invoke-TcRest -Method Get -Path "/vcs-roots/id:$($entry.id)"
	if (@($full.properties.property) | Where-Object { $_.name -eq 'url' -and $_.value -eq $GitHubUrl }) {
		$vcsRoot = $full
		break
	}
}
if (-not $vcsRoot) {
	$vcsBody = @{
		name = "$ProjectName ($Branch)"
		vcsName = 'jetbrains.git'
		project = @{ id = $ProjectId }
		properties = @{ property = @(
			@{ name = 'url'; value = $GitHubUrl },
			@{ name = 'branch'; value = $Branch },
			@{ name = 'teamcity:branchSpec'; value = "+:$Branch" },
			@{ name = 'authMethod'; value = 'ANONYMOUS' },
			@{ name = 'ignoreKnownHosts'; value = 'true' },
			@{ name = 'useAlternates'; value = 'true' },
			@{ name = 'submoduleCheckout'; value = 'CHECKOUT' }
		) }
	} | ConvertTo-Json -Depth 6
	$vcsRoot = Invoke-TcRest -Method Post -Path '/vcs-roots' -Body $vcsBody
	Write-Host "Created VCS root $($vcsRoot.id)"
}
else {
	Write-Host "VCS root $($vcsRoot.id) already exists."
}

# 4. Build configuration.
$buildTypes = Invoke-TcRest -Method Get -Path "/buildTypes?locator=project:(id:$ProjectId)"
$bt = @($buildTypes.buildType) | Where-Object { $_.name -eq 'Build' } | Select-Object -First 1
if (-not $bt) {
	$bt = Invoke-TcRest -Method Post -Path "/projects/id:$ProjectId/buildTypes" -Body (@{ name = 'Build' } | ConvertTo-Json)
	Write-Host "Created build configuration $($bt.id)"
}
else {
	Write-Host "Build configuration $($bt.id) already exists."
}
$btId = $bt.id

Invoke-TcRest -Method Put -Path "/buildTypes/id:$btId/settings/buildNumberPattern" -Body '1.0.0.%build.counter%' -ContentType 'text/plain' -Accept 'text/plain' | Out-Null
# Artifact rules do not support quoted paths - quotes become literal
# filename characters and break archive creation. They do not support
# comment lines either, so notes live here, not inside the rule block.
# The linux rule packs the publish output rather than the stage step's
# tar.gz: a .tar.gz destination makes TeamCity pack the source, which
# would nest the already-compressed archive.
$artifactRules = @"
artifacts/publish/tray/** => Kaeo LLM Proxy %build.number% win-x64.zip
artifacts/publish/headless/** => Kaeo LLM Proxy Headless %build.number% win-x64.zip
artifacts/publish/headless-linux-x64/** => Kaeo LLM Proxy Headless %build.number% linux-x64.tar.gz
artifacts/test-results/*.trx => test-results
artifacts/BUILD-INFO.txt => BUILD-INFO.txt
"@
Invoke-TcRest -Method Put -Path "/buildTypes/id:$btId/settings/artifactRules" -Body $artifactRules -ContentType 'text/plain' -Accept 'text/plain' | Out-Null
try {
	Invoke-TcRest -Method Put -Path "/buildTypes/id:$btId/description" -Body 'Build on every push to main; stages distributables to the TeamCity build-output share.' -ContentType 'text/plain' -Accept 'text/plain' | Out-Null
}
catch { }

# 4a. VCS root attachment.
$entries = Invoke-TcRest -Method Get -Path "/buildTypes/id:$btId/vcs-root-entries"
$attached = @($entries.'vcs-root-entry') | Where-Object { $_.'vcs-root'.id -eq $vcsRoot.id }
if (-not $attached) {
	Invoke-TcRest -Method Post -Path "/buildTypes/id:$btId/vcs-root-entries" -Body (@{ 'vcs-root' = @{ id = $vcsRoot.id } } | ConvertTo-Json -Depth 5) | Out-Null
}

# 4b. Steps (replaced wholesale so re-runs stay deterministic).
$steps = @(
	@{ Name = 'Build';               Content = 'powershell -NoProfile -ExecutionPolicy Bypass -File ci\steps\build.ps1 -BuildNumber %build.counter%' },
	@{ Name = 'Test';                Content = 'powershell -NoProfile -ExecutionPolicy Bypass -File ci\steps\test.ps1' },
	@{ Name = 'Publish';             Content = 'powershell -NoProfile -ExecutionPolicy Bypass -File ci\steps\publish.ps1 -BuildNumber %build.counter%' },
	@{ Name = 'Stage to output share'; Content = 'powershell -NoProfile -ExecutionPolicy Bypass -File ci\steps\stage-output.ps1 -ShareRoot "%teamcity.output.share%" -Subfolder "%output.subfolder%" -BuildNumber %build.number% -AgentName "%teamcity.agent.name%" -KeepVersions %stage.keepVersions%' }
)
$existingSteps = Invoke-TcRest -Method Get -Path "/buildTypes/id:$btId/steps"
if ($existingSteps.step) {
	foreach ($s in @($existingSteps.step)) {
		Invoke-TcRest -Method Delete -Path "/buildTypes/id:$btId/steps/$($s.id)" | Out-Null
	}
}
foreach ($s in $steps) {
	$body = @{
		name = $s.Name
		type = 'simpleRunner'
		properties = @{ property = @(
			@{ name = 'script.content'; value = $s.Content },
			@{ name = 'use.custom.script'; value = 'true' }
		) }
	} | ConvertTo-Json -Depth 6
	Invoke-TcRest -Method Post -Path "/buildTypes/id:$btId/steps" -Body $body | Out-Null
}
Write-Host "Steps configured: $($steps.Name -join ', ')."

# 4c. Trigger: build on every push (plain VCS trigger, no quiet period).
$triggers = Invoke-TcRest -Method Get -Path "/buildTypes/id:$btId/triggers"
if ($triggers.trigger) {
	foreach ($t in @($triggers.trigger)) {
		Invoke-TcRest -Method Delete -Path "/buildTypes/id:$btId/triggers/$($t.id)" | Out-Null
	}
}
Invoke-TcRest -Method Post -Path "/buildTypes/id:$btId/triggers" -Body (@{
	type = 'vcsTrigger'
	properties = @{ property = @( @{ name = 'quietPeriod'; value = '0' } ) }
} | ConvertTo-Json -Depth 6) | Out-Null

# 4d. Feature: import the TRX test report into the Tests tab.
$features = Invoke-TcRest -Method Get -Path "/buildTypes/id:$btId/features"
if ($features.feature) {
	foreach ($f in @($features.feature)) {
		Invoke-TcRest -Method Delete -Path "/buildTypes/id:$btId/features/$($f.id)" | Out-Null
	}
}
Invoke-TcRest -Method Post -Path "/buildTypes/id:$btId/features" -Body (@{
	type = 'xml-report-plugin'
	properties = @{ property = @(
		@{ name = 'xmlReportParsing.reportType'; value = 'trx' },
		@{ name = 'xmlReportParsing.reportDirs'; value = '+:artifacts/test-results/*.trx' }
	) }
} | ConvertTo-Json -Depth 6) | Out-Null

# 4e. Agent requirement: this is a Windows-only application (WinForms tray app
#     and tests, SMB staging), so only Windows agents qualify.
$reqs = Invoke-TcRest -Method Get -Path "/buildTypes/id:$btId/agent-requirements"
if ($reqs.'agent-requirement') {
	foreach ($r in @($reqs.'agent-requirement')) {
		Invoke-TcRest -Method Delete -Path "/buildTypes/id:$btId/agent-requirements/$($r.id)" | Out-Null
	}
}
Invoke-TcRest -Method Post -Path "/buildTypes/id:$btId/agent-requirements" -Body (@{
	type = 'starts-with'
	properties = @{ property = @(
		@{ name = 'property-name'; value = 'teamcity.agent.jvm.os.name' },
		@{ name = 'property-value'; value = 'Windows' }
	) }
} | ConvertTo-Json -Depth 6) | Out-Null

# 5. Linux build configuration: compiles the cross-platform surface (headless
#    host + portable module flavors) on the Linux agents. Validation only -
#    no tests (the test project is Windows-only) and no share staging.
$buildTypes = Invoke-TcRest -Method Get -Path "/buildTypes?locator=project:(id:$ProjectId)"
$linuxBt = @($buildTypes.buildType) | Where-Object { $_.name -eq 'Build (Linux)' } | Select-Object -First 1
if (-not $linuxBt) {
	$linuxBt = Invoke-TcRest -Method Post -Path "/projects/id:$ProjectId/buildTypes" -Body (@{ name = 'Build (Linux)' } | ConvertTo-Json)
	Write-Host "Created build configuration $($linuxBt.id)"
}
else {
	Write-Host "Build configuration $($linuxBt.id) already exists."
}
$linuxBtId = $linuxBt.id

Invoke-TcRest -Method Put -Path "/buildTypes/id:$linuxBtId/settings/buildNumberPattern" -Body '1.0.0.%build.counter%' -ContentType 'text/plain' -Accept 'text/plain' | Out-Null
try {
	Invoke-TcRest -Method Put -Path "/buildTypes/id:$linuxBtId/description" -Body 'Cross-platform compile check of the headless host on the Linux agents; runs on every push.' -ContentType 'text/plain' -Accept 'text/plain' | Out-Null
}
catch { }

# 5a. Attach the VCS root.
$entries = Invoke-TcRest -Method Get -Path "/buildTypes/id:$linuxBtId/vcs-root-entries"
$attached = @($entries.'vcs-root-entry') | Where-Object { $_.'vcs-root'.id -eq $vcsRoot.id }
if (-not $attached) {
	Invoke-TcRest -Method Post -Path "/buildTypes/id:$linuxBtId/vcs-root-entries" -Body (@{ 'vcs-root' = @{ id = $vcsRoot.id } } | ConvertTo-Json -Depth 5) | Out-Null
}

# 5b. Steps. The selector is "host" and not "all": the six modules have their own
#     "Module: <name>" configurations below, and one restore instead of seven spares the
#     NuGet cache the two Linux agents share. The counter is stamped inline so the host's
#     assemblies carry the same 1.0.0.<counter> version the Windows build publishes; the
#     module configurations take theirs from a configuration parameter instead.
$linuxSteps = @(
	@{ Name = 'Build (cross-platform)'; Content = 'KAEO_BUILD_NUMBER=%build.counter% bash ci/steps/linux-build.sh Release host' }
)
$existingSteps = Invoke-TcRest -Method Get -Path "/buildTypes/id:$linuxBtId/steps"
if ($existingSteps.step) {
	foreach ($s in @($existingSteps.step)) {
		Invoke-TcRest -Method Delete -Path "/buildTypes/id:$linuxBtId/steps/$($s.id)" | Out-Null
	}
}
foreach ($s in $linuxSteps) {
	$body = @{
		name = $s.Name
		type = 'simpleRunner'
		properties = @{ property = @(
			@{ name = 'script.content'; value = $s.Content },
			@{ name = 'use.custom.script'; value = 'true' }
		) }
	} | ConvertTo-Json -Depth 6
	Invoke-TcRest -Method Post -Path "/buildTypes/id:$linuxBtId/steps" -Body $body | Out-Null
}
Write-Host "Linux steps configured: $($linuxSteps.Name -join ', ')."

# 5c. Trigger: build on every push (plain VCS trigger, no quiet period).
$triggers = Invoke-TcRest -Method Get -Path "/buildTypes/id:$linuxBtId/triggers"
if ($triggers.trigger) {
	foreach ($t in @($triggers.trigger)) {
		Invoke-TcRest -Method Delete -Path "/buildTypes/id:$linuxBtId/triggers/$($t.id)" | Out-Null
	}
}
Invoke-TcRest -Method Post -Path "/buildTypes/id:$linuxBtId/triggers" -Body (@{
	type = 'vcsTrigger'
	properties = @{ property = @( @{ name = 'quietPeriod'; value = '0' } ) }
} | ConvertTo-Json -Depth 6) | Out-Null

# 5d. Agent requirement: Linux agents only.
$reqs = Invoke-TcRest -Method Get -Path "/buildTypes/id:$linuxBtId/agent-requirements"
if ($reqs.'agent-requirement') {
	foreach ($r in @($reqs.'agent-requirement')) {
		Invoke-TcRest -Method Delete -Path "/buildTypes/id:$linuxBtId/agent-requirements/$($r.id)" | Out-Null
	}
}
Invoke-TcRest -Method Post -Path "/buildTypes/id:$linuxBtId/agent-requirements" -Body (@{
	type = 'starts-with'
	properties = @{ property = @(
		@{ name = 'property-name'; value = 'teamcity.agent.jvm.os.name' },
		@{ name = 'property-value'; value = 'Linux' }
	) }
} | ConvertTo-Json -Depth 6) | Out-Null

# 6. Container Image configuration: build the Debian image, smoke-test it, push to Gitea.
#    Queued on every push like the other two configurations, but a snapshot dependency on
#    Build (Linux) holds it until that compile check passes, so a build that does not compile
#    never spends time on an image build. There is no deploy step: pulling and restarting stays
#    a deliberate act on the host.
if (-not $RegistryToken) {
	Write-Host ''
	Write-Host 'Skipping the Container Image configuration: -RegistryToken was not supplied.'
	Write-Host 'Re-run with a Gitea token (write_package_upload scope) to provision it.'
}
else {
	$containerBt = @($buildTypes.buildType) | Where-Object { $_.name -eq 'Container Image' } | Select-Object -First 1
	if (-not $containerBt) {
		$containerBt = Invoke-TcRest -Method Post -Path "/projects/id:$ProjectId/buildTypes" -Body (@{ name = 'Container Image' } | ConvertTo-Json)
		Write-Host "Created build configuration $($containerBt.id)"
	}
	else {
		Write-Host "Build configuration $($containerBt.id) already exists."
	}
	$cid = $containerBtId = $containerBt.id

	Invoke-TcRest -Method Put -Path "/buildTypes/id:$cid/settings/buildNumberPattern" -Body '1.0.0.%build.counter%' -ContentType 'text/plain' -Accept 'text/plain' | Out-Null
	try {
		Invoke-TcRest -Method Put -Path "/buildTypes/id:$cid/description" -Body 'Builds and smoke-tests the Debian container image, then pushes it to the Gitea registry. Queued on every push, but waits for Build (Linux) to succeed. Does not deploy anything.' -ContentType 'text/plain' -Accept 'text/plain' | Out-Null
	}
	catch { }

	# 6a. VCS root, so the checkout is available to the build script.
	$entries = Invoke-TcRest -Method Get -Path "/buildTypes/id:$cid/vcs-root-entries"
	$attached = @($entries.'vcs-root-entry') | Where-Object { $_.'vcs-root'.id -eq $vcsRoot.id }
	if (-not $attached) {
		Invoke-TcRest -Method Post -Path "/buildTypes/id:$cid/vcs-root-entries" -Body (@{ 'vcs-root' = @{ id = $vcsRoot.id } } | ConvertTo-Json -Depth 5) | Out-Null
	}

	# 6b. Parameters, replaced wholesale so re-runs stay deterministic. The registry token is
	#     marked secured, which is what stops it appearing in build logs and configuration pages.
	$existingParams = Invoke-TcRest -Method Get -Path "/buildTypes/id:$cid/parameters"
	if ($existingParams.property) {
		foreach ($p in @($existingParams.property)) {
			Invoke-TcRest -Method Delete -Path "/buildTypes/id:$cid/parameters/$($p.name)" -AllowNotFound | Out-Null
		}
	}
	$plainParams = @(
		@{ name = 'env.IMAGE'; value = $Image },
		@{ name = 'env.REGISTRY_USER'; value = $RegistryUser }
	)
	foreach ($p in $plainParams) {
		Invoke-TcRest -Method Post -Path "/buildTypes/id:$cid/parameters" -Body (@{ name = $p.name; value = $p.value } | ConvertTo-Json) | Out-Null
	}
	try {
		Invoke-TcRest -Method Post -Path "/buildTypes/id:$cid/parameters" -Body (@{
			name = 'env.REGISTRY_TOKEN'
			value = $RegistryToken
			# A password-typed parameter. A 'secured' property is NOT it: the API accepts that
			# flag, ignores it, and leaves the token readable in plaintext on the build's
			# parameters and in its log. Verified against a known-secured parameter, which
			# reads back as {"name":...,"type":{"rawValue":"password"}} with no value.
			type = @{ rawValue = 'password' }
		} | ConvertTo-Json -Depth 5) | Out-Null
		Write-Host 'Registry token stored as a password parameter.'
	}
	catch {
		Write-Warning 'Could not store env.REGISTRY_TOKEN as a password parameter. Set it by hand in Versioned Settings as a password property before the first image push.'
	}

	# 6c. Steps. Push runs last so a failed smoke test cannot leave a half-trusted tag behind.
	#     The build counter is passed explicitly: TeamCity's own BUILD_NUMBER is the full build
	#     number ("1.0.0.N"), and Directory.Build.props needs a plain integer for the fourth field.
	$containerSteps = @(
		@{ Name = 'Build image'; Content = 'KAEO_BUILD_NUMBER=%build.counter% bash ci/steps/image.sh' },
		@{ Name = 'Smoke test'; Content = 'bash ci/steps/smoke.sh' },
		@{ Name = 'Publish to registry'; Content = 'bash ci/steps/publish-image.sh' }
	)
	$existingSteps = Invoke-TcRest -Method Get -Path "/buildTypes/id:$cid/steps"
	if ($existingSteps.step) {
		foreach ($s in @($existingSteps.step)) {
			Invoke-TcRest -Method Delete -Path "/buildTypes/id:$cid/steps/$($s.id)" | Out-Null
		}
	}
	foreach ($s in $containerSteps) {
		$body = @{
			name = $s.Name
			type = 'simpleRunner'
			properties = @{ property = @(
				@{ name = 'script.content'; value = $s.Content },
				@{ name = 'use.custom.script'; value = 'true' }
			) }
		} | ConvertTo-Json -Depth 6
		Invoke-TcRest -Method Post -Path "/buildTypes/id:$cid/steps" -Body $body | Out-Null
	}
	Write-Host "Container steps configured: $($containerSteps.Name -join ', ')."

	# 6d. Trigger and dependency. The VCS trigger queues the image build on every push, exactly
	#     like Build and Build (Linux); the snapshot dependency then holds it in the queue until
	#     the Linux compile check passes, so a commit that does not compile never gets an image.
	#
	#     This replaces a finishBuild trigger, which never fired once in ten image builds. The
	#     REST trigger endpoint performs no validation whatsoever: it accepts any type name and any
	#     property (type='finishBuildTriggerXYZ' with a bogus property is stored without error), so
	#     a wrong value is saved happily and the trigger silently does nothing forever. The
	#     dependency endpoint does validate, so a mistake there fails loudly instead.
	$triggers = Invoke-TcRest -Method Get -Path "/buildTypes/id:$cid/triggers"
	if ($triggers.trigger) {
		foreach ($t in @($triggers.trigger)) {
			Invoke-TcRest -Method Delete -Path "/buildTypes/id:$cid/triggers/$($t.id)" | Out-Null
		}
	}
	Invoke-TcRest -Method Post -Path "/buildTypes/id:$cid/triggers" -Body (@{
		type = 'vcsTrigger'
		properties = @{ property = @(@{ name = 'quietPeriod'; value = '0' }) }
	} | ConvertTo-Json -Depth 6) | Out-Null

	# The endpoint wants a 'snapshot_dependency' type with a kebab-case 'source-buildType' child
	# element; the camelCase element and a same-named property are both rejected. TeamCity fills
	# in the rest, including run-build-if-dependency-failed=MAKE_FAILED_TO_START, which is what
	# stops a commit that does not compile from getting an image.
	$snapDeps = Invoke-TcRest -Method Get -Path "/buildTypes/id:$cid/snapshot-dependencies"
	if (-not (@($snapDeps.'snapshot-dependency') | Where-Object { $_.id -eq $linuxBtId })) {
		Invoke-TcRest -Method Post -Path "/buildTypes/id:$cid/snapshot-dependencies" `
			-ContentType 'application/xml' -Accept 'application/xml' `
			-Body ('<snapshot-dependency type="snapshot_dependency"><source-buildType id="' + $linuxBtId + '"/></snapshot-dependency>') | Out-Null
		Write-Host "Snapshot dependency on $linuxBtId added."
	}
	# Reuse an already-started Build (Linux) at the same revision. Without it the image build's
	# chain starts a *second* Build (Linux) alongside the one its own VCS trigger already kicked
	# off, so every push pays for the cross-platform compile twice. Note the locator dimension on
	# this endpoint is 'buildType'; 'id' is rejected.
	Invoke-TcRest -Method Put -Path "/buildTypes/id:$cid/snapshot-dependencies/buildType:$linuxBtId" `
		-ContentType 'application/xml' -Accept 'application/xml' `
		-Body ('<snapshot-dependency type="snapshot_dependency"><properties count="1"><property name="take-started-build-with-same-revisions" value="true"/></properties><source-buildType id="' + $linuxBtId + '"/></snapshot-dependency>') | Out-Null

	# 6e. Agent requirements: Linux, and an agent that actually has a container engine. The two
	#     Linux agents are themselves containers whose engine lives on the host, and they publish
	#     env.container=podman. Requiring it means an image build is simply not scheduled on an
	#     agent that cannot run containers, instead of failing there.
	$reqs = Invoke-TcRest -Method Get -Path "/buildTypes/id:$cid/agent-requirements"
	if ($reqs.'agent-requirement') {
		foreach ($r in @($reqs.'agent-requirement')) {
			Invoke-TcRest -Method Delete -Path "/buildTypes/id:$cid/agent-requirements/$($r.id)" | Out-Null
		}
	}
	Invoke-TcRest -Method Post -Path "/buildTypes/id:$cid/agent-requirements" -Body (@{
		type = 'starts-with'
		properties = @{ property = @(
			@{ name = 'property-name'; value = 'teamcity.agent.jvm.os.name' },
			@{ name = 'property-value'; value = 'Linux' }
		) }
	} | ConvertTo-Json -Depth 6) | Out-Null
	Invoke-TcRest -Method Post -Path "/buildTypes/id:$cid/agent-requirements" -Body (@{
		type = 'contains'
		properties = @{ property = @(
			@{ name = 'property-name'; value = 'env.container' },
			@{ name = 'property-value'; value = 'podman' }
		) }
	} | ConvertTo-Json -Depth 6) | Out-Null

	Write-Host ''
	Write-Host "Container image target: $Image"
	Write-Host '  Agents must publish env.container=podman; see ci/agent/README.md.'
}

# 7. Module configurations: one per MCP module, each compiling only that module against the
#    shared Core/Infrastructure/Services sources on the Linux agents. These were originally
#    created by hand on the server and were never provisioned here, so nothing kept their
#    steps honest: a step that runs ci/steps/linux-build.sh with no selector defaults to
#    "all" and rebuilds the host and every module, which is why five of the six took as
#    long as Build (Linux) while Web Search, the only one evidently passing its name, took
#    seconds. Provisioning them here makes re-running this script the repair.
#
#    The selector is the module's display name, which linux-build.sh substring-matches
#    against the discovered module project paths; each name below matches exactly one.
#    The version stamp is not optional: an unstamped module carries the days-since-2024-01-01
#    revision, which is *newer* than the counter-stamped host, and ModuleAssemblyLoadContext
#    then refuses to unify and loads the module's own Core -- see ci/steps/linux-build.sh.
#    Stamping costs incrementality (the Core/Infrastructure/Services chain recompiles every
#    run), which is seconds per module and far cheaper than the full build it replaces.
#
#    VCS root entries are deliberately left alone: whatever roots a configuration already
#    has decide what it checks out and, via root-level checkout rules, what triggers it.
#    Only a configuration with no root at all gets the main root attached, so a freshly
#    created one can check out.
$modules = @(
	@{ Name = 'Chat Interface' },
	@{ Name = 'Code Vector Store' },
	@{ Name = 'SSH' },
	@{ Name = 'TeamCity' },
	@{ Name = 'Web Browsing' },
	@{ Name = 'Web Search' }
)

# The project-scoped locator only sees build types directly under the project, and module
# configurations may live in a sub-project, so match by name across the whole server.
$allBuildTypes = Invoke-TcRest -Method Get -Path '/buildTypes'
foreach ($module in $modules) {
	$name = "Module: $($module.Name)"
	$moduleBt = @($allBuildTypes.buildType) | Where-Object { $_ -and $_.name -eq $name } | Select-Object -First 1
	if (-not $moduleBt) {
		$moduleBt = Invoke-TcRest -Method Post -Path "/projects/id:$ProjectId/buildTypes" -Body (@{ name = $name } | ConvertTo-Json)
		Write-Host "Created build configuration $($moduleBt.id)"
	}
	else {
		Write-Host "Build configuration $($moduleBt.id) already exists."
	}
	$moduleBtId = $moduleBt.id

	Invoke-TcRest -Method Put -Path "/buildTypes/id:$moduleBtId/settings/buildNumberPattern" -Body '1.0.0.%build.counter%' -ContentType 'text/plain' -Accept 'text/plain' | Out-Null
	try {
		Invoke-TcRest -Method Put -Path "/buildTypes/id:$moduleBtId/description" -Body "Compiles the $($module.Name) MCP module against Core on the Linux agents; runs on every push." -ContentType 'text/plain' -Accept 'text/plain' | Out-Null
	}
	catch { }

	$entries = Invoke-TcRest -Method Get -Path "/buildTypes/id:$moduleBtId/vcs-root-entries"
	$attachedRoots = @($entries.'vcs-root-entry') | Where-Object { $_ }
	if (-not $attachedRoots) {
		Invoke-TcRest -Method Post -Path "/buildTypes/id:$moduleBtId/vcs-root-entries" -Body (@{ 'vcs-root' = @{ id = $vcsRoot.id } } | ConvertTo-Json -Depth 5) | Out-Null
	}

	$moduleSteps = @(
		@{ Name = 'Build module'; Content = ('bash ci/steps/linux-build.sh Release "' + $module.Name + '"') }
	)
	$existingSteps = Invoke-TcRest -Method Get -Path "/buildTypes/id:$moduleBtId/steps"
	if ($existingSteps.step) {
		foreach ($s in @($existingSteps.step)) {
			Invoke-TcRest -Method Delete -Path "/buildTypes/id:$moduleBtId/steps/$($s.id)" | Out-Null
		}
	}
	foreach ($s in $moduleSteps) {
		$body = @{
			name = $s.Name
			type = 'simpleRunner'
			properties = @{ property = @(
				@{ name = 'script.content'; value = $s.Content },
				@{ name = 'use.custom.script'; value = 'true' }
			) }
		} | ConvertTo-Json -Depth 6
		Invoke-TcRest -Method Post -Path "/buildTypes/id:$moduleBtId/steps" -Body $body | Out-Null
	}

	# The build counter as a plain integer; the props file rejects the resolved "1.0.0.N".
	$existingParams = Invoke-TcRest -Method Get -Path "/buildTypes/id:$moduleBtId/parameters"
	$stampParam = @($existingParams.property) | Where-Object { $_ -and $_.name -eq 'env.KAEO_BUILD_NUMBER' } | Select-Object -First 1
	$stampBody = @{ name = 'env.KAEO_BUILD_NUMBER'; value = '%build.counter%' } | ConvertTo-Json
	if ($stampParam) {
		Invoke-TcRest -Method Put -Path "/buildTypes/id:$moduleBtId/parameters/env.KAEO_BUILD_NUMBER" -Body $stampBody | Out-Null
	}
	else {
		Invoke-TcRest -Method Post -Path "/buildTypes/id:$moduleBtId/parameters" -Body $stampBody | Out-Null
	}

	# Trigger: build on every push (plain VCS trigger, no quiet period). Root-level checkout
	# rules on the configuration's VCS roots, where present, still narrow what triggers it.
	$triggers = Invoke-TcRest -Method Get -Path "/buildTypes/id:$moduleBtId/triggers"
	if ($triggers.trigger) {
		foreach ($t in @($triggers.trigger)) {
			Invoke-TcRest -Method Delete -Path "/buildTypes/id:$moduleBtId/triggers/$($t.id)" | Out-Null
		}
	}
	Invoke-TcRest -Method Post -Path "/buildTypes/id:$moduleBtId/triggers" -Body (@{
		type = 'vcsTrigger'
		properties = @{ property = @( @{ name = 'quietPeriod'; value = '0' } ) }
	} | ConvertTo-Json -Depth 6) | Out-Null

	# Agent requirement: Linux agents only.
	$reqs = Invoke-TcRest -Method Get -Path "/buildTypes/id:$moduleBtId/agent-requirements"
	if ($reqs.'agent-requirement') {
		foreach ($r in @($reqs.'agent-requirement')) {
			Invoke-TcRest -Method Delete -Path "/buildTypes/id:$moduleBtId/agent-requirements/$($r.id)" | Out-Null
		}
	}
	Invoke-TcRest -Method Post -Path "/buildTypes/id:$moduleBtId/agent-requirements" -Body (@{
		type = 'starts-with'
		properties = @{ property = @(
			@{ name = 'property-name'; value = 'teamcity.agent.jvm.os.name' },
			@{ name = 'property-value'; value = 'Linux' }
		) }
	} | ConvertTo-Json -Depth 6) | Out-Null
}

Write-Host ''
Write-Host 'Provisioning complete.'
Write-Host "  Project:           $TeamCityUrl/admin/editProject.html?projectId=$ProjectId"
Write-Host "  Build config:      $TeamCityUrl/buildConfiguration/$btId"
Write-Host "  Linux build:       $TeamCityUrl/buildConfiguration/$linuxBtId"
Write-Host '  Module builds:     one "Module: <name>" configuration per MCP module'
Write-Host '  Output share root: ' -NoNewline
Write-Host $ShareRoot
Write-Host "  Output subfolder:  $OutputSubfolder"
Write-Host ''
Write-Host 'NOTE: the Windows build configuration requires a Windows agent, and the'
Write-Host 'Linux build requires a Linux agent with the .NET SDK. Until such agents'
Write-Host 'are connected and authorized, builds wait with no compatible agents.'
Write-Host 'See docs/TEAMCITY-CI.md for agent setup instructions.'