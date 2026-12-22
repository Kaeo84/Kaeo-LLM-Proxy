using Kaeo.LlmProxy.Core.Models;
using Serilog;

namespace Kaeo.LlmProxy.Infrastructure.Modules;

/// <summary>
/// Registers modules from a directory at startup, for deployments where nobody is going to
/// browse to an upload dialog: a container image that ships the standard modules read-only, or a
/// headless host pointed at a share.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="ModuleHost"/> deliberately never scans a directory on its own — modules are an
/// operator's explicit choice, persisted in <c>module_registry</c>. This class does not change
/// that: it is opt-in through <c>KAEO_MODULE_SEED_DIRECTORY</c>, it funnels everything through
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
    /// Loose assemblies are the idempotent form of seed: the registry stores exactly the path it
    /// was given, so the second run recognises its own work and does nothing.
    /// </summary>
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    public static async Task SeedAsync(ModuleHost host, string? seedDirectory)
    {
        if (string.IsNullOrWhiteSpace(seedDirectory))
            return;

        if (!Directory.Exists(seedDirectory))
        {
            Log.Debug("Module seed directory {Directory} does not exist; nothing to seed", seedDirectory);
            return;
        }

        List<string> candidates = Discover(seedDirectory);
        if (candidates.Count == 0)
            return;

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
            return;
        }

        HashSet<string> knownPaths = registered
            .Select(e => Path.GetFullPath(e.AssemblyPath))
            .ToHashSet(PathComparer);

        foreach (string candidate in candidates)
        {
            string full = Path.GetFullPath(candidate);
            if (knownPaths.Contains(full))
                continue;

            try
            {
                ModuleRegistryEntry entry = await host.ImportAsync(full).ConfigureAwait(false);
                Log.Information("Seeded module {Name} ({ModuleId}) from {Path}",
                    entry.Name, entry.ModuleId, full);
            }
            catch (InvalidOperationException ex)
            {
                // A .kaeomod registers the path it was extracted to, not the package path, so a
                // restart cannot recognise it by path and reaches here on the duplicate-id guard.
                // Expected for packaged seeds; a loose assembly never gets this far.
                Log.Debug("Skipping seed candidate {Path}: {Reason}", full, ex.Message);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or Microsoft.Data.Sqlite.SqliteException or System.Security.Cryptography.CryptographicException)
            {
                Log.Warning(ex, "Could not seed the module at {Path}; continuing", full);
            }
        }
    }

    /// <summary>
    /// Each immediate subdirectory contributes at most one module: a package if it carries one,
    /// otherwise the assembly named after the directory. Descending further would pick up a
    /// module's own dependency folders and its extracted payload, which are not import candidates.
    /// </summary>
    private static List<string> Discover(string seedDirectory)
    {
        List<string> found = [];

        foreach (string package in Directory.GetFiles(seedDirectory, "*.kaeomod"))
            found.Add(package);

        foreach (string subDirectory in Directory.EnumerateDirectories(seedDirectory))
        {
            string name = Path.GetFileName(subDirectory);
            string assembly = Path.Combine(subDirectory, name + ".dll");
            if (File.Exists(assembly))
                found.Add(assembly);
        }

        return found;
    }
}
