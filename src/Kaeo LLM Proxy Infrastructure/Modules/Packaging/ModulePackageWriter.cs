using System.IO.Compression;
using System.Security.Cryptography;

namespace Kaeo.LlmProxy.Infrastructure.Modules;

/// <summary>
/// Builds <c>.kaeomod</c> packages from a module output directory: hashes every payload file
/// into the manifest, optionally signs the manifest with a PKCS#8 PEM key. Used by the headless
/// CLI verbs and the ModuleBuild.targets pack step.
/// </summary>
internal static class ModulePackageWriter
{
    /// <summary>Package identity supplied by the caller (CLI flags / MSBuild properties).</summary>
    internal sealed record PackageIdentity(
        string Id,
        string Version,
        string EntryAssembly,
        string? Tfm = null,
        string? Rid = null,
        string? MinHostVersion = null);

    /// <summary>
    /// Creates a package from <paramref name="sourceDirectory"/>. <paramref name="privateKeyPem"/>
    /// (file content, not path) signs the manifest when provided; otherwise the package is unsigned.
    /// Returns the output package path.
    /// </summary>
    public static string CreatePackage(
        string sourceDirectory, string outputPath, PackageIdentity identity, string? privateKeyPem = null)
    {
        string sourceFull = Path.GetFullPath(sourceDirectory);
        if (!Directory.Exists(sourceFull))
            throw new ModulePackageException($"The module directory '{sourceDirectory}' does not exist.");

        string entryRelative = NormalizeRelative(identity.EntryAssembly, sourceFull);
        if (!File.Exists(Path.Combine(sourceFull, entryRelative.Replace('/', Path.DirectorySeparatorChar))))
            throw new ModulePackageException($"The entry assembly '{identity.EntryAssembly}' was not found under '{sourceDirectory}'.");

        // A module is a plugin: the host already runs a .NET runtime and already provides Core,
        // Infrastructure and the shared services, so a package only ever needs the module's own
        // assembly plus what the host does not carry. A self-contained publish drops the whole
        // runtime into the folder being packed, which would ship a second runtime tens of times
        // larger than the module and able to shadow the host's. Refuse it instead.
        string? runtimePayload = new[] { "coreclr.dll", "hostpolicy.dll", "libcoreclr.so" }
            .Select(name => Path.Combine(sourceFull, name))
            .FirstOrDefault(File.Exists);
        if (runtimePayload is not null)
            throw new ModulePackageException(
                $"'{Path.GetFileName(runtimePayload)}' is in '{sourceDirectory}', so this is a self-contained publish. " +
                "A module package must be framework-dependent — it reuses the host's runtime and shared assemblies. " +
                "Publish with --self-contained false and pack again.");

        Dictionary<string, string> files = new(StringComparer.Ordinal);
        foreach (string file in Directory.EnumerateFiles(sourceFull, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(sourceFull, file).Replace(Path.DirectorySeparatorChar, '/');
            if (relative is ModulePackageReader.ManifestEntryName or ModulePackageReader.SignatureEntryName)
                continue;
            if (relative.EndsWith(ModulePackageReader.PackageExtension, StringComparison.OrdinalIgnoreCase))
                continue;
            if (files.Count >= ModulePackageReader.MaxEntryCount)
                throw new ModulePackageException($"The module directory exceeds the {ModulePackageReader.MaxEntryCount} file cap.");
            using FileStream stream = File.OpenRead(file);
            files[relative] = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }

        ModulePackageManifest manifest = new()
        {
            Id = identity.Id,
            Version = identity.Version,
            EntryAssembly = entryRelative,
            Tfm = identity.Tfm,
            Rid = identity.Rid,
            MinHostVersion = identity.MinHostVersion,
            Files = files,
        };
        byte[] manifestBytes = manifest.Serialize();
        byte[]? signature = privateKeyPem is null ? null : ModuleSigning.SignManifest(manifestBytes, privateKeyPem);

        string outputFull = Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(outputFull)!);

        // The zip is built in a sibling temp file and only moved into place after it has
        // round-tripped through the reader. Packing runs inside the build and takes seconds for
        // the bigger modules, so a cancelled build or a killed host used to leave a half-written
        // .kaeomod at the published path; CI then staged that truncated file to the release share
        // and uploading it failed with "End of Central Directory record could not be found". A
        // leftover .tmp file is inert by comparison.
        string tempPath = outputFull + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (ZipArchive archive = ZipFile.Open(tempPath, ZipArchiveMode.Create))
            {
                WriteBytes(archive, ModulePackageReader.ManifestEntryName, manifestBytes);
                if (signature is not null)
                    WriteBytes(archive, ModulePackageReader.SignatureEntryName, signature);
                foreach (string relative in files.Keys)
                {
                    string filePath = Path.Combine(sourceFull, relative.Replace('/', Path.DirectorySeparatorChar));
                    archive.CreateEntryFromFile(filePath, relative, CompressionLevel.Optimal);
                }
            }

            // Round-trip through the reader so a produced package is guaranteed loadable.
            // A signed package is verified against its own public key here; trust enforcement
            // happens at load time against the configured trust list.
            IReadOnlyList<Kaeo.LlmProxy.Core.Models.TrustedModuleKey> roundTripKeys = [];
            if (privateKeyPem is not null)
            {
                using System.Security.Cryptography.ECDsa ecdsa = System.Security.Cryptography.ECDsa.Create();
                ecdsa.ImportFromPem(privateKeyPem);
                roundTripKeys =
                [
                    new Kaeo.LlmProxy.Core.Models.TrustedModuleKey
                    {
                        PublicKey = Convert.ToBase64String(ecdsa.ExportSubjectPublicKeyInfo()),
                    },
                ];
            }
            ModulePackageReader.ReadAndValidate(tempPath, roundTripKeys);

            // ZipArchiveMode.Create refuses an existing file, so the "rebuilds overwrite the old
            // package" behaviour moves here instead of pre-emptively deleting: the previous
            // package stays readable right up until the new one is known good.
            File.Move(tempPath, outputFull, overwrite: true);
        }
        catch
        {
            DeleteTemp(tempPath);
            throw;
        }

        return outputPath;
    }

    /// <summary>Best-effort removal of the staging file; a leftover is never loaded.</summary>
    private static void DeleteTemp(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Resolves the entry assembly argument (absolute or relative to the source directory) to a
    /// safe zip-style relative path inside the directory.
    /// </summary>
    public static string NormalizeRelative(string entryAssembly, string sourceFull)
    {
        string combined = Path.IsPathRooted(entryAssembly)
            ? entryAssembly
            : Path.Combine(sourceFull, entryAssembly);
        string full = Path.GetFullPath(combined);
        if (!full.StartsWith(sourceFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ModulePackageException($"The entry assembly '{entryAssembly}' is outside the module directory.");
        return Path.GetRelativePath(sourceFull, full).Replace(Path.DirectorySeparatorChar, '/');
    }

    private static void WriteBytes(ZipArchive archive, string name, byte[] bytes)
    {
        ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        using Stream stream = entry.Open();
        stream.Write(bytes, 0, bytes.Length);
    }
}