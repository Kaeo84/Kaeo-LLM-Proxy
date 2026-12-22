using System.Text.Json.Nodes;
using Kaeo.LlmProxy.Core.Modules;

namespace Kaeo.LlmProxy.Module.WebSearch;

/// <summary>
/// JSON settings surface for the web dashboard, over the same persisted settings the WinForms config
/// page edits: the <c>mcp_web_search_settings</c> toggles and limits, plus the provider catalog and
/// the domain policy, which live in their own tables.
/// </summary>
/// <remarks>
/// The two collections are added to the same document so the dashboard sees one settings page rather
/// than three unrelated ones. On the way back in, an absent property means "this save does not touch
/// that table" — only a present array rewrites it — so a partial save can never empty the policy.
/// </remarks>
public sealed partial class WebSearchModule : IModuleSettingsJson
{
    internal const string ProvidersProperty = "providers";
    internal const string DomainRulesProperty = "domainRules";

    string IModuleSettingsJson.GetSettingsJson()
    {
        JsonObject doc = ModuleSettingsJson.SerializeObject(Repository.LoadWebSearchSettings());

        doc[ProvidersProperty] = new JsonArray(Repository.LoadProviders()
            .Select(p => (JsonNode)new JsonObject
            {
                ["name"] = p.Name,
                ["isEnabled"] = p.IsEnabled,
                ["endpoint"] = p.Endpoint,
                ["credentialName"] = p.CredentialName,
            })
            .ToArray());

        doc[DomainRulesProperty] = new JsonArray(Repository.LoadDomainRules()
            .Select(r => (JsonNode)new JsonObject
            {
                ["ruleType"] = r.RuleType == DomainRuleType.Allow ? "allow" : "deny",
                ["pattern"] = r.Pattern,
            })
            .ToArray());

        return ModuleSettingsJson.ToJson(doc);
    }

    void IModuleSettingsJson.ApplySettingsJson(string json)
    {
        WebSearchSettings settings = ModuleSettingsJson.Deserialize<WebSearchSettings>(json);

        ModuleSettingsJson.RequireRange(settings.MaxResults, 1, 20, nameof(settings.MaxResults));
        ModuleSettingsJson.RequireRange(settings.TimeoutSeconds, 5, 120, nameof(settings.TimeoutSeconds));
        ModuleSettingsJson.RequireRange(settings.MaxResponseBytes, 10_000, 2_000_000, nameof(settings.MaxResponseBytes));

        Repository.SaveWebSearchSettings(settings);

        List<ProviderDto>? providers = ModuleSettingsJson.ReadCollection<ProviderDto>(json, ProvidersProperty);
        if (providers is not null)
        {
            // The catalog is a fixed set of known providers, so entries are matched by name and an
            // unknown name is rejected rather than silently added to a table the engine ignores.
            HashSet<string> known = new(WebSearchRepository.KnownProviderNames, StringComparer.OrdinalIgnoreCase);
            foreach (ProviderDto provider in providers)
            {
                string name = (provider.Name ?? string.Empty).Trim();
                if (!known.Contains(name))
                    throw new ArgumentException($"Unknown search provider '{name}'.");

                string endpoint = (provider.Endpoint ?? string.Empty).Trim();
                if (endpoint.Length == 0)
                    throw new ArgumentException($"Provider '{name}' needs an endpoint URL.");

                string? credential = string.IsNullOrWhiteSpace(provider.CredentialName) ? null : provider.CredentialName.Trim();
                bool requiresKey = provider.IsEnabled
                    && (name.Equals("Brave", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("Bing", StringComparison.OrdinalIgnoreCase));
                if (requiresKey && credential is null)
                    throw new ArgumentException($"Provider '{name}' must be enabled with an API key credential.");

                Repository.UpsertProvider(new SearchProviderConfig
                {
                    Name = name,
                    IsEnabled = provider.IsEnabled,
                    Endpoint = endpoint,
                    CredentialName = credential,
                });
            }
        }

        List<DomainRuleDto>? rules = ModuleSettingsJson.ReadCollection<DomainRuleDto>(json, DomainRulesProperty);
        if (rules is not null)
        {
            List<(DomainRuleType RuleType, string Pattern)> parsed = [];
            foreach (DomainRuleDto rule in rules)
            {
                string pattern = (rule.Pattern ?? string.Empty).Trim();
                if (pattern.Length == 0) continue;
                if (!Enum.TryParse<DomainRuleType>(rule.RuleType, ignoreCase: true, out DomainRuleType kind)
                    || !Enum.IsDefined(kind))
                {
                    throw new ArgumentException($"Domain rule '{pattern}' needs a ruleType of allow or deny.");
                }
                parsed.Add((kind, pattern));
            }
            Repository.ReplaceDomainRules(parsed);
        }
    }

    private sealed class ProviderDto
    {
        public string? Name { get; set; }
        public bool IsEnabled { get; set; }
        public string? Endpoint { get; set; }
        public string? CredentialName { get; set; }
    }

    private sealed class DomainRuleDto
    {
        public string? RuleType { get; set; }
        public string? Pattern { get; set; }
    }
}