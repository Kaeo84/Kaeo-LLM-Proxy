import jetbrains.buildServer.configs.kotlin.BuildType
import jetbrains.buildServer.configs.kotlin.FailureAction
import jetbrains.buildServer.configs.kotlin.Project
import jetbrains.buildServer.configs.kotlin.RelativeId
import jetbrains.buildServer.configs.kotlin.ReuseBuilds
import jetbrains.buildServer.configs.kotlin.buildSteps.script
import jetbrains.buildServer.configs.kotlin.triggers.vcs
import jetbrains.buildServer.configs.kotlin.vcs.GitVcsRoot

/**
 * Kaeo LLM Proxy build chain.
 *
 *   Build           Windows: build -> test -> publish -> stage to the build-output share
 *   Build (Linux)   headless host only, the compile check for the non-Windows path
 *   Module: <name>  one configuration per MCP module, triggered only by its own paths
 *   Container Image image -> smoke test -> push to the Gitea registry
 *
 * This mirrors what is live on teamcity.kaeo.us, but it is not the source of truth yet:
 * versioned settings is disabled on the project, so editing this file changes nothing
 * until it is switched on. See docs/TEAMCITY-CI.md, section "Kotlin DSL".
 *
 * IDs are relative to the project they are declared in, so they resolve to the same
 * absolute identifiers the server already uses (KaeoLlmProxy_Build,
 * KaeoLlmProxy_Modules_ModuleSSH, ...) and enabling versioned settings will not fork the
 * existing build history.
 *
 * Parameters owned by _Root (teamcity.output.share, stage.keepVersions, env.SHARE_USER,
 * env.SHARE_PASSWORD) are deliberately absent here and stay inherited.
 */
version = "2026.03"

private const val REPO_URL = "https://github.com/Kaeo84/Kaeo-LLM-Proxy.git"

/**
 * Everything a module build needs to compile: the module itself, the three projects it
 * references, the shared build/version props, and the ci scripts it invokes.
 *
 * These rules belong on the VCS root, not on the build type checkout entry. Root level
 * rules filter which changes trigger a build while still checking out the whole tree;
 * entry level rules would starve linux-build.sh of ci/ and Core.
 */
private fun moduleCheckoutRules(moduleDir: String) = """
    +:$moduleDir/**
    +:src/Kaeo LLM Proxy Core/**
    +:src/Kaeo LLM Proxy Infrastructure/**
    +:src/Kaeo LLM Proxy Services/**
    +:src/ModuleBuild.targets
    +:src/Version.props
    +:Directory.Build.props
    +:Directory.Packages.props
    +:global.json
    +:.editorconfig
    +:ci/**
""".trimIndent()

/** A VCS root scoped to one module plus everything that module compiles against. */
class ModulePathsRoot(idPart: String, displayName: String, moduleDir: String) : GitVcsRoot({
    id = RelativeId("KaeoLlmProxy${idPart}Paths")
    name = "Kaeo LLM Proxy ($displayName paths)"
    url = REPO_URL
    branch = "refs/heads/main"
    branchSpec = "+:refs/heads/main"
    authMethod = anonymous()
    param("ignoreKnownHosts", "true")
    param("checkoutRules", moduleCheckoutRules(moduleDir))
})

object MainRepo : GitVcsRoot({
    id = RelativeId("KaeoLlmProxyRefsHeadsMain")
    name = "Kaeo LLM Proxy (refs/heads/main)"
    url = REPO_URL
    branch = "refs/heads/main"
    branchSpec = "+:refs/heads/main"
    authMethod = anonymous()
    param("ignoreKnownHosts", "true")
    param("useAlternates", "true")
})

object ChatInterfacePaths : ModulePathsRoot("ChatInterface", "Chat Interface", "src/Kaeo LLM Proxy Module Chat Interface")
object CodeVectorStorePaths : ModulePathsRoot("CodeVectorStore", "Code Vector Store", "src/Kaeo LLM Proxy Module Code Vector Store")
object SshPaths : ModulePathsRoot("Ssh", "SSH", "src/Kaeo LLM Proxy Module SSH")
object TeamCityPaths : ModulePathsRoot("TeamCity", "TeamCity", "src/Kaeo LLM Proxy Module TeamCity")
object WebBrowsingPaths : ModulePathsRoot("WebBrowsing", "Web Browsing", "src/Kaeo LLM Proxy Module Web Browsing")
object WebSearchPaths : ModulePathsRoot("WebSearch", "Web Search", "src/Kaeo LLM Proxy Module Web Search")

