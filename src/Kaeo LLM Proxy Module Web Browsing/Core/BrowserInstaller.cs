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

    private const string BrowsersPathVariable = "PLAYWRIGHT_BROWSERS_PATH";

    /// <summary>
    /// The directory Playwright downloads browsers into, honouring the documented override.
    /// </summary>
    public static string BrowsersDirectory
    {
        get
        {
            string? configured = Environment.GetEnvironmentVariable(BrowsersPathVariable);
            if (!string.IsNullOrWhiteSpace(configured)) return configured;

            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (OperatingSystem.IsWindows()) return Path.Combine(home, "AppData", "Local", "ms-playwright");
            if (OperatingSystem.IsMacOS()) return Path.Combine(home, "Library", "Caches", "ms-playwright");
            return Path.Combine(home, ".cache", "ms-playwright");
        }
    }

    /// <summary>
    /// Points Playwright at the proxy's own data folder when the host relocated that tree (the
    /// container sets <c>KAEO_DATA_DIRECTORY</c>), so downloaded browsers survive an image upgrade
    /// and an ephemeral container restart instead of landing in a home directory the volume does
    /// not carry. An explicit <c>PLAYWRIGHT_BROWSERS_PATH</c> always wins; a desktop install keeps
    /// Playwright's own cache location.
    /// </summary>
    /// <remarks>
    /// The variable is set for this process only, before any Playwright call: the install CLI
    /// inherits it as a child process, and Microsoft.Playwright reads it when locating a browser
    /// to launch, so both the download and the browse land in the same place.
    /// </remarks>
    public static void ApplyDataDirectoryDefault(string dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory)) return;
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(BrowsersPathVariable))) return;

        // Only relocate when the host itself moved its data tree; the portable desktop default
        // keeps the shared per-user cache Playwright users expect.
        string? relocated = Environment.GetEnvironmentVariable("KAEO_DATA_DIRECTORY");
        if (string.IsNullOrWhiteSpace(relocated)) return;

        try
        {
            string target = Path.GetFullPath(Path.Combine(dataDirectory, "browsers"));
            Directory.CreateDirectory(target);
            Environment.SetEnvironmentVariable(BrowsersPathVariable, target, EnvironmentVariableTarget.Process);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another instance may hold the folder, or the volume may be read-only. The default
            // location still works; the install reports it if it cannot write there.
            Serilog.Log.Warning(ex, "Web Browsing module could not prepare its browser folder under {DataRoot}; using the default location.", dataDirectory);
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
    /// What this host has for each engine: whether it is installed, which revision is on disk,
    /// which revision the bundled driver expects, and whether a browse would therefore fail.
    /// </summary>
    public static IReadOnlyList<BrowserInventory> DescribeBrowsers()
    {
        Dictionary<string, string> expected = ReadExpectedRevisions();

        List<BrowserInventory> inventory = [];
        foreach (string engine in BrowserKinds.All)
        {
            string? installedRevision = FindInstalledRevision(engine);
            expected.TryGetValue(engine, out string? expectedRevision);
            bool installed = installedRevision is not null;
            bool needsUpdate = !installed
                || (expectedRevision is not null && !string.Equals(installedRevision, expectedRevision, StringComparison.Ordinal));

            inventory.Add(new BrowserInventory
            {
                Engine = engine,
                Installed = installed,
                InstalledRevision = installedRevision,
                ExpectedRevision = expectedRevision,
                NeedsUpdate = needsUpdate,
            });
        }

        return inventory;
    }

    /// <summary>
    /// Deletes the folders Playwright created for <paramref name="engine"/> — including the
    /// headless shell that shares the chromium prefix. Never throws: the settings page shows the
    /// returned message verbatim.
    /// </summary>
    public static Task<(bool Ok, string Message)> RemoveAsync(string? engine, CancellationToken cancellationToken)
    {
        string? normalized = BrowserKinds.Normalize(engine);
        if (normalized is null)
            return Task.FromResult((false, "Choose a browser — chromium, firefox or webkit — before removing."));

        try
        {
            if (!Directory.Exists(BrowsersDirectory))
                return Task.FromResult((false, $"There is no browser folder at {BrowsersDirectory}, so there is nothing to remove."));

            List<string> folders = Directory.EnumerateDirectories(BrowsersDirectory, normalized + "*").ToList();
            if (folders.Count == 0)
                return Task.FromResult((false, $"{normalized} is not installed in {BrowsersDirectory}, so there is nothing to remove."));

            foreach (string folder in folders)
                Directory.Delete(folder, recursive: true);

            return Task.FromResult((true, $"Removed {folders.Count} {normalized} folder{(folders.Count == 1 ? "" : "s")} from {BrowsersDirectory}."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Serilog.Log.Warning(ex, "Web Browsing module could not remove the {Engine} browser.", normalized);
            return Task.FromResult((false, $"Could not remove {normalized}: {ex.Message}. A running browser holds its folder open — close any open sessions and try again."));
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

        string? cli = FindDriverCli();
        if (cli is null)
        {
            return (false, "Could not find the Playwright driver (the .playwright folder beside "
                + "Microsoft.Playwright.dll), so no browser can be downloaded from here. The module "
                + "ships that driver, so this usually means the deployment stripped it.");
        }

        string? node = FindNodeExecutable();
        if (node is null)
        {
            return (false, "The Playwright driver is present but carries no Node runtime for this "
                + "platform (its .playwright/node folder holds a build for another operating "
                + "system). Repackage the module so it ships this host's platform, or install "
                + "Node 20 or newer so it is found on the PATH.");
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
    /// architecture, so the one matching this host is preferred; a package built elsewhere may only
    /// carry another platform's build, in which case a Node on the host's PATH is the last resort.
    /// </summary>
    public static string? FindNodeExecutable()
    {
        string? nodeRoot = FindDriverNodeRoot();
        if (nodeRoot is null) return null;

        string leaf = OperatingSystem.IsWindows() ? "node.exe" : "node";

        // The folder Playwright's NuGet targets copy for this platform, when it shipped.
        string? platform = CurrentNodePlatformFolder();
        if (platform is not null)
        {
            string candidate = Path.Combine(nodeRoot, platform, leaf);
            if (File.Exists(candidate)) return candidate;
        }

        // Any bundled node — a future Playwright version may rename the folders.
        try
        {
            foreach (string candidate in Directory.EnumerateFiles(nodeRoot, leaf, SearchOption.AllDirectories))
                return candidate;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug(ex, "Web Browsing module could not enumerate the Playwright driver.");
        }

        // A Linux host often has a usable Node already; the driver needs 20 or newer and the CLI
        // says so itself when the one it finds is older.
        if (!OperatingSystem.IsWindows())
        {
            string? onPath = FindNodeOnPath();
            if (onPath is not null) return onPath;
        }

        return null;
    }

    /// <summary>The Node platform folder name Playwright uses for the host this process runs on.</summary>
    private static string? CurrentNodePlatformFolder()
    {
        if (OperatingSystem.IsWindows()) return "win32_x64";
        if (OperatingSystem.IsMacOS())
            return System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture
                == System.Runtime.InteropServices.Architecture.Arm64 ? "darwin-arm64" : "darwin-x64";
        if (OperatingSystem.IsLinux())
            return System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture
                == System.Runtime.InteropServices.Architecture.Arm64 ? "linux-arm64" : "linux-x64";
        return null;
    }

    /// <summary>Searches the PATH for a <c>node</c> executable. Unix only; Windows ships its own.</summary>
    private static string? FindNodeOnPath()
    {
        string? pathVariable = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathVariable)) return null;

        foreach (string directory in pathVariable.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                string candidate = Path.Combine(directory, "node");
                if (File.Exists(candidate)) return candidate;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
            {
                // A malformed PATH entry must not break the search.
            }
        }

        return null;
    }

    /// <summary>The driver's <c>cli.js</c>, or null when the driver was not deployed.</summary>
    public static string? FindDriverCli()
    {
        string directory = FindDriverDirectory();
        if (directory.Length == 0) return null;

        string package = Path.Combine(directory, ".playwright", "package", "cli.js");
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

    // ── Browser inventory ────────────────────────────────────────────────────

    /// <summary>
    /// Reads the revision each engine should have, from the driver's own <c>browsers.json</c>. An
    /// unreadable or absent file yields an empty map: the inventory then reports only what is on
    /// disk and never claims an update is needed on a guess.
    /// </summary>
    private static Dictionary<string, string> ReadExpectedRevisions()
    {
        string directory = FindDriverDirectory();
        if (directory.Length == 0) return [];

        string path = Path.Combine(directory, ".playwright", "package", "browsers.json");
        try
        {
            if (!File.Exists(path)) return [];

            using System.Text.Json.JsonDocument document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            if (!document.RootElement.TryGetProperty("browsers", out System.Text.Json.JsonElement browsers)
                || browsers.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                return [];
            }

            Dictionary<string, string> revisions = new(StringComparer.OrdinalIgnoreCase);
            foreach (System.Text.Json.JsonElement entry in browsers.EnumerateArray())
            {
                if (entry.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                if (!entry.TryGetProperty("name", out System.Text.Json.JsonElement name)
                    || name.ValueKind != System.Text.Json.JsonValueKind.String) continue;
                if (!entry.TryGetProperty("revision", out System.Text.Json.JsonElement revision)
                    || revision.ValueKind != System.Text.Json.JsonValueKind.String) continue;

                revisions[name.GetString()!] = revision.GetString()!;
            }

            return revisions;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Log.Debug(ex, "Web Browsing module could not read the driver's browsers.json.");
            return [];
        }
    }

    /// <summary>
    /// The revision of <paramref name="engine"/> actually on disk, read from the folder name
    /// Playwright creates (<c>chromium-1260</c>). The headless shell that shares the chromium
    /// prefix is deliberately not consulted — the full browser is the one a page is launched in.
    /// </summary>
    private static string? FindInstalledRevision(string engine)
    {
        try
        {
            if (!Directory.Exists(BrowsersDirectory)) return null;

            string prefix = engine + "-";
            foreach (string folder in Directory.EnumerateDirectories(BrowsersDirectory, engine + "*"))
            {
                string name = Path.GetFileName(folder);
                if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;

                string revision = name[prefix.Length..];
                return revision.Length > 0 && uint.TryParse(revision, out _) ? revision : null;
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug(ex, "Web Browsing module could not inspect its browser folder.");
            return null;
        }
    }
}

/// <summary>
/// One engine's install state, as the settings page and the <c>browse_browsers</c> tool show it:
/// whether it is installed, which revision is on disk, which revision the bundled driver expects,
/// and whether a browse would therefore fail or run a stale build.
/// </summary>
public sealed record BrowserInventory
{
    /// <summary>The engine: chromium, firefox or webkit.</summary>
    public required string Engine { get; init; }

    /// <summary>True when a browser folder for this engine exists on disk.</summary>
    public required bool Installed { get; init; }

    /// <summary>Revision actually on disk, when installed.</summary>
    public string? InstalledRevision { get; init; }

    /// <summary>Revision the bundled driver expects, when its browsers.json was readable.</summary>
    public string? ExpectedRevision { get; init; }

    /// <summary>
    /// True when a browse would fail or run a stale build: nothing installed, or the driver
    /// expects a different revision than the one on disk.
    /// </summary>
    public required bool NeedsUpdate { get; init; }

    /// <summary>The one-line status the settings page shows.</summary>
    public string Describe() =>
        !Installed ? "Not installed"
        : NeedsUpdate
            ? $"Out of date (installed revision {InstalledRevision}, driver expects {ExpectedRevision})"
            : $"Installed (revision {InstalledRevision})";
}
