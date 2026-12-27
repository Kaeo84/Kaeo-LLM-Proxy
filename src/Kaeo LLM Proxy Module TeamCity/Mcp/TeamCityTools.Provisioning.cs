using System.ComponentModel;
using System.Text;
using Kaeo.LlmProxy.Module.TeamCity.Core;
using ModelContextProtocol.Server;

namespace Kaeo.LlmProxy.Module.TeamCity.Mcp;

/// <summary>
/// The configuration side of the TeamCity tools: reading a build's definition and creating or
/// editing projects, VCS roots, build configurations, steps, triggers, parameters and artifacts.
/// </summary>
/// <remarks>
/// Everything here writes to shared infrastructure, so all of it is behind the module's
/// "Allow changing configuration" switch and says so when it is off, rather than failing obscurely.
/// The read tools (<c>ci_projects</c>, <c>ci_config</c>) follow the status tools' switch instead, so
/// a model can inspect a server it is not allowed to change.
/// </remarks>
internal sealed partial class TeamCityTools
{
    [McpServerTool(Name = "ci_projects"), Description(
        "Lists the projects on the TeamCity server as JSON with their ids and parents. Use this to "
        + "find the project id to build under, or to confirm a project exists before provisioning.")]
    public Task<string> ProjectsAsync(
        [Description("Only list the direct sub-projects of this project id. Optional; omit for every project.")]
        string? parent = null,
        CancellationToken cancellationToken = default)
        => RunAsync(async (settings, client) =>
        {
            TeamCityProvisioner provisioner = new(client);
            string json = await provisioner.ListProjectsAsync(parent, cancellationToken).ConfigureAwait(false);
            return "TeamCity projects:" + Environment.NewLine + json;
        }, DisabledMessage);

    [McpServerTool(Name = "ci_config"), Description(
        "Returns one build configuration's full definition as JSON: parameters, VCS roots and their "
        + "checkout rules, steps with the ids needed to change them, triggers, artifact rules, agent "
        + "requirements and settings such as the build number pattern. Read this before changing "
        + "configuration so the ids and current values are known.")]
    public Task<string> ConfigAsync(
        [Description("Build name or build type id to describe.")] string build,
        CancellationToken cancellationToken = default)
        => RunAsync(async (settings, client) =>
        {
            string? buildTypeId = _service.ResolveBuildType(settings, build, out string resolveError);
            if (buildTypeId is null) return resolveError;

            TeamCityProvisioner provisioner = new(client);
            string json = await provisioner
                .DescribeBuildTypeAsync(buildTypeId!, cancellationToken).ConfigureAwait(false);
            return $"Definition of {buildTypeId}:" + Environment.NewLine + json;
        }, DisabledMessage);

