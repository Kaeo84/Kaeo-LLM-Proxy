using static Kaeo.LlmProxy.Core.Modules.ModuleField;
using Kaeo.LlmProxy.Core.Modules;

namespace Kaeo.LlmProxy.Module.TeamCity;

/// <summary>
/// Describes the TeamCity settings page for the web dashboard: the connection, the tool toggles,
/// the polling and log limits, and the build types the module is allowed to address.
/// </summary>
/// <remarks>
/// Ranges and choices here mirror the checks in <see cref="IModuleSettingsJson.ApplySettingsJson"/>.
/// The module stays the authority — these are only what the dashboard offers and warns about first.
/// </remarks>
public sealed partial class TeamCityModule : IModuleSettingsSchema
{
    ModuleSettingsSchema IModuleSettingsSchema.GetSettingsSchema() => new()
    {
        Notice = "Changes apply to the next ci_* call; no restart is needed.",
        Groups =
        [
            Group("Connection",
                Text("serverUrl", "Server URL",
                    "The TeamCity base address, e.g. https://ci.example.com. https is required; "
                    + "plain http is accepted only for a loopback address."),
                Credential("credentialName", "Access token credential",
                    "The credential store entry holding your TeamCity access token. The token "
                    + "itself is never stored in these settings."),
                Text("project", "Default project",
                    "Project id used when a call does not name one, e.g. Kaeo_LLM_Proxy.")),

            Group("Tools",
                Bool("statusToolEnabled", "Status tools",
                    "Expose ci_status, ci_builds, ci_build, ci_wait, ci_queue, ci_log and "
                    + "ci_artifacts."),
                Bool("triggerToolEnabled", "Allow triggering builds",
                    "Expose ci_trigger. Off by default: starting a build changes shared "
                    + "infrastructure, so it is opt-in."),
                Bool("provisioningToolEnabled", "Allow changing configuration",
                    "Expose ci_provision, ci_project_create, ci_update, ci_vcs_root_create, "
                    + "ci_step_add, ci_parameter_set, ci_trigger_add, ci_artifacts_set and "
                    + "ci_delete. Off by default: these create and edit projects and build settings "
                    + "on the server, which is a wider footprint than running a build. ci_projects "
                    + "and ci_config stay read-only and follow the status tools.")),

            Group("Limits",
                Int("timeoutSeconds", "Request timeout (seconds)", 5, 300,
                    "How long a single TeamCity request may take."),
                Int("maxWaitSeconds", "Maximum wait (seconds)", 30, 3600,
                    "Longest ci_wait may block, whatever the caller asks for."),
                Int("logTailLines", "Log tail (lines)", 50, 5000,
                    "Trailing log lines ci_log returns when the caller does not ask for a window."),
                Int("maxLogBytes", "Maximum log read (bytes)", 10_000, 2_000_000,
                    "Most of any one build log ci_log reads. A longer log is cut short and the "
                    + "response says so; it is not an error."),
                Int("maxArtifactBytes", "Maximum artifact read (bytes)", 1_000, 2_000_000,
                    "Most of any one artifact file ci_artifacts returns. Application logs published "
                    + "as artifacts are cut short at this size and the response says so.")),

            Group("Builds",
                Records("buildTypes", "Known build types", "name",
                    "Names a model may use instead of a build type id. Leave the list empty to "
                    + "allow any build type id in the default project.",
                    addLabel: "Add build type", itemKeyImmutable: true,
                    fields: [
                        Text("id", "Build type id",
                            "TeamCity's build type id, e.g. Kaeo_LlmProxy_Build. Cannot be changed "
                            + "after the row is created."),
                        Text("name", "Display name", null, "Build"),
                        Text("project", "Project id", "Optional owning project."),
                    ])),
        ],
    };
}
