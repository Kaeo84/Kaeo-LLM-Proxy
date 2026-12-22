using static Kaeo.LlmProxy.Core.Modules.ModuleField;
using Kaeo.LlmProxy.Core.Modules;

namespace Kaeo.LlmProxy.Module.WebSearch;

/// <summary>
/// Describes the web search settings page for the web dashboard, covering everything the WinForms
/// page offers: the tool toggles and limits, the provider catalog, and the domain policy.
/// </summary>
/// <remarks>
/// Ranges and choices here mirror the checks in <see cref="IModuleSettingsJson.ApplySettingsJson"/>.
/// The module stays the authority — these are only what the dashboard offers and warns about first.
/// </remarks>
public sealed partial class WebSearchModule : IModuleSettingsSchema
{
    ModuleSettingsSchema IModuleSettingsSchema.GetSettingsSchema() => new()
    {
        Notice = "Changes apply to the next search or fetch; no restart is needed.",
        Groups =
        [
            Group("Tools",
                Bool("webSearchToolEnabled", "Web search tool",
                    "Expose web_search to MCP clients."),
                Bool("webFetchToolEnabled", "Web fetch tool",
                    "Expose web_fetch to MCP clients.")),

            Group("Limits",
                Int("maxResults", "Maximum results", 1, 20,
                    "Results returned per search."),
                Int("timeoutSeconds", "Request timeout (seconds)", 5, 120,
                    "How long a single search or fetch may take."),
                Int("maxResponseBytes", "Maximum page size (bytes)", 10_000, 2_000_000,
                    "Largest page web_fetch will read.")),

            Group("Safety",
                Bool("allowLocalNetworks", "Allow local networks",
                    "Permit searches and fetches to reach private and loopback addresses. Off by "
                    + "default to stop a prompt from probing services on your network.")),

            Group("Providers",
                Records("providers", "Search providers", "name",
                    "Enabled providers are tried in order. Brave and Bing need an API key credential.",
                    itemKeyImmutable: true, fixedList: true,
                    fields: [
                        ReadOnlyText("name", "Provider", "The catalog is fixed; enable the ones you use."),
                        Bool("isEnabled", "Enabled"),
                        Text("endpoint", "Endpoint URL",
                            "Brave and Bing must use https."),
                        Credential("credentialName", "API key credential",
                            "Stored in the proxy's credential store, never in these settings."),
                    ])),

            Group("Domain policy",
                Records("domainRules", "Domain rules", "pattern",
                    "Deny rules win over allow rules. A pattern is a hostname or suffix such as "
                    + "\"example.com\".",
                    addLabel: "Add rule",
                    fields: [
                        Enum("ruleType", "Rule", null, ("allow", "Allow"), ("deny", "Deny")),
                        Text("pattern", "Domain pattern", null, "example.com"),
                    ])),
        ],
    };
}
