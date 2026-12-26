using System.Collections.Concurrent;
using Microsoft.Playwright;

namespace Kaeo.LlmProxy.Module.WebBrowsing.Core;

/// <summary>
/// Owns the Playwright driver and the launched browser processes. Browsers are shared across MCP
/// sessions and keyed by the settings that would force a different process (engine, headless,
/// executable path); isolation between sessions comes from the browser <em>context</em>, which is
/// what actually carries cookies, storage and request interception.
/// </summary>
/// <remarks>
/// Launching a browser costs hundreds of milliseconds and tens of megabytes, so one process per
/// tool call would be unusable. One process per distinct launch shape is not: the key space is a
/// handful of values an operator changes rarely. Idle entries are swept so toggling a setting does
/// not accumulate processes for the life of the host.
/// </remarks>
internal sealed class BrowserPool : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, Task<IBrowser>> _browsers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTime> _lastUsed = new(StringComparer.Ordinal);
    private Task<IPlaywright>? _playwright;

    /// <summary>
    /// Gets a running browser for the requested launch shape, starting one if needed.
    /// </summary>
    /// <exception cref="WebBrowsingException">The engine is unknown, or its browser is not installed.</exception>
    public async Task<IBrowser> GetBrowserAsync(WebBrowsingSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);

        string? engine = BrowserKinds.Normalize(settings.Browser)
            ?? throw new WebBrowsingException(
                $"'{settings.Browser}' is not a browser this module can launch. Choose chromium, firefox or webkit.");

        string executable = settings.BrowserExecutablePath.Trim();
        string key = $"{engine}|{(settings.Headless ? "h" : "w")}|{executable}";

        // The factory is started under GetOrAdd and the resulting task is cached, so two concurrent
        // first calls share one launch. A failed launch is evicted so the next call can retry.
        Task<IBrowser> pending = _browsers.GetOrAdd(key, _ => LaunchAsync(engine, settings, key));
        try
        {
            IBrowser browser = await pending.ConfigureAwait(false);
            _lastUsed[key] = DateTime.UtcNow;
            return browser;
        }
        catch
        {
            _browsers.TryRemove(key, out _);
            throw;
        }
    }

    /// <summary>
    /// Closes browsers untouched for <paramref name="idleTimeout"/>, so a settings change that
    /// produced a new launch shape does not leave the old process running forever.
    /// </summary>
    public async Task SweepIdleAsync(TimeSpan idleTimeout)
    {
        DateTime cutoff = DateTime.UtcNow - idleTimeout;

        foreach (KeyValuePair<string, Task<IBrowser>> entry in _browsers)
        {
            if (!_lastUsed.TryGetValue(entry.Key, out DateTime used) || used > cutoff) continue;
            if (!entry.Value.IsCompletedSuccessfully) continue;

            // Remove first: a concurrent GetBrowserAsync either sees the entry and refreshes it, or
            // misses it and launches a fresh one. Either way no caller gets a closed browser.
            if (!_browsers.TryRemove(entry.Key, out Task<IBrowser>? pending)) continue;
            _lastUsed.TryRemove(entry.Key, out _);

            try
            {
                await pending!.Result.CloseAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // A browser that will not close is already gone or wedged; nothing to report.
            }
        }
    }

    private async Task<IBrowser> LaunchAsync(string engine, WebBrowsingSettings settings, string key)
    {
        IPlaywright playwright = await GetPlaywrightAsync().ConfigureAwait(false);

        IBrowserType browserType = engine switch
        {
            BrowserKinds.Firefox => playwright.Firefox,
            BrowserKinds.WebKit => playwright.Webkit,
            _ => playwright.Chromium,
        };

        BrowserTypeLaunchOptions options = new()
        {
            Headless = settings.Headless,
        };

        if (!string.IsNullOrEmpty(settings.BrowserExecutablePath))
            options.ExecutablePath = settings.BrowserExecutablePath;

        try
        {
            IBrowser browser = await browserType.LaunchAsync(options).ConfigureAwait(false);
            _lastUsed[key] = DateTime.UtcNow;
            return browser;
        }
        catch (PlaywrightException ex)
        {
            // Playwright's own wording is a shell command telling the operator to run a PowerShell
            // script; translate it into what actually has to happen on this host.
            throw new WebBrowsingException(
                $"Could not start {engine}. Its browser is probably not installed on the proxy host — "
                + "run the 'Install browser' action on the Web Browsing settings page, or install it "
                + "with 'dotnet playwright install " + engine + "'.", ex);
        }
    }

    private Task<IPlaywright> GetPlaywrightAsync() =>
        _playwright ??= Playwright.CreateAsync();

    public async ValueTask DisposeAsync()
    {
        foreach ((string key, Task<IBrowser> pending) in _browsers)
        {
            _browsers.TryRemove(key, out _);
            _lastUsed.TryRemove(key, out _);
            if (!pending.IsCompletedSuccessfully) continue;

            try
            {
                await pending.Result.CloseAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Shutting down; a browser that survives dies with the process.
            }
        }

        if (_playwright is { IsCompletedSuccessfully: true } completed)
            completed.Result.Dispose();
    }
}
