using System.Text.Json.Nodes;
using Kaeo.LlmProxy.Core.Modules;
using Kaeo.LlmProxy.Module.WebBrowsing.Core;

namespace Kaeo.LlmProxy.Module.WebBrowsing;

/// <summary>
/// JSON settings surface for the web dashboard, over the same persisted settings the module reads on
/// every call: the <c>mcp_web_browsing_settings</c> scalars and domain lists, plus two read-only
/// properties that say what this host actually has installed.
/// </summary>
/// <remarks>
/// The <c>browsers</c> rows and the browser folder are derived, not stored. They are there because
/// the failure mode of a container that shipped without browsers is a browse call that says "no
/// browser installed", which tells an operator nothing about where to look.
/// </remarks>
public sealed partial class WebBrowsingModule : IModuleSettingsJson
{
    internal const string BrowsersProperty = "browsers";
    internal const string BrowsersDirectoryProperty = "browsersDirectory";

    string IModuleSettingsJson.GetSettingsJson()
    {
        JsonObject doc = ModuleSettingsJson.SerializeObject(Repository.LoadSettings());

        doc[BrowsersProperty] = BuildBrowsersArray();
        doc[BrowsersDirectoryProperty] = BrowserInstaller.BrowsersDirectory;

        return ModuleSettingsJson.ToJson(doc);
    }

    void IModuleSettingsJson.ApplySettingsJson(string json)
    {
        WebBrowsingSettings settings = ModuleSettingsJson.Deserialize<WebBrowsingSettings>(json);

        ModuleSettingsJson.RequireRange(settings.IdleTimeoutMinutes, 1, 240, nameof(settings.IdleTimeoutMinutes));
        ModuleSettingsJson.RequireRange(settings.NavigationTimeoutSeconds, 5, 300, nameof(settings.NavigationTimeoutSeconds));
        ModuleSettingsJson.RequireRange(settings.MaxTextChars, 500, 500_000, nameof(settings.MaxTextChars));
        ModuleSettingsJson.RequireRange(settings.MaxScreenshotBytes, 50_000, 20_000_000, nameof(settings.MaxScreenshotBytes));

        // Reject an unlaunchable engine on save rather than on the first browse call, when the
        // operator has already moved on to something else.
        string? engine = BrowserKinds.Normalize(settings.Browser);
        if (engine is null)
            throw new ArgumentException(
                $"Browser '{settings.Browser}' is not one of {string.Join(", ", BrowserKinds.All)}.",
                nameof(settings.Browser));

        settings.Browser = engine;
        settings.AllowedDomains = [.. NormalizeDomains(settings.AllowedDomains, nameof(settings.AllowedDomains))];
        settings.DeniedDomains = [.. NormalizeDomains(settings.DeniedDomains, nameof(settings.DeniedDomains))];

        foreach (DomainRule rule in settings.AllowedDomains.Concat(settings.DeniedDomains))
        {
            if (UrlGuard.IsWellFormedDomainPattern(rule.Pattern)) continue;
            throw new ArgumentException(
                $"'{rule.Pattern}' is not a domain. Give a host name like example.com, or *.example.com "
                + "for its subdomains — no scheme, path, port or user info.",
                nameof(settings.AllowedDomains));
        }

        if (!string.IsNullOrWhiteSpace(settings.BrowserExecutablePath) && !Path.IsPathFullyQualified(settings.BrowserExecutablePath))
            throw new ArgumentException("The browser executable path must be a full path.", nameof(settings.BrowserExecutablePath));

        Repository.SaveSettings(settings);

        // The engine or headless flag may have changed, and the route guard reads a short-lived
        // cache; drop it so the next call sees what was just saved.
        _cachedSettings = null;
    }

    /// <summary>
    /// Trims, lower-cases and de-duplicates a domain list, dropping blanks and keeping each
    /// pattern's enabled state. Order is preserved so the page shows what the operator typed.
    /// </summary>
    private static List<DomainRule> NormalizeDomains(IEnumerable<DomainRule>? entries, string name)
    {
        List<DomainRule> cleaned = [];
        foreach (DomainRule? rule in entries ?? [])
        {
            if (rule is null) continue;
            string host = (rule.Pattern ?? string.Empty).Trim().ToLowerInvariant().TrimEnd('.');
            if (host.Length == 0) continue;
            if (host.Contains(' '))
                throw new ArgumentException($"'{host}' in {name} contains a space.");
            if (cleaned.Any(existing => existing.Pattern.Equals(host, StringComparison.OrdinalIgnoreCase))) continue;
            cleaned.Add(rule with { Pattern = host });
        }

        return cleaned;
    }

    /// <summary>
    /// One row per engine the module can launch, whether or not it is installed, so the settings
    /// page always shows the install/remove buttons beside something. The status text is the same
    /// one the <c>browse_browsers</c> tool reports.
    /// </summary>
    private JsonArray BuildBrowsersArray()
    {
        IReadOnlyList<BrowserInventory> inventory = BrowserInstaller.DescribeBrowsers();
        Dictionary<string, BrowserInventory> byEngine = inventory
            .GroupBy(i => i.Engine, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        JsonArray rows = [];
        foreach (string engine in BrowserKinds.All)
        {
            BrowserInventory entry = byEngine.TryGetValue(engine, out BrowserInventory? found)
                ? found
                : new BrowserInventory { Engine = engine, Installed = false, NeedsUpdate = true };

            rows.Add(new JsonObject
            {
                ["engine"] = entry.Engine,
                ["status"] = entry.Describe(),
                ["installed"] = entry.Installed,
                ["revision"] = entry.InstalledRevision,
                ["needsUpdate"] = entry.NeedsUpdate,
            });
        }

        return rows;
    }
}