/**
 * Builds one module DLL against the shared Core/Infrastructure/Services sources.
 *
 * Modules are deliberately optional: the tray and headless hosts load them off disk at
 * runtime, so installing none of them still yields a working proxy. Each module therefore
 * gets its own configuration and its own pass/fail signal instead of hiding inside a
 * single monolithic build.
 */
class ModuleBuild(buildTypeId: String, displayName: String, root: ModulePathsRoot) : BuildType({
    id(RelativeId(buildTypeId))
    name = "Module: $displayName"
    description = "Compiles the $displayName MCP module against Core on the Linux agents."

    vcs { root(root) }

    // The same shape as every other configuration here, so the number in the build list is
    // the number the DLL reports. Without a pattern the build number is the bare counter
    // ("4") while the assembly silently carries something else entirely.
    //
    // That silent something else was the actual defect. Directory.Build.props only accepts a
    // plain integer for the revision and otherwise falls back to days-since-2024-01-01, so an
    // unstamped module came out as 1.0.0.1091 -- *newer* than the deployed host. A module
    // compiles Core through its own ProjectReference, so it carried a reference to a Core
    // version the host did not have; ModuleAssemblyLoadContext.Load treats an older host copy
    // as a downgrade, refuses to unify with it, and loads the module's own Core, which gives
    // a second IKaeoModule identity the host's IsAssignableFrom check then rejects.
    //
    // A module's own counter is used rather than the host build's because it stays well below
    // the host's (a module rebuilds only when its own files change) and unification only
    // requires the host to be at least as new as the version the module was compiled against.
    buildNumberPattern = "1.0.0.%build.counter%"

    requirements { startsWith("teamcity.agent.jvm.os.name", "Linux") }

    triggers { vcs { quietPeriod = 0 } }

    params {
        // TeamCity's own BUILD_NUMBER is the resolved "1.0.0.4", which the props file rejects
        // as not-a-plain-integer, so the counter has to be handed over explicitly.
        param("env.KAEO_BUILD_NUMBER", "%build.counter%")
    }

    steps {
        script {
            name = "Build $displayName module"
            scriptContent = "bash ci/steps/linux-build.sh Release \"$displayName\""
        }
    }
})

object Build : BuildType({
    name = "Build"
    description = "Build on every push to main; stages distributables to the TeamCity build-output share."

    vcs { root(MainRepo) }

    requirements { startsWith("teamcity.agent.jvm.os.name", "Windows") }

    triggers { vcs { quietPeriod = 0 } }

    artifactRules = """
        artifacts/publish/tray/** => Kaeo LLM Proxy %build.number% win-x64.zip
        artifacts/publish/headless/** => Kaeo LLM Proxy Headless %build.number% win-x64.zip
        artifacts/publish/headless-linux-x64/** => Kaeo LLM Proxy Headless %build.number% linux-x64.tar.gz
        artifacts/publish/modules/**/*.kaeomod => modules
        artifacts/test-results/*.trx => test-results
        artifacts/BUILD-INFO.txt => BUILD-INFO.txt
    """.trimIndent()

    steps {
        script {
            name = "Build"
            scriptContent = "powershell -NoProfile -ExecutionPolicy Bypass -File ci\\steps\\build.ps1 -BuildNumber %build.counter%"
        }
        script {
            name = "Test"
            scriptContent = "powershell -NoProfile -ExecutionPolicy Bypass -File ci\\steps\\test.ps1"
        }
        script {
            name = "Publish"
            // -IncludeModulePackages emits an upload-ready .kaeomod per module under
            // artifacts\publish\modules, which "Stage to output share" ships in the same
            // versioned folder as the host archives.
            scriptContent = "powershell -NoProfile -ExecutionPolicy Bypass -File ci\\steps\\publish.ps1 -BuildNumber %build.counter% -IncludeModulePackages"
        }
        script {
            name = "Stage to output share"
            scriptContent = "powershell -NoProfile -ExecutionPolicy Bypass -File ci\\steps\\stage-output.ps1" +
                " -ShareRoot \"%teamcity.output.share%\" -Subfolder \"%output.subfolder%\"" +
                " -BuildNumber %build.number% -AgentName \"%teamcity.agent.name%\" -KeepVersions %stage.keepVersions%"
        }
    }
})

object BuildLinux : BuildType({
    name = "Build (Linux)"
    description = "Cross-platform compile check for the headless host on the Linux agents; runs on every push."

    vcs { root(MainRepo) }

    requirements { startsWith("teamcity.agent.jvm.os.name", "Linux") }

    triggers { vcs { quietPeriod = 0 } }

    steps {
        script {
            name = "Build (cross-platform)"
            // "host" and not "all": the six modules have their own configurations under
            // Kaeo LLM Proxy Projects, so this build only has to prove the host compiles on
            // Linux. One restore instead of seven also means far less contention on the
            // NuGet cache the two Linux agents share.
            //
            // The counter is passed for the same reason Container Image passes it: without it
            // the host DLLs are stamped with the date-derived revision instead of the build
            // number shown next to them.
            scriptContent = "KAEO_BUILD_NUMBER=%build.counter% bash ci/steps/linux-build.sh Release host"
        }
    }
})

object ContainerImage : BuildType({
    name = "Container Image"
    description = "Builds and smoke-tests the Debian container image, then pushes it to the Gitea registry. Runs when Build (Linux) succeeds. Does not deploy anything."

    vcs { root(MainRepo) }

    requirements {
        startsWith("teamcity.agent.jvm.os.name", "Linux")
        contains("env.container", "podman")
    }

    triggers { vcs { quietPeriod = 0 } }

    dependencies {
        snapshot(BuildLinux) {
            synchronizeRevisions = true
            reuseBuilds = ReuseBuilds.ANY
            onDependencyFailure = FailureAction.FAIL_TO_START
            onDependencyCancel = FailureAction.FAIL_TO_START
            runOnSameAgent = false
            // The live server also sets take-started-build-with-same-revisions=true on this
            // dependency (applied over REST by scripts/setup-teamcity.ps1, which is what
            // actually provisioned it). Without it the image chain starts a *second*
            // Build (Linux) at the same revision, so every push pays for the cross-platform
            // compile twice. This DSL has no property for it that survives verification, so
            // it is deliberately not guessed here: re-apply the property after enabling
            // versioned settings, or this configuration silently regresses.
        }
    }

    params {
        // The image carries every module DLL but registers none of them: the MCP endpoint
        // stays off until the user enables it in settings.
        param("env.BUNDLE_MODULES", "all")
        param("env.IMAGE", "git.kaeo.us/robnchad/kaeo-llm-proxy")
        param("env.REGISTRY_USER", "chad")
        // A TeamCity "Token" parameter. The real value is credentialsJSON:<uuid>, a pointer
        // into the server credential store; that uuid is not readable over REST and must not
        // be invented here. After versioned settings is switched on, re-enter the token once
        // on Container Image > Parameters and let TeamCity commit the true reference over
        // this placeholder, otherwise image pushes fail authentication.
        param("env.REGISTRY_TOKEN", "credentialsJSON:REPLACE_WITH_STORED_CREDENTIAL_ID")
    }

    steps {
        script {
            name = "Build image"
            scriptContent = "KAEO_BUILD_NUMBER=%build.counter% bash ci/steps/image.sh"
        }
        script {
            name = "Smoke test"
            scriptContent = "bash ci/steps/smoke.sh"
        }
        script {
            name = "Publish to registry"
            scriptContent = "bash ci/steps/publish-image.sh"
        }
    }
})

object Modules : Project({
    id("Modules")
    name = "Kaeo LLM Proxy Projects"
    description = "One build configuration per optional MCP module. A module rebuilds only when its own sources, or something it compiles against, change."

    vcsRoot(ChatInterfacePaths)
    vcsRoot(CodeVectorStorePaths)
    vcsRoot(SshPaths)
    vcsRoot(TeamCityPaths)
    vcsRoot(WebBrowsingPaths)
    vcsRoot(WebSearchPaths)

    buildType(ModuleBuild("ModuleChatInterface", "Chat Interface", ChatInterfacePaths))
    buildType(ModuleBuild("ModuleCodeVectorStore", "Code Vector Store", CodeVectorStorePaths))
    buildType(ModuleBuild("ModuleSSH", "SSH", SshPaths))
    buildType(ModuleBuild("ModuleTeamCity", "TeamCity", TeamCityPaths))
    buildType(ModuleBuild("ModuleWebBrowsing", "Web Browsing", WebBrowsingPaths))
    buildType(ModuleBuild("ModuleWebSearch", "Web Search", WebSearchPaths))
})

project {
    params {
        param("output.subfolder", "Kaeo LLM Proxy")
    }

    vcsRoot(MainRepo)

    buildType(Build)
    buildType(BuildLinux)
    buildType(ContainerImage)

    subProject(Modules)
}