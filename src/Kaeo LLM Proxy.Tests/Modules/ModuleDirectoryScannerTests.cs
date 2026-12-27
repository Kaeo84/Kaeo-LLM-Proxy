using System.Text;
using System.Text.Json;
using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Infrastructure.Modules;
using Kaeo.LlmProxy.Module.TeamCity;
using Xunit;

namespace Kaeo.LlmProxy.Tests.Modules;

/// <summary>
/// Discovery rules for the Settings-configured Modules folder: what counts as a module, how deep
/// the walk goes, and the guarantee that nothing in the scanned folder is ever executed.
/// </summary>
public sealed class ModuleDirectoryScannerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"kaeo-scan-{Guid.NewGuid():N}");

    public ModuleDirectoryScannerTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup of temp artifacts.
        }
    }

    // ── packages ────────────────────────────────────────────────────────────────

    [Fact]
    public void Discover_FindsKaeoModPackages_AtEveryLevel()
    {
        WriteFile(Path.Combine(_root, "one.kaeomod"), "package");
        WriteFile(Path.Combine(_root, "nested", "two.kaeomod"), "package");

        List<string> found = ModuleDirectoryScanner.Discover(_root);

        Assert.Contains(Path.Combine(_root, "one.kaeomod"), found);
        Assert.Contains(Path.Combine(_root, "nested", "two.kaeomod"), found);
    }

    [Fact]
    public void Discover_IgnoresPlainZipArchives()
    {
        // A .zip carries no manifest or signature to verify, so it is not an import candidate.
        WriteFile(Path.Combine(_root, "archive.zip"), "package");

        Assert.Empty(ModuleDirectoryScanner.Discover(_root));
    }

    // ── extracted module folders ────────────────────────────────────────────────

    [Fact]
    public void Discover_FindsDirectoryFromItsManifest()
    {
        string moduleDir = Path.Combine(_root, "chat", "1.0.0.1");
        WriteFile(Path.Combine(moduleDir, "Entry.dll"), "payload");
        WriteManifest(moduleDir, "Entry.dll");

        List<string> found = ModuleDirectoryScanner.Discover(_root);

        Assert.Equal(Path.Combine(moduleDir, "Entry.dll"), Assert.Single(found));
    }

    [Fact]
    public void Discover_ManifestNamingAMissingAssembly_IsNotAModule()
    {
        WriteManifest(Path.Combine(_root, "broken"), "Entry.dll");

        Assert.Empty(ModuleDirectoryScanner.Discover(_root));
    }

    [Fact]
    public void Discover_ManifestEscapingTheDirectory_IsIgnored()
    {
        WriteFile(Path.Combine(_root, "evil.dll"), "payload");
        WriteManifest(Path.Combine(_root, "escaped"), "../evil.dll");

        Assert.Empty(ModuleDirectoryScanner.Discover(_root));
    }

    [Fact]
    public void Discover_FindsLegacyFolderNamedModuleAssembly()
    {
        // The container bake layout: <seed>/<Name>/<Name>.dll. The DLL is not a real assembly, so
        // only the naming convention can recognise it — which is exactly the fallback's purpose.
        string moduleDir = Path.Combine(_root, "TeamCity");
        WriteFile(Path.Combine(moduleDir, "TeamCity.dll"), "not a real assembly");

        Assert.Equal(Path.Combine(moduleDir, "TeamCity.dll"), Assert.Single(ModuleDirectoryScanner.Discover(_root)));
    }

    [Fact]
    public void Discover_FindsModuleAssemblyByMetadata_WithoutAManifestOrNameMatch()
    {
        // Recognition reads metadata; the assembly is never loaded. The file name deliberately does
        // not match the folder so the convention fallback cannot be what matched.
        string source = typeof(TeamCityModule).Assembly.Location;
        string target = Path.Combine(_root, "bare", "Renamed.dll");
        WriteFile(target, File.ReadAllBytes(source));

        Assert.Equal(target, Assert.Single(ModuleDirectoryScanner.Discover(_root)));
    }

    [Fact]
    public void Discover_UnrelatedAssemblyFolder_IsNotAModule()
    {
        // Named so it does not collide with the folder, and not a managed assembly at all.
        WriteFile(Path.Combine(_root, "dependencies", "native.dll"), "MZ garbage");

        Assert.Empty(ModuleDirectoryScanner.Discover(_root));
    }

    [Fact]
    public void Discover_DoesNotDescendIntoARecognisedModuleDirectory()
    {
        // A module's payload folder is full of other DLLs and subfolders. None of them may be
        // reported as separate candidates once the folder itself has been recognised.
        string moduleDir = Path.Combine(_root, "module");
        WriteFile(Path.Combine(moduleDir, "Entry.dll"), "payload");
        WriteManifest(moduleDir, "Entry.dll");
        WriteFile(Path.Combine(moduleDir, "runtimes", "win-x64", "native.dll"), "MZ");
        WriteFile(Path.Combine(moduleDir, "deps", "Newtonsoft.Json.dll"), "MZ");

        Assert.Equal(Path.Combine(moduleDir, "Entry.dll"), Assert.Single(ModuleDirectoryScanner.Discover(_root)));
    }

    // ── depth ───────────────────────────────────────────────────────────────────

    [Fact]
    public void Discover_StopsAtTheDepthLimit()
    {
        // root/a/b/c is three levels deep, so a module there is still found.
        string atLimit = Path.Combine(_root, "a", "b", "c");
        WriteManifest(atLimit, "Entry.dll");
        WriteFile(Path.Combine(atLimit, "Entry.dll"), "payload");

        Assert.Single(ModuleDirectoryScanner.Discover(_root));

        // root/a/b/c/d is four, and is out of reach.
        string pastLimit = Path.Combine(atLimit, "d");
        WriteManifest(pastLimit, "Entry.dll");
        WriteFile(Path.Combine(pastLimit, "Entry.dll"), "payload");

        Assert.Single(ModuleDirectoryScanner.Discover(_root));
    }

    [Fact]
    public void Discover_HonoursAnExplicitDepthOverride()
    {
        string nested = Path.Combine(_root, "a", "b");
        WriteManifest(nested, "Entry.dll");
        WriteFile(Path.Combine(nested, "Entry.dll"), "payload");

        Assert.Empty(ModuleDirectoryScanner.Discover(_root, maxDepth: 1));
        Assert.Single(ModuleDirectoryScanner.Discover(_root, maxDepth: 2));
    }

    // ── robustness ──────────────────────────────────────────────────────────────

    [Fact]
    public void Discover_MissingRoot_ReturnsEmptyInsteadOfThrowing()
    {
        Assert.Empty(ModuleDirectoryScanner.Discover(Path.Combine(_root, "does-not-exist")));
    }

    [Fact]
    public void Discover_MalformedManifest_IsSkippedWithoutThrowing()
    {
        string dir = Path.Combine(_root, "junk");
        WriteFile(Path.Combine(dir, "manifest.json"), "{ this is not json");
        WriteFile(Path.Combine(dir, "Entry.dll"), "MZ");

        Assert.Empty(ModuleDirectoryScanner.Discover(_root));
    }

    // ── directory resolution ────────────────────────────────────────────────────

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ResolveScanDirectory_BlankFallsBackToTheEnvironmentValue(string? configured)
    {
        Assert.Equal(EnvironmentSettings.ModuleSeedDirectory, ModuleSeeder.ResolveScanDirectory(configured));
    }

    [Fact]
    public void ResolveScanDirectory_PrefersTheConfiguredFolder()
    {
        Assert.Equal(@"D:\modules", ModuleSeeder.ResolveScanDirectory(@"D:\modules"));
    }

    // ── helpers ─────────────────────────────────────────────────────────────────

    private static void WriteManifest(string directory, string entryAssembly)
    {
        // camelCase matches the manifest the package writer emits.
        string json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["id"] = "test-module",
            ["version"] = "1.0.0.1",
            ["entryAssembly"] = entryAssembly,
        });
        WriteFile(Path.Combine(directory, "manifest.json"), json);
    }

    private static void WriteFile(string path, string content)
        => WriteFile(path, Encoding.UTF8.GetBytes(content));

    private static void WriteFile(string path, byte[] content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
    }
}
