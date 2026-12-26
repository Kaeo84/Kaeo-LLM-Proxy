using System.Diagnostics;
using System.Text;
using Serilog;

namespace Kaeo.LlmProxy.Module.WebBrowsing.Core;

/// <summary>
/// Locates and installs the browser binaries Playwright drives. They are deliberately not part of
/// the NuGet package, so a fresh host — especially a container — has the driver but no browser, and
/// the first browse call would otherwise fail with a message telling the operator to run a
/// PowerShell script that may not exist on that host.
/// </summary>
/// <remarks>
/// The install runs the Node CLI that ships in the driver folder rather than calling
/// <c>Microsoft.Playwright.Program.Main</c> in-process. Both end up in the same place, but a child
/// process can have its output redirected; calling the entry point here would mean swapping the
/// proxy's own <see cref="Console.Out"/> for the length of a multi-minute download, which would
/// swallow every other thread's console logging.
/// </remarks>
internal static class BrowserInstaller
{
    /// <summary>How long a browser download is allowed to take before it is given up on.</summary>
    private static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(10);

    private const int OutputLimit = 4_000;

    /// <summary>
    /// The directory Playwright downloads browsers into, honouring the documented override.
    /// </summary>
    public static string BrowsersDirectory
    {
        get
        {
            string? configured = Environment.GetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH");
            if (!string.IsNullOrWhiteSpace(configured)) return configured;

            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (OperatingSystem.IsWindows()) return Path.Combine(home, "AppData", "Local", "ms-playwright");
            if (OperatingSystem.IsMacOS()) return Path.Combine(home, "Library", "Caches", "ms-playwright");
            return Path.Combine(home, ".cache", "ms-playwright");
        }
    }

    /// <summary>
    /// True when a browser for <paramref name="engine"/> appears to be present. Only a check for the
    /// folder Playwright would have created — launching is the only real proof.
    /// </summary>
    public static bool IsBrowserInstalled(string? engine)
    {
        string? normalized = BrowserKinds.Normalize(engine);
        if (normalized is null) return false;

        try
        {
            return Directory.Exists(BrowsersDirectory)
                && Directory.EnumerateDirectories(BrowsersDirectory, normalized + "*").Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Downloads one browser using the Node driver that ships beside <c>Microsoft.Playwright.dll</c>.
    /// Never throws: the settings page shows the returned message verbatim.
    /// </summary>
    public static async Task<(bool Ok, string Message)> InstallAsync(string? engine, CancellationToken cancellationToken)
    {
        string? normalized = BrowserKinds.Normalize(engine);
        if (normalized is null)
            return (false, "Choose a browser — chromium, firefox or webkit — before installing.");

        string? node = FindNodeExecutable();
        string? cli = FindDriverCli();
        if (node is null || cli is null)
        {
            return (false, "Could not find the Playwright driver (the .playwright folder beside "
                + "Microsoft.Playwright.dll), so no browser can be downloaded from here. The module "
                + "ships that driver, so this usually means the deployment stripped it.");
        }

        try
        {
            (int? exitCode, string output) = await RunCliAsync(node, cli, normalized, cancellationToken)
                .ConfigureAwait(false);

            string tail = string.IsNullOrWhiteSpace(output) ? string.Empty : "\n" + Tail(output);

            if (exitCode is null)
                return (false, $"The {normalized} download did not finish within "
                    + $"{InstallTimeout.TotalMinutes:0} minutes and was stopped." + tail);

            if (exitCode == 0)
                return (true, $"{normalized} installed into {BrowsersDirectory}." + tail);

            return (false, $"The {normalized} download failed (exit code {exitCode}). The proxy host "
                + "may have no route to Playwright's CDN, or the platform needs its system "
                + "dependencies installed first." + tail);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "Web Browsing module could not run the Playwright browser install.");
            return (false, $"Could not run the browser install: {ex.Message}");
        }
    }

    private static async Task<(int? ExitCode, string Output)> RunCliAsync(
        string node, string cli, string engine, CancellationToken cancellationToken)
    {
        ProcessStartInfo startInfo = new(node)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        startInfo.ArgumentList.Add(cli);
        startInfo.ArgumentList.Add("install");
        startInfo.ArgumentList.Add(engine);

        // The driver is normally discovered from the assembly location; being explicit keeps the
        // child process pointed at the copy that shipped with this build.
        string driverDirectory = FindDriverDirectory();
        if (driverDirectory.Length > 0)
            startInfo.Environment["PLAYWRIGHT_DRIVER_SEARCH_PATH"] = driverDirectory;

        using Process process = new() { StartInfo = startInfo };

        StringBuilder output = new();
        object gate = new();

        void Append(string? line)
        {
            if (string.IsNullOrEmpty(line)) return;
            lock (gate)
            {
                if (output.Length < OutputLimit * 4) output.AppendLine(line);
            }
        }

        process.OutputDataReceived += (_, e) => Append(e.Data);
        process.ErrorDataReceived += (_, e) => Append(e.Data);

        if (!process.Start())
            return (-1, "The browser install process could not be started.");

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        bool timedOut = false;
        using (CancellationTokenSource timeout = new(InstallTimeout))
        using (CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
                   cancellationToken, timeout.Token))
        using (linked.Token.Register(() =>
                   {
                       if (!process.HasExited) timedOut = true;
                       SafeKill(process);
                   }))
        {
            try
            {
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                // The process died before the exit could be read; the captured output says why.
            }
        }

        string text;
        lock (gate) text = output.ToString();

        if (timedOut) return (null, text);

        int? code;
        try { code = process.HasExited ? process.ExitCode : -1; }
        catch (Exception) { code = -1; }

        return (code, text);
    }

