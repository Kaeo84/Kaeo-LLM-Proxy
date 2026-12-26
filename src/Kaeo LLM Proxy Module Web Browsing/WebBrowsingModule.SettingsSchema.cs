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
    /// <summary>Action id of the browser download button.</summary>
    internal const string InstallBrowserAction = "installBrowser";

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
                ReadOnlyText("browserStatus", "Installed browsers",
                    "What this host has available right now. Nothing here means the download below "
                    + "has not run, or failed."),
                ReadOnlyText("browsersDirectory", "Browser folder",
                    "Where the download puts its browsers. Set PLAYWRIGHT_BROWSERS_PATH to move it "
                    + "onto a persistent volume in a container.")),

            Group("What it may visit",
                Note("Every page the model opens is fetched from this host's network.",
                    "With no allow list the module will go anywhere public. It still refuses "
                    + "loopback, private and link-local addresses unless the option below is turned "
                    + "on, so it cannot be pointed at your internal services by a prompt that says "
                    + "\"check http://169.254.169.254\"."),
                StringList("allowedDomains", "Allowed domains",
                    "Hosts the browser may visit. Empty means anywhere public. A leading *. covers "
                    + "subdomains: *.example.com matches a.example.com but not example.com.",
                    addLabel: "Add domain", placeholder: "*.example.com"),
                StringList("deniedDomains", "Denied domains",
                    "Hosts the browser may never visit, even when the allow list names them. Always "
                    + "wins.",
                    addLabel: "Add domain", placeholder: "internal.example.com"),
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
            Action(InstallBrowserAction, "Download browser",
                "Fetches the engine chosen above into the browser folder. Needs a route from this "
                + "host to Playwright's CDN and can take a few minutes.",
                group: "Browser",
                confirm: "Download the selected browser now?"),
        ],
    };

    /// <summary>
    /// Runs the browser download. Bounded by <see cref="BrowserInstaller"/>'s own timeout, and
    /// reported as a message rather than an exception so the page can show it inline.
    /// </summary>
    ModuleSettingsResult IModuleSettingsActions.RunAction(string actionId, string? recordKey)
    {
        if (!string.Equals(actionId, InstallBrowserAction, StringComparison.Ordinal))
            return ModuleSettingsResult.Failure($"Unknown action '{actionId}'.");

        string engine = CurrentSettings().Browser;

        try
        {
            // The dashboard waits on this call, so it cannot be left running indefinitely;
            // BrowserInstaller bounds the download itself and kills the process if it overruns.
            Task<(bool Ok, string Message)> install = BrowserInstaller.InstallAsync(engine, CancellationToken.None);
            (bool ok, string message) = install.GetAwaiter().GetResult();

            return ok
                ? ModuleSettingsResult.Success(message, settingsChanged: true)
                : ModuleSettingsResult.Failure(message);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Web Browsing browser download action failed.");
            return ModuleSettingsResult.Failure($"Browser download failed: {ex.Message}");
        }
    }
}
