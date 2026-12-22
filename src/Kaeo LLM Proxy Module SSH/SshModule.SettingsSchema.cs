using static Kaeo.LlmProxy.Core.Modules.ModuleField;
using Kaeo.LlmProxy.Core.Modules;

namespace Kaeo.LlmProxy.Module.Ssh;

/// <summary>
/// Describes the SSH settings page for the web dashboard: the tool toggles, limits and guardrails,
/// plus the stored connections the WinForms page manages.
/// </summary>
public sealed partial class SshModule : IModuleSettingsSchema
{
    ModuleSettingsSchema IModuleSettingsSchema.GetSettingsSchema() => new()
    {
        Notice = "Stored connections keep their secrets in the proxy's credential store; only the "
            + "credential name appears here.",
        Groups =
        [
            Group("Tools",
                Bool("connectToolEnabled", "ssh_connect tool"),
                Bool("execToolEnabled", "ssh_exec tool"),
                Bool("disconnectToolEnabled", "ssh_disconnect tool"),
                Bool("listToolEnabled", "ssh_list tool")),

            Group("Limits",
                Int("defaultIdleTimeoutSeconds", "Idle timeout (seconds)", 0, 86_400,
                    "Connections idle longer than this are closed. 0 keeps them open indefinitely."),
                Int("commandTimeoutSeconds", "Command timeout (seconds)", 5, 3_600,
                    "How long a single command may run before it is abandoned."),
                Int("maxOutputChars", "Maximum output characters", 1_000, 200_000,
                    "Command output longer than this is truncated before the model sees it.")),

            Group("Guardrails",
                Enum("commandPolicy", "Command policy",
                    "Guarded only runs allow-listed read-only commands with no shell "
                    + "metacharacters. FullAccess removes the guard entirely.",
                    ("guarded", "Guarded (allow-listed read-only commands)"),
                    ("fullAccess", "Full access (no restrictions)")),
                Multiline("allowedCommands", "Allowed commands",
                    "One command per line. Used when the policy is Guarded."),
                Bool("bindCredentialsToStoredHosts", "Bind credentials to stored hosts",
                    "A credential may only be sent to the stored host it is saved against, so a "
                    + "prompt cannot phish your secrets to a host an attacker chooses."),
                Enum("mcpLogLevel", "Activity logging", null,
                    ("connectivity", "Connectivity and errors"),
                    ("full", "Full (every command and its output)"))),

            Group("Stored connections",
                Records("connections", "Connections", "name",
                    "Named targets an MCP client can connect to by name.",
                    addLabel: "Add connection", itemKeyImmutable: false,
                    fields: [
                        Text("name", "Name", null, "build-server"),
                        Text("host", "Host"),
                        Int("port", "Port", 1, 65_535),
                        Text("username", "Username"),
                        Credential("credentialName", "Credential",
                            "Password or key passphrase held in the proxy's credential store."),
                        Int("idleTimeoutSeconds", "Idle timeout (seconds)", 0, 86_400,
                            "0 inherits the default above."),
                    ])),
        ],
    };
}
