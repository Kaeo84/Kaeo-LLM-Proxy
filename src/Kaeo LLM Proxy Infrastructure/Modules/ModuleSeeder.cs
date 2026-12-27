using Kaeo.LlmProxy.Core.Models;
using Serilog;

namespace Kaeo.LlmProxy.Infrastructure.Modules;

/// <summary>
/// Registers modules found in a directory: at startup for deployments where nobody is going to
/// browse to an upload dialog (a container image that ships the standard modules read-only, a
/// headless host pointed at a share, or a desktop install pointed at a folder of modules), and on
/// demand from the "Scan now" action in either GUI.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="ModuleHost"/> deliberately never scans a directory on its own — modules are an
/// operator's explicit choice, persisted in <c>module_registry</c>. This class does not change
/// that: it only runs when a directory has been configured, it funnels everything through
/// <see cref="ModuleHost.ImportAsync"/> so signature policy and every other import check still
/// apply, and it stops the moment the rows exist. After the first run the registry is the source
/// of truth and this class contributes nothing.
/// </para>
/// <para>
/// A failure to import one candidate is logged and skipped. A module that cannot load must not
/// stop the proxy from starting — that is the same rule <see cref="ModuleHost"/> follows when it
/// reloads the registry.
/// </para>
/// </remarks>
internal static class ModuleSeeder
{
    /// <summary>
    /// Loose assemblies are the idempotent form of seeding: the registry stores exactly the path it
    /// was given, so the second run recognises its own work and does nothing.
    /// </summary>
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    /// <summary>
    /// The folder to scan: the one set in Settings when there is one, otherwise the container's
    /// <c>KAEO_MODULE_SEED_DIRECTORY</c>. The environment variable stays authoritative for the
    /// baked image, where no GUI ever ran to choose a folder.
    /// </summary>
    public static string? ResolveScanDirectory(string? configuredDirectory)
        => string.IsNullOrWhiteSpace(configuredDirectory) ? EnvironmentSettings.ModuleSeedDirectory : configuredDirectory;

    public static Task<ModuleScanResult> SeedAsync(ModuleHost host, string? seedDirectory)
        => SeedAsync(host, seedDirectory, CancellationToken.None);

    public static async Task<ModuleScanResult> SeedAsync(ModuleHost host, string? seedDirectory, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(seedDirectory))
            return ModuleScanResult.Empty;

        if (!Directory.Exists(seedDirectory))
        {
            Log.Debug("Module directory {Directory} does not exist; nothing to scan", seedDirectory);
            return ModuleScanResult.Empty;
        }

        List<string> candidates = ModuleDirectoryScanner.Discover(seedDirectory);
        if (candidates.Count == 0)
            return ModuleScanResult.Empty;

        // Reading the registry can fail on a sharing violation from a concurrent instance; seeding
        // is a convenience, so skip it rather than propagate.
        IReadOnlyList<ModuleRegistryEntry> registered;
        try
        {
            registered = host.GetRegistryEntries();
        }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            Log.Warning(ex, "Could not read the module registry; skipping module seeding this start");
            return ModuleScanResult.Empty;
        }

        HashSet<string> knownPaths = registered
            .Select(e => Path.GetFullPath(e.AssemblyPath))
            .ToHashSet(PathComparer);

        int imported = 0;
        int failed = 0;
        List<string> errors = [];

        foreach (string candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string full = Path.GetFullPath(candidate);
            if (knownPaths.Contains(full))
                continue;

            try
            {
                ModuleRegistryEntry entry = await host.ImportAsync(full).ConfigureAwait(false);
                imported++;
                Log.Information("Seeded module {Name} ({ModuleId}) from {Path}",
                    entry.Name, entry.ModuleId, full);
            }
            catch (InvalidOperationException ex)
            {
                // Two ordinary cases: a .kaeomod registers the path it was extracted to rather than
                // the package path, so a restart cannot recognise it by path and reaches the
                // duplicate-id guard; and a tree holding two builds of the same module hits it the
                // first time round. Expected, so it is not counted as a failure.
                Log.Debug("Skipping seed candidate {Path}: {Reason}", full, ex.Message);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or Microsoft.Data.Sqlite.SqliteException or System.Security.Cryptography.CryptographicException)
            {
                failed++;
                errors.Add($"{Path.GetFileName(full)}: {ex.Message}");
                Log.Warning(ex, "Could not seed the module at {Path}; continuing", full);
            }
        }

        return new ModuleScanResult(candidates.Count, imported, failed, errors);
    }
}

/// <summary>
/// What a directory scan did. <see cref="Found"/> counts candidates rather than modules: most
/// candidates are already registered and are skipped without an import attempt.
/// </summary>
internal sealed record ModuleScanResult(int Found, int Imported, int Failed, IReadOnlyList<string> Errors)
{
    public static ModuleScanResult Empty { get; } = new(0, 0, 0, []);
}