    [McpServerTool(Name = "ci_provision"), Description(
        "Creates a complete TeamCity build configuration in one call: an optional new sub-project, a "
        + "Git VCS root, the build configuration, its checkout rules, parameters, build steps, "
        + "artifact publishing, a VCS trigger, an agent OS requirement and a build number pattern. "
        + "Disabled unless \"Allow changing configuration\" is switched on in the module settings. "
        + "Reports every id it created; if a later stage fails, what already exists is still listed "
        + "so it can be finished by hand or removed with ci_delete.")]
    public Task<string> ProvisionAsync(
        [Description("Name for the new build configuration, e.g. \"Module: Web Search\".")] string name,
        [Description("Git repository URL to check out, e.g. https://github.com/owner/repo.git.")] string gitUrl,
        [Description("Project id to create the build in. Optional; defaults to the configured project.")]
        string? project = null,
        [Description("Create a new sub-project with this name under the project and put the build inside it. Optional.")]
        string? projectName = null,
        [Description("Explicit build type id. Optional; TeamCity derives one from the name when omitted.")]
        string? buildId = null,
        [Description("Branch to build, e.g. main. Optional; defaults to main.")] string? branch = null,
        [Description("Checkout rules limiting the working copy, e.g. \"+:src/**\". Optional.")]
        string? checkoutRules = null,
        [Description("Build parameters as name=value entries, e.g. \"env.KAEO_BUILD_NUMBER=%build.counter%\". Optional.")]
        string[]? parameter = null,
        [Description("Build steps as a JSON array of objects: [{\"name\":\"Build\",\"command\":\"bash ci/build.sh\"}]. "
            + "For a non-command-line runner use {\"name\":\"…\",\"type\":\"…\",\"property\":[\"key=value\"]}. Optional.")]
        string? steps = null,
        [Description("Artifact publishing paths, e.g. \"src/bin/Release=>Kaeo LLM Proxy\". Optional.")]
        string? artifactPaths = null,
        [Description("Trigger as a JSON object, e.g. {\"type\":\"vcsTrigger\",\"quietPeriod\":\"0\"}. "
            + "Pass \"none\" to create no trigger. Optional; defaults to a VCS trigger on the branch.")]
        string? trigger = null,
        [Description("Restrict the build to agents running one OS: \"linux\" or \"windows\". Optional.")]
        string? runsOn = null,
        [Description("Build number pattern, e.g. \"1.0.0.%build.counter%\". Optional.")]
        string? buildNumberPattern = null,
        CancellationToken cancellationToken = default)
        => RunAsync(async (settings, client) =>
        {
            if (!settings.ProvisioningToolEnabled) return ProvisioningDisabledMessage;

            if (string.IsNullOrWhiteSpace(name)) return "A name for the build configuration is required.";
            if (string.IsNullOrWhiteSpace(gitUrl)) return "A Git repository URL is required.";

            string scope = _service.ResolveProject(settings, project, out string projectError);
            if (scope.Length == 0) return projectError;

            // Parsed before anything is created, so a malformed argument cannot leave half a configuration behind.
            IReadOnlyList<KeyValuePair<string, string>> parameters;
            IReadOnlyList<TeamCityStepSpec> stepSpecs;
            TeamCityTriggerSpec? triggerSpec;
            try
            {
                parameters = TeamCityProvisioner.ParseParameters(parameter);
                stepSpecs = TeamCityProvisioner.ParseSteps(steps);
                triggerSpec = TeamCityProvisioner.ParseTrigger(trigger);
            }
            catch (TeamCityException ex)
            {
                return ex.Message;
            }

            bool noTrigger = string.Equals(trigger, "none", StringComparison.OrdinalIgnoreCase);
            string branchSpec = NormalizeBranch(branch);
            TeamCityProvisioner provisioner = new(client);
            List<string> created = [];

            try
            {
                if (!string.IsNullOrWhiteSpace(projectName))
                {
                    string child = await provisioner
                        .CreateProjectAsync(projectName!.Trim(), scope, null, cancellationToken)
                        .ConfigureAwait(false);
                    created.Add($"project {child}");
                    scope = child;
                }

                string root = await provisioner.CreateVcsRootAsync(
                    scope, name.Trim() + " sources", gitUrl.Trim(), branchSpec, null, null, cancellationToken)
                    .ConfigureAwait(false);
                created.Add($"VCS root {root}");

                string buildTypeId = await provisioner
                    .CreateBuildTypeAsync(scope, name.Trim(), buildId, null, cancellationToken)
                    .ConfigureAwait(false);
                created.Add($"build configuration {buildTypeId}");

                await provisioner.AttachVcsRootAsync(buildTypeId, root, checkoutRules, cancellationToken)
                    .ConfigureAwait(false);
                created.Add("VCS root entry" + (string.IsNullOrWhiteSpace(checkoutRules)
                    ? string.Empty
                    : $" (checkout rules {checkoutRules})"));

                foreach (KeyValuePair<string, string> entry in parameters)
                {
                    await provisioner.SetParameterAsync(buildTypeId, entry.Key, entry.Value, cancellationToken)
                        .ConfigureAwait(false);
                    created.Add($"parameter {entry.Key}");
                }

                foreach (TeamCityStepSpec step in stepSpecs)
                {
                    string stepId = await provisioner.AddStepAsync(buildTypeId, step, cancellationToken)
                        .ConfigureAwait(false);
                    created.Add($"step {stepId} ({step.Name})");
                }

                if (!string.IsNullOrWhiteSpace(artifactPaths))
                {
                    await provisioner.SetArtifactPathsAsync(buildTypeId, artifactPaths!, cancellationToken)
                        .ConfigureAwait(false);
                    created.Add("artifact publishing");
                }

                if (!noTrigger)
                {
                    TeamCityTriggerSpec spec = triggerSpec
                        ?? new TeamCityTriggerSpec { BranchFilter = branchSpec, QuietPeriodSeconds = "0" };
                    string triggerId = await provisioner.AddTriggerAsync(buildTypeId, spec, cancellationToken)
                        .ConfigureAwait(false);
                    created.Add($"trigger {triggerId}");
                }

                string os = (runsOn ?? string.Empty).Trim().ToLowerInvariant();
                if (os is "linux" or "windows")
                {
                    string value = os == "linux" ? "Linux" : "Windows";
                    await provisioner.AddAgentRequirementAsync(
                        buildTypeId, "contains", "teamcity.agent.jvm.os.name", value, cancellationToken)
                        .ConfigureAwait(false);
                    created.Add($"agent requirement: OS contains {value}");
                }
                else if (os.Length > 0 && os is not "none" and not "any")
                {
                    created.Add($"agent requirement skipped — runsOn '{runsOn}' is not recognised");
                }

                if (!string.IsNullOrWhiteSpace(buildNumberPattern))
                {
                    await provisioner.SetSettingAsync(
                        buildTypeId, "buildNumberPattern", buildNumberPattern!, cancellationToken)
                        .ConfigureAwait(false);
                    created.Add($"build number pattern {buildNumberPattern}");
                }

                StringBuilder output = new();
                output.AppendLine($"Created '{name.Trim()}' ({buildTypeId}) in project {scope}.");
                output.AppendLine();
                foreach (string entry in created) output.AppendLine($"- {entry}");
                output.AppendLine();
                output.Append("Run it with ci_trigger build=\"").Append(buildTypeId)
                    .Append("\", or review it with ci_config.");
                return output.ToString().TrimEnd();
            }
            catch (TeamCityException ex)
            {
                StringBuilder output = new();
                output.Append("TeamCity: ").AppendLine(ex.Message);
                if (created.Count > 0)
                {
                    output.AppendLine();
                    output.AppendLine("Created before the failure. Either finish the remaining stages with "
                        + "ci_step_add / ci_parameter_set / ci_trigger_add, or remove these with ci_delete "
                        + "and start again:");
                    foreach (string entry in created) output.AppendLine($"- {entry}");
                }

                return output.ToString().TrimEnd();
            }
        }, DisabledMessage);

