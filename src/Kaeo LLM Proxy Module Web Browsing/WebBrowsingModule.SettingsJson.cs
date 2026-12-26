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
/// The two status properties are derived, not stored. They are there because the failure mode of a
/// container that shipped without browsers is a browse call that says "no browser installed", which
/// tells an operator nothing about where to look.
/// </remarks>
public sealed partial class WebBrowsingModule : IModuleSettingsJson
{
    internal const string BrowserStatusProperty = "browserStatus";
    internal const string BrowsersDirectoryProperty = "browsersDirectory";

    string IModuleSettingsJson.GetSettingsJson()
    {
        JsonObject doc = ModuleSettingsJson.SerializeObject(Repository.LoadSettings());

        doc[BrowserStatusProperty] = DescribeInstalledBrowsers();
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

        foreach (string domain in settings.AllowedDomains.Concat(settings.DeniedDomains))
        {
            if (UrlGuard.IsWellFormedDomainPattern(domain)) continue;
            throw new ArgumentException(
                $"'{domain}' is not a domain. Give a host name like example.com, or *.example.com "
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
    /// Trims, lower-cases and de-duplicates a domain list, dropping blanks. Order is preserved so
    /// the page shows what the operator typed.
    /// </summary>
    private static List<string> NormalizeDomains(IEnumerable<string>? entries, string name)
    {
        List<string> cleaned = [];
        foreach (string entry in entries ?? [])
        {
            string host = (entry ?? string.Empty).Trim().ToLowerInvariant().TrimEnd('.');
            if (host.Length == 0) continue;
            if (host.Contains(' '))
                throw new ArgumentException($"'{host}' in {name} contains a space.");
            if (!cleaned.Contains(host, StringComparer.OrdinalIgnoreCase)) cleaned.Add(host);
        }

        return cleaned;
    }

    /// <summary>
    /// A one-line summary of which engines this host can launch, for the settings page.
    /// </summary>
    private static string DescribeInstalledBrowsers()
    {
        string[] present = BrowserKinds.All.Where(BrowserInstaller.IsBrowserInstalled).ToArray();

        return present.Length == 0
            ? "None — use the download button below."
            : string.Join(", ", present);
    }
}
