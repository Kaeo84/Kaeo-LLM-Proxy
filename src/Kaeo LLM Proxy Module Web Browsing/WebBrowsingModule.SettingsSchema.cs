using static Kaeo.LlmProxy.Core.Modules.ModuleField;
using Kaeo.LlmProxy.Core.Modules;
using Kaeo.LlmProxy.Module.WebBrowsing.Core;

namespace Kaeo.LlmProxy.Module.WebBrowsing;

/// <summary>
/// Describes the Web Browsing settings page for the web dashboard: which engine to run, what it is
/// allowed to reach, which tools are exposed, and the size and time limits that bound a page.
/// </summary>
/// <remarks>
/// Ranges and choices here mirror the checks in <see cref="IModuleSettingsJson.ApplySettingsJson"/>.
/// The module stays the authority — these are only what the dashboard offers and warns about first.
/// </remarks>
public sealed partial class WebBrowsingModule : IModuleSettingsSchema, IModuleSettingsActions
{
    /// <summary>Action id of the per-row browser install button.</summary>
    internal const string InstallBrowserAction = "installBrowser";

    /// <summary>Action id of the per-row browser remove button.</summary>
    internal const string RemoveBrowserAction = "removeBrowser";

    ModuleSettingsSchema IModuleSettingsSchema.GetSettingsSchema() => new()
    {
        Notice = "Changes apply to the next browse call; no restart is needed. A browser has to be "
            + "downloaded once per host before the first page will open.",
        Groups =
        [
            Group("Browser",
                Enum("browser", "Engine",
                    "Which browser engine to drive. Chromium is the default and the one most sites "
                    + "are tested against.",
                    BrowserKinds.Chromium, BrowserKinds.Firefox, BrowserKinds.WebKit),
                Bool("headless", "Headless",
                    "Run without a window. Turn this off only on a desktop host, to watch what the "
                    + "model is doing; the headless host has no display to draw on."),
                Text("browserExecutablePath", "Browser executable (optional)",
                    "Full path to a browser already on this machine, for a host that cannot reach "
                    + "Playwright's download CDN. Leave blank to use the Playwright build."),
                Records("browsers", "Installed browsers", "engine",
                    "What this host has available right now, and whether the bundled driver expects "
                    + "a different revision than what is on disk. Install or remove an engine with "
                    + "the buttons beside its row.",
                    fixedList: true,
                    fields:
                    [
                        ReadOnlyText("engine", "Engine"),
                        ReadOnlyText("status", "Status"),
                    ]),
                ReadOnlyText("browsersDirectory", "Browser folder",
                    "Where the download puts its browsers. Set PLAYWRIGHT_BROWSERS_PATH to move it "
                    + "onto a persistent volume in a container.")),

            Group("What it may visit",
                Note("Every page the model opens is fetched from this host's network.",
                    "With no allow list the module will go anywhere public. It still refuses "
                    + "loopback, private and link-local addresses unless the option below is turned "
                    + "on, so it cannot be pointed at your internal services by a prompt that says "
                    + "\"check http://169.254.169.254\"."),
                Records("allowedDomains", "Allowed domains", "pattern",
                    "Hosts the browser may visit. Empty means anywhere public. A leading *. covers "
                    + "subdomains: *.example.com matches a.example.com but not example.com. Untick a "
                    + "row to keep the pattern but stop enforcing it.",
                    addLabel: "Add domain",
                    fields:
                    [
                        Text("pattern", "Domain pattern", placeholder: "*.example.com"),
                        Bool("isEnabled", "Enabled"),
                    ]),
                Records("deniedDomains", "Denied domains", "pattern",
                    "Hosts the browser may never visit, even when the allow list names them. Always "
                    + "wins. Untick a row to keep the pattern but stop enforcing it.",
                    addLabel: "Add domain",
                    fields:
                    [
                        Text("pattern", "Domain pattern", placeholder: "internal.example.com"),
                        Bool("isEnabled", "Enabled"),
                    ]),
                Bool("allowLocalNetworks", "Allow local networks",
                    "Permit loopback, private and link-local addresses. Only turn this on when the "
                    + "model genuinely needs to reach something on this machine or LAN — it turns "
                    + "the module into a probe against your internal network.")),

            Group("Tools",
                Bool("screenshotToolEnabled", "Screenshot tool",
                    "Expose browse_screenshot, which writes an image into the proxy's data folder."),
                Bool("interactionToolsEnabled", "Clicking and typing",
                    "Expose browse_click and browse_fill. Off by default: acting on a page changes "
                    + "someone else's site, so it has to be switched on deliberately.")),

            Group("Page handling",
                Bool("blockImagesAndMedia", "Skip images, media and fonts",
                    "Faster loads and cleaner page text. Turn off when a screenshot needs to look "
                    + "like the real thing."),
                Text("userAgent", "User-Agent override",
                    "Blank uses the browser's own string. Some sites serve a stripped page to "
                    + "anything they do not recognise.")),

            Group("Limits",
                Int("navigationTimeoutSeconds", "Navigation timeout (seconds)", 5, 300,
                    "How long a page load or an element wait may take."),
                Int("idleTimeoutMinutes", "Close an idle session after (minutes)", 1, 240,
                    "A model that stops answering gets its browser closed after this long, so a "
                    + "browser process cannot outlive the conversation that opened it."),
                Int("maxTextChars", "Maximum page text (characters)", 500, 500_000,
                    "Trailing text is dropped rather than returned. A model can ask for more of the "
                    + "same page with browse_read."),
                Int("maxScreenshotBytes", "Maximum screenshot (bytes)", 50_000, 20_000_000,
                    "Largest image browse_screenshot will write.")),
        ],
        Actions =
        [
            ActionFor(InstallBrowserAction, "Install", "browsers",
                "Fetches this engine into the browser folder. Needs a route from this host to "
                + "Playwright's CDN and can take a few minutes.",
                group: "Browser",
                confirm: "Download this browser now?").InlineRecords(),
            ActionFor(RemoveBrowserAction, "Remove", "browsers",
                "Deletes this engine's browser folders from the browser folder to reclaim space. "
                + "A later install re-downloads it.",
                group: "Browser",
                confirm: "Remove this browser from this host?").InlineRecords(),
        ],
    };

    /// <summary>
    /// Runs the per-row browser install and remove buttons. Bounded by
    /// <see cref="BrowserInstaller"/>'s own timeout, and reported as a message rather than an
    /// exception so the page can show it inline.
    /// </summary>
    ModuleSettingsResult IModuleSettingsActions.RunAction(string actionId, string? recordKey)
            => ((IModuleSettingsActions)this).RunAction(actionId, null, recordKey is null ? [] : [recordKey]);

    ModuleSettingsResult IModuleSettingsActions.RunAction(string actionId, string? parameter, IReadOnlyList<string> recordKeys)
    {
        if (!string.Equals(actionId, InstallBrowserAction, StringComparison.Ordinal)
            && !string.Equals(actionId, RemoveBrowserAction, StringComparison.Ordinal))
        {
            return ModuleSettingsResult.Failure($"Unknown action '{actionId}'.");
        }

        // The row key is the engine name as the page shows it; treat it as untrusted input.
        string? engine = BrowserKinds.Normalize(recordKeys.FirstOrDefault(k => !string.IsNullOrWhiteSpace(k)) ?? string.Empty);
        if (engine is null)
            return ModuleSettingsResult.Failure("Choose which browser to act on.");

        bool install = string.Equals(actionId, InstallBrowserAction, StringComparison.Ordinal);

        try
        {
            // The dashboard waits on this call, so it cannot be left running indefinitely;
            // BrowserInstaller bounds the download itself and kills the process if it overruns.
            Task<(bool Ok, string Message)> work = install
                ? BrowserInstaller.InstallAsync(engine, CancellationToken.None)
                : BrowserInstaller.RemoveAsync(engine, CancellationToken.None);
            (bool ok, string message) = work.GetAwaiter().GetResult();

            return ok
                ? ModuleSettingsResult.Success(message, settingsChanged: true)
                : ModuleSettingsResult.Failure(message);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Web Browsing browser {Action} action failed.", install ? "install" : "remove");
            return ModuleSettingsResult.Failure($"Browser {(install ? "install" : "remove")} failed: {ex.Message}");
        }
    }
}
