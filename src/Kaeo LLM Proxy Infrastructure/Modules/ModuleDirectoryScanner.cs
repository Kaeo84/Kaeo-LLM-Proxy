using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using Serilog;

namespace Kaeo.LlmProxy.Infrastructure.Modules;

/// <summary>
/// Finds import candidates inside a folder the operator pointed the proxy at: extracted module
/// folders and <c>.kaeomod</c> packages alike.
/// </summary>
/// <remarks>
/// <para>
/// Discovery is deliberately conservative because it runs against an arbitrary directory on the
/// operator's machine, and everything it returns is later handed to
/// <see cref="ModuleHost.ImportAsync"/>, which is where the real checks live. A directory counts
/// as a module directory when it holds a <c>manifest.json</c> naming an entry assembly (the layout
/// an extracted package leaves behind) or a managed assembly that declares a type implementing
/// <c>IKaeoModule</c>. The second test reads assembly metadata rather than loading the assembly,
/// so nothing from the scanned folder is ever executed here.
/// </para>
/// <para>
/// Once a directory is recognised the walk stops descending into it. A module's output folder is
/// full of other DLLs — its own dependencies, <c>runtimes/</c> subfolders, native libraries — and
/// none of them are import candidates.
/// </para>
/// </remarks>
internal static class ModuleDirectoryScanner
{
    /// <summary>
    /// How many directory levels below the configured root are searched. Three is enough for the
    /// layouts that matter in practice — a folder of module folders, the proxy's own
    /// <c>Modules/{id}/{version}/</c> extraction tree, or a <c>bin/Release/{tfm}</c> output tree —
    /// without wandering into a whole source tree.
    /// </summary>
    public const int MaxDepth = 3;

    private const string ModuleInterfaceName = "IKaeoModule";
    private const string ModuleInterfaceNamespace = "Kaeo.LlmProxy.Core.Modules";

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>
    /// Returns every package and module entry assembly under <paramref name="root"/>, deepest
    /// first within each directory. Never throws for an unreadable directory — an inaccessible
    /// corner of the tree is skipped, not fatal.
    /// </summary>
    public static List<string> Discover(string root, int maxDepth = MaxDepth)
    {
        List<string> found = [];
        Scan(root, 0, Math.Max(0, maxDepth), found);
        return found;
    }

    private static void Scan(string directory, int depth, int maxDepth, List<string> found)
    {
        List<string> packages = SafeGetFiles(directory, "*" + ModulePackageReader.PackageExtension);
        found.AddRange(packages);

        if (TryResolveEntryAssembly(directory, out string? entry))
        {
            found.Add(entry!);
            return;
        }

        if (depth >= maxDepth)
            return;

        foreach (string child in SafeGetDirectories(directory))
        {
            if ((GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                continue; // never follow a link: it can point back up the tree
            Scan(child, depth + 1, maxDepth, found);
        }
    }

    /// <summary>
    /// Decides whether <paramref name="directory"/> is a module directory and, if so, which
    /// assembly to import. Three tiers, cheapest first: the manifest an extracted package leaves
    /// beside its payload, a metadata probe for an <c>IKaeoModule</c> implementation, and finally
    /// the historical convention that the module assembly is named after its folder.
    /// </summary>
    private static bool TryResolveEntryAssembly(string directory, out string? entry)
    {
        entry = null;

        string manifestPath = Path.Combine(directory, ModulePackageReader.ManifestEntryName);
        if (File.Exists(manifestPath)
            && TryReadEntryAssembly(manifestPath, directory, out string? fromManifest))
        {
            entry = fromManifest;
            return true;
        }

        List<string> matches = SafeGetFiles(directory, "*.dll");
        matches.Sort(StringComparer.OrdinalIgnoreCase);

        string folderName = Path.GetFileName(directory.TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

        string? nameMatch = matches.FirstOrDefault(d =>
            string.Equals(Path.GetFileNameWithoutExtension(d), folderName, StringComparison.OrdinalIgnoreCase));

        foreach (string candidate in matches)
        {
            if (DeclaresModuleImplementation(candidate))
            {
                entry = nameMatch ?? candidate;
                return true;
            }
        }

        // Legacy layout used by the container bake: <seed>/<Name>/<Name>.dll. The metadata probe
        // normally catches this too, but the convention is documented and cheap to honour, so a
        // probe that cannot read an assembly does not silently drop a module.
        if (nameMatch is not null)
        {
            entry = nameMatch;
            return true;
        }

        return false;
    }

    private static bool TryReadEntryAssembly(string manifestPath, string directory, out string? entry)
    {
        entry = null;
        try
        {
            ModulePackageManifest? manifest = JsonSerializer.Deserialize<ModulePackageManifest>(
                File.ReadAllBytes(manifestPath), ManifestJsonOptions);

            string relative = manifest?.EntryAssembly?.Trim() ?? string.Empty;
            if (relative.Length == 0)
                return false;

            string full = Path.GetFullPath(Path.Combine(directory,
                relative.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar)));

            string root = Path.GetFullPath(directory + Path.DirectorySeparatorChar);
            if (!full.StartsWith(root, OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal) || !File.Exists(full))
            {
                return false;
            }

            entry = full;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException)
        {
            Log.Debug(ex, "Ignoring unreadable module manifest {Manifest}", manifestPath);
            return false;
        }
    }

    /// <summary>
    /// True when the assembly declares a non-abstract type implementing
    /// <see cref="ModuleInterfaceNamespace"/>.<c>IKaeoModule</c>. Reads metadata only — the
    /// assembly is never loaded or executed — so scanning an untrusted folder stays safe.
    /// </summary>
    private static bool DeclaresModuleImplementation(string assemblyPath)
    {
        try
        {
            using FileStream stream = new(assemblyPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using PEReader peReader = new(stream);
            if (!peReader.HasMetadata)
                return false;

            MetadataReader reader = peReader.GetMetadataReader();
            foreach (TypeDefinitionHandle typeHandle in reader.TypeDefinitions)
            {
                TypeDefinition type = reader.GetTypeDefinition(typeHandle);
                // Only a concrete class can be the module entry point.
                if ((type.Attributes & (TypeAttributes.Abstract | TypeAttributes.Interface)) != 0)
                    continue;

                foreach (InterfaceImplementationHandle interfaceHandle in type.GetInterfaceImplementations())
                {
                    InterfaceImplementation implementation = reader.GetInterfaceImplementation(interfaceHandle);
                    if (implementation.Interface.Kind != HandleKind.TypeReference)
                        continue;

                    TypeReference reference = reader.GetTypeReference((TypeReferenceHandle)implementation.Interface);
                    if (reader.GetString(reference.Name) != ModuleInterfaceName)
                        continue;
                    if (reader.GetString(reference.Namespace) != ModuleInterfaceNamespace)
                        continue;

                    return true;
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException or EndOfStreamException or InvalidDataException)
        {
            // Native DLLs, satellite assemblies, and files another process is mid-write all land
            // here. They are simply not modules.
            return false;
        }
    }

    private static List<string> SafeGetFiles(string directory, string pattern)
    {
        try
        {
            return [.. Directory.EnumerateFiles(directory, pattern)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Log.Debug(ex, "Could not list {Pattern} in {Directory}", pattern, directory);
            return [];
        }
    }

    private static List<string> SafeGetDirectories(string directory)
    {
        try
        {
            return [.. Directory.EnumerateDirectories(directory)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Log.Debug(ex, "Could not list subdirectories of {Directory}", directory);
            return [];
        }
    }

    private static FileAttributes GetAttributes(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return FileAttributes.Normal;
        }
    }
}