    private static void SafeKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception)
        {
            // Already gone.
        }
    }

    /// <summary>
    /// The bundled Node runtime. The folder under <c>.playwright/node</c> is named per platform and
    /// architecture, so the first one holding a node binary wins rather than guessing the spelling.
    /// </summary>
    public static string? FindNodeExecutable()
    {
        string? nodeRoot = FindDriverNodeRoot();
        if (nodeRoot is null) return null;

        string leaf = OperatingSystem.IsWindows() ? "node.exe" : "node";
        try
        {
            foreach (string candidate in Directory.EnumerateFiles(nodeRoot, leaf, SearchOption.AllDirectories))
                return candidate;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug(ex, "Web Browsing module could not enumerate the Playwright driver.");
        }

        return null;
    }

    /// <summary>The driver's <c>cli.js</c>, or null when the driver was not deployed.</summary>
    public static string? FindDriverCli()
    {
        string? nodeRoot = FindDriverNodeRoot();
        if (nodeRoot is null) return null;

        string? driverRoot = Path.GetDirectoryName(nodeRoot);
        if (string.IsNullOrEmpty(driverRoot)) return null;

        string package = Path.Combine(driverRoot, "package", "cli.js");
        return File.Exists(package) ? package : null;
    }

    private static string? FindDriverNodeRoot()
    {
        string directory = FindDriverDirectory();
        if (directory.Length == 0) return null;

        string nodeRoot = Path.Combine(directory, ".playwright", "node");
        return Directory.Exists(nodeRoot) ? nodeRoot : null;
    }

    /// <summary>
    /// The directory holding <c>.playwright/</c>, which is wherever <c>Microsoft.Playwright.dll</c>
    /// was loaded from. Empty when the assembly has no on-disk location.
    /// </summary>
    public static string FindDriverDirectory()
    {
        string location = typeof(Microsoft.Playwright.Playwright).Assembly.Location;
        if (string.IsNullOrWhiteSpace(location)) return string.Empty;

        return Path.GetDirectoryName(location) ?? string.Empty;
    }

    private static string Tail(string output)
    {
        string text = output.Trim();
        return text.Length <= OutputLimit ? text : "..." + text[^OutputLimit..];
    }
}