    [McpServerTool(Name = "ci_project_create"), Description(
        "Creates a TeamCity project. Disabled unless \"Allow changing configuration\" is switched on "
        + "in the module settings. Returns the new project's id, which is what later calls address it "
        + "by — TeamCity derives it from the name, so it is not necessarily the name that was typed.")]
    public Task<string> ProjectCreateAsync(
        [Description("Display name of the new project.")] string name,
        [Description("Parent project id. Optional; defaults to the configured project.")] string? parent = null,
        [Description("Explicit project id. Optional; TeamCity derives one from the name when omitted.")]
        string? externalId = null,
        CancellationToken cancellationToken = default)
        => RunAsync(async (settings, client) =>
        {
            if (!settings.ProvisioningToolEnabled) return ProvisioningDisabledMessage;
            if (string.IsNullOrWhiteSpace(name)) return "A project name is required.";

            string scope = _service.ResolveProject(settings, parent, out string projectError);
            if (scope.Length == 0) return projectError;

            TeamCityProvisioner provisioner = new(client);
            string created = await provisioner
                .CreateProjectAsync(name.Trim(), scope, externalId, cancellationToken).ConfigureAwait(false);

            return $"Created the project '{name.Trim()}' with id {created} under {scope}.";
        }, DisabledMessage);

    [McpServerTool(Name = "ci_vcs_root_create"), Description(
        "Creates a Git VCS root in a project and optionally attaches it to a build configuration. "
        + "Disabled unless \"Allow changing configuration\" is switched on in the module settings.")]
    public Task<string> VcsRootCreateAsync(
        [Description("Name for the VCS root.")] string name,
        [Description("Git repository URL.")] string gitUrl,
        [Description("Project id to own the root. Optional; defaults to the configured project.")]
        string? project = null,
        [Description("Branch to build, e.g. main. Optional; defaults to main.")] string? branch = null,
        [Description("Checkout rules for the root, e.g. \"+:src/**\". Optional.")]
        string? checkoutRules = null,
        [Description("Build name or build type id to attach the new root to. Optional.")] string? build = null,
        CancellationToken cancellationToken = default)
        => RunAsync(async (settings, client) =>
        {
            if (!settings.ProvisioningToolEnabled) return ProvisioningDisabledMessage;
            if (string.IsNullOrWhiteSpace(name)) return "A VCS root name is required.";
            if (string.IsNullOrWhiteSpace(gitUrl)) return "A Git repository URL is required.";

            string scope = _service.ResolveProject(settings, project, out string projectError);
            if (scope.Length == 0) return projectError;

            TeamCityProvisioner provisioner = new(client);
            string root = await provisioner.CreateVcsRootAsync(
                scope, name.Trim(), gitUrl.Trim(), NormalizeBranch(branch), checkoutRules, null, cancellationToken)
                .ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(build))
                return $"Created the VCS root '{name.Trim()}' with id {root} in {scope}.";

            string? buildTypeId = _service.ResolveBuildType(settings, build, out string resolveError);
            if (buildTypeId is null) return resolveError;

            await provisioner.AttachVcsRootAsync(buildTypeId!, root, checkoutRules, cancellationToken)
                .ConfigureAwait(false);
            return $"Created the VCS root '{name.Trim()}' with id {root} in {scope} and attached it to {buildTypeId}.";
        }, DisabledMessage);

    [McpServerTool(Name = "ci_step_add"), Description(
        "Adds a build step to a build configuration and returns the step id. Disabled unless \"Allow "
        + "changing configuration\" is switched on in the module settings. Use ci_config first to see "
        + "what steps the build already has.")]
    public Task<string> StepAddAsync(
        [Description("Build name or build type id to change.")] string build,
        [Description("Name for the step, e.g. \"Build module\".")] string name,
        [Description("Shell command for the step, run by TeamCity's command-line runner.")]
        string? command = null,
        [Description("Runner type for a non-command-line step. Leave unset when using command.")]
        string? type = null,
        [Description("Runner properties as name=value entries, for a step given by type. Optional.")]
        string[]? property = null,
        CancellationToken cancellationToken = default)
        => RunAsync(async (settings, client) =>
        {
            if (!settings.ProvisioningToolEnabled) return ProvisioningDisabledMessage;
            if (string.IsNullOrWhiteSpace(name)) return "A step name is required.";
            if (string.IsNullOrWhiteSpace(command) && string.IsNullOrWhiteSpace(type))
                return "Give either a command for a command-line step or a runner type.";

            string? buildTypeId = _service.ResolveBuildType(settings, build, out string resolveError);
            if (buildTypeId is null) return resolveError;

            IReadOnlyList<KeyValuePair<string, string>> properties;
            try
            {
                properties = TeamCityProvisioner.ParseParameters(property);
            }
            catch (TeamCityException ex)
            {
                return ex.Message;
            }

            TeamCityProvisioner provisioner = new(client);
            string stepId = await provisioner.AddStepAsync(buildTypeId!, new TeamCityStepSpec
            {
                Name = name.Trim(),
                Command = command,
                Type = type,
                Properties = properties,
            }, cancellationToken).ConfigureAwait(false);

            return $"Added the step '{name.Trim()}' with id {stepId} to {buildTypeId}.";
        }, DisabledMessage);

    [McpServerTool(Name = "ci_parameter_set"), Description(
        "Creates or updates a parameter on a build configuration, or removes one. Parameters are how a "
        + "build is given values, including the env.* parameters a build script reads. Disabled unless "
        + "\"Allow changing configuration\" is switched on in the module settings.")]
    public Task<string> ParameterSetAsync(
        [Description("Build name or build type id to change.")] string build,
        [Description("Parameter name, e.g. \"env.KAEO_BUILD_NUMBER\".")] string name,
        [Description("Value to set. May contain TeamCity references such as %build.counter%. Required unless remove is true.")]
        string? value = null,
        [Description("Set true to delete the parameter instead of setting it.")] bool remove = false,
        CancellationToken cancellationToken = default)
        => RunAsync(async (settings, client) =>
        {
            if (!settings.ProvisioningToolEnabled) return ProvisioningDisabledMessage;
            if (string.IsNullOrWhiteSpace(name)) return "A parameter name is required.";
            if (!remove && value is null)
                return $"A value is required to set '{name}'. Pass remove=true to delete it instead.";

            string? buildTypeId = _service.ResolveBuildType(settings, build, out string resolveError);
            if (buildTypeId is null) return resolveError;

            TeamCityProvisioner provisioner = new(client);
            if (remove)
            {
                await provisioner.RemoveParameterAsync(buildTypeId!, name.Trim(), cancellationToken)
                    .ConfigureAwait(false);
                return $"Removed the parameter '{name.Trim()}' from {buildTypeId}.";
            }

            await provisioner.SetParameterAsync(buildTypeId!, name.Trim(), value!, cancellationToken)
                .ConfigureAwait(false);
            return $"Set {name.Trim()}={value} on {buildTypeId}.";
        }, DisabledMessage);

    [McpServerTool(Name = "ci_trigger_add"), Description(
        "Adds a trigger to a build configuration — a VCS trigger by default, so pushes to the branch "
        + "start a build. Disabled unless \"Allow changing configuration\" is switched on in the module "
        + "settings. This is separate from ci_trigger, which runs a build once.")]
    public Task<string> TriggerAddAsync(
        [Description("Build name or build type id to change.")] string build,
        [Description("Trigger type. Optional; defaults to vcsTrigger.")] string? type = null,
        [Description("Branch spec a VCS trigger watches, e.g. main or refs/heads/main. Optional.")]
        string? branch = null,
        [Description("Seconds of quiet before a push is built. Optional; defaults to 0.")]
        string? quietPeriod = null,
        [Description("Extra trigger properties as name=value entries. Optional.")]
        string[]? property = null,
        CancellationToken cancellationToken = default)
        => RunAsync(async (settings, client) =>
        {
            if (!settings.ProvisioningToolEnabled) return ProvisioningDisabledMessage;

            string? buildTypeId = _service.ResolveBuildType(settings, build, out string resolveError);
            if (buildTypeId is null) return resolveError;

            IReadOnlyList<KeyValuePair<string, string>> properties;
            try
            {
                properties = TeamCityProvisioner.ParseParameters(property);
            }
            catch (TeamCityException ex)
            {
                return ex.Message;
            }

            TeamCityProvisioner provisioner = new(client);
            string triggerType = string.IsNullOrWhiteSpace(type) ? "vcsTrigger" : type!.Trim();
            string triggerId = await provisioner.AddTriggerAsync(buildTypeId!, new TeamCityTriggerSpec
            {
                Type = triggerType,
                BranchFilter = string.IsNullOrWhiteSpace(branch) ? null : NormalizeBranch(branch),
                QuietPeriodSeconds = quietPeriod,
                Properties = properties,
            }, cancellationToken).ConfigureAwait(false);

            return $"Added a {triggerType} trigger with id {triggerId} to {buildTypeId}.";
        }, DisabledMessage);

    [McpServerTool(Name = "ci_artifacts_set"), Description(
        "Sets the paths a build publishes as artifacts, replacing whatever it published before. "
        + "Disabled unless \"Allow changing configuration\" is switched on in the module settings. "
        + "Paths use TeamCity's \"source=>destination\" form, one per line.")]
    public Task<string> ArtifactsSetAsync(
        [Description("Build name or build type id to change.")] string build,
        [Description("Artifact paths, e.g. \"src/bin/Release=>Kaeo LLM Proxy\". Pass an empty string to stop publishing.")]
        string paths,
        CancellationToken cancellationToken = default)
        => RunAsync(async (settings, client) =>
        {
            if (!settings.ProvisioningToolEnabled) return ProvisioningDisabledMessage;

            string? buildTypeId = _service.ResolveBuildType(settings, build, out string resolveError);
            if (buildTypeId is null) return resolveError;

            TeamCityProvisioner provisioner = new(client);
            await provisioner.SetArtifactPathsAsync(buildTypeId!, paths ?? string.Empty, cancellationToken)
                .ConfigureAwait(false);

            return string.IsNullOrWhiteSpace(paths)
                ? $"Stopped artifact publishing on {buildTypeId}."
                : $"{buildTypeId} now publishes: {paths.Replace("\n", ", ").Trim()}";
        }, DisabledMessage);

    [McpServerTool(Name = "ci_delete"), Description(
        "Deletes TeamCity configuration: a project, a build configuration, a VCS root, or one step or "
        + "trigger of a build configuration. Permanent and irreversible — confirm the id with ci_config "
        + "or ci_projects first. Deleting a project removes everything inside it. Disabled unless "
        + "\"Allow changing configuration\" is switched on in the module settings.")]
    public Task<string> DeleteAsync(
        [Description("What to delete: \"project\", \"build\", \"vcsRoot\", \"step\" or \"trigger\".")] string kind,
        [Description("Id to delete. For a step or trigger this is the sub-resource id shown by ci_config, e.g. RUNNER_12.")]
        string id,
        [Description("Build the step or trigger belongs to (name or build type id). Required for kind \"step\" and \"trigger\".")]
        string? build = null,
        CancellationToken cancellationToken = default)
        => RunAsync(async (settings, client) =>
        {
            if (!settings.ProvisioningToolEnabled) return ProvisioningDisabledMessage;
            if (string.IsNullOrWhiteSpace(id)) return "An id is required.";

            TeamCityProvisioner provisioner = new(client);
            string what = kind.Trim().ToLowerInvariant();

            switch (what)
            {
                case "project":
                    await provisioner.DeleteProjectAsync(id.Trim(), cancellationToken).ConfigureAwait(false);
                    return $"Deleted the project {id.Trim()} and everything under it.";

                case "build":
                    await provisioner.DeleteBuildTypeAsync(id.Trim(), cancellationToken).ConfigureAwait(false);
                    return $"Deleted the build configuration {id.Trim()}.";

                case "vcsroot":
                    await provisioner.DeleteVcsRootAsync(id.Trim(), cancellationToken).ConfigureAwait(false);
                    return $"Deleted the VCS root {id.Trim()}.";

                case "step":
                case "trigger":
                {
                    if (string.IsNullOrWhiteSpace(build))
                        return $"kind \"{what}\" needs the build the {what} belongs to.";

                    string? buildTypeId = _service.ResolveBuildType(settings, build, out string resolveError);
                    if (buildTypeId is null) return resolveError;

                    if (what == "step")
                        await provisioner.RemoveStepAsync(buildTypeId!, id.Trim(), cancellationToken).ConfigureAwait(false);
                    else
                        await provisioner.RemoveTriggerAsync(buildTypeId!, id.Trim(), cancellationToken).ConfigureAwait(false);

                    return $"Deleted the {what} {id.Trim()} from {buildTypeId}.";
                }

                default:
                    return $"'{kind}' is not something this tool can delete. Use \"project\", \"build\", "
                        + "\"vcsRoot\", \"step\" or \"trigger\".";
            }
        }, DisabledMessage);
}
