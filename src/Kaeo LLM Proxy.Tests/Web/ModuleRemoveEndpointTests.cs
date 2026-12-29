using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Infrastructure;
using Kaeo.LlmProxy.Infrastructure.Modules;
using Kaeo.LlmProxy.Services;
using Kaeo.LlmProxy.Web;
using Xunit;

namespace Kaeo.LlmProxy.Tests.Web;

/// <summary>
/// Dashboard module removal: the DELETE endpoint deregisters what the scan imported, refuses
/// unknown ids, and warns when the seed folder still holds the module's source so the operator
/// knows it will come back. Real Kestrel on ephemeral ports.
/// </summary>
[Collection("AppLogger")]
public sealed class ModuleRemoveEndpointTests : IDisposable
{
    private readonly List<string> _tempDirectories = [];

    public void Dispose()
    {
        foreach (string directory in _tempDirectories)
        {
            try
            {
                if (Directory.Exists(directory))
                    Directory.Delete(directory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup; a loaded module DLL may still be mapped.
            }
        }
    }

    [Fact]
    public async Task Remove_UnknownId_IsNotFound()
    {
        await using Bundle b = await CreateBundleAsync();

        HttpResponseMessage response = await b.Client.DeleteAsync("/api/modules/4242");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("not found", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Remove_ImportedPackage_DeregistersIt_AndNeedsNoWarning()
    {
        await using Bundle b = await CreateBundleAsync();
        string folder = CreateFolderWithPackage();

        HttpResponseMessage scan = await b.Client.PostAsync("/api/modules/scan",
            new StringContent(JsonSerializer.Serialize(new { directory = folder }),
                System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, scan.StatusCode);
        ModuleRegistryEntry entry = Assert.Single(b.Database.LoadModuleRegistry());

        HttpResponseMessage response = await b.Client.DeleteAsync($"/api/modules/{entry.Id}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(doc.RootElement.GetProperty("removed").GetBoolean());
        // The package was extracted into the data store, which removal deletes outright; the
        // seed folder held only the .kaeomod, which the importer never leaves a live path in.
        // Null properties are omitted from responses, so absence is the expected shape here.
        Assert.False(doc.RootElement.TryGetProperty("reseedWarning", out JsonElement warning)
            && warning.ValueKind != JsonValueKind.Null);

        Assert.Empty(b.Database.LoadModuleRegistry());

        // Removing twice is a 404, not a crash.
        HttpResponseMessage again = await b.Client.DeleteAsync($"/api/modules/{entry.Id}");
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
    }

    [Fact]
    public async Task Remove_SeededFolder_WarnsTheModuleWillComeBack()
    {
        // A module seeded in place from the configured Modules folder keeps its assembly path
        // inside that folder. Removal deregisters it, but the seeder re-imports the folder on the
        // next scan — the response has to say so and name the leftover.
        string seed = Path.Combine(Path.GetTempPath(), $"kaeo-remove-seed-{Guid.NewGuid():N}");
        string moduleDir = Path.Combine(seed, "kaeo-seedmod");
        _tempDirectories.Add(seed);
        Directory.CreateDirectory(moduleDir);
        const string dllName = "Kaeo LLM Proxy Module Web Search.dll";
        File.Copy(Path.Combine(AppContext.BaseDirectory, dllName),
            Path.Combine(moduleDir, "kaeo-seedmod.dll"));

        await using Bundle b = await CreateBundleAsync(s => s.ModuleDirectory = seed);

        HttpResponseMessage scan = await b.Client.PostAsync("/api/modules/scan",
            new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, scan.StatusCode);
        ModuleRegistryEntry entry = Assert.Single(b.Database.LoadModuleRegistry());
        Assert.StartsWith(seed, entry.AssemblyPath, StringComparison.OrdinalIgnoreCase);

        HttpResponseMessage response = await b.Client.DeleteAsync($"/api/modules/{entry.Id}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(doc.RootElement.GetProperty("removed").GetBoolean());
        string? warning = doc.RootElement.GetProperty("reseedWarning").GetString();
        Assert.NotNull(warning);
        Assert.Contains("re-imported", warning);
        Assert.Contains(Path.GetFileName(moduleDir), warning);
        Assert.Empty(b.Database.LoadModuleRegistry());
    }

    private string CreateFolderWithPackage()
    {
        string folder = Path.Combine(Path.GetTempPath(), $"kaeo-remove-{Guid.NewGuid():N}");
        string source = Path.Combine(Path.GetTempPath(), $"kaeo-remove-src-{Guid.NewGuid():N}");
        _tempDirectories.Add(folder);
        _tempDirectories.Add(source);
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(source);

        const string dllName = "Kaeo LLM Proxy Module Web Search.dll";
        File.Copy(Path.Combine(AppContext.BaseDirectory, dllName), Path.Combine(source, dllName));

        ModulePackageWriter.CreatePackage(source, Path.Combine(folder, "web-search-test.kaeomod"),
            new ModulePackageWriter.PackageIdentity("web-search-test", "1.0.0", dllName, Tfm: "net11.0"));
        return folder;
    }

    private async Task<Bundle> CreateBundleAsync(Action<AppSettings>? configureSettings = null)
    {
        // Packages extract under the database's directory, so each test needs its own; sharing
        // %TEMP% would make one test's extracted module collide with the next.
        string dataDirectory = Path.Combine(Path.GetTempPath(), $"kaeo-remove-data-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataDirectory);
        string dbPath = Path.Combine(dataDirectory, "kaeo.db");
        var settings = new AppSettings
        {
            ListenPort = GetFreePort(),
            ListenAddress = "localhost",
            AutoStartProxy = false,
            MaxLogEntries = 100,
        };
        settings.Logging.ApplicationDatabasePath = dbPath;
        configureSettings?.Invoke(settings);

        var database = new AppDatabase(settings.Logging);
        DashboardTestSession.SeedAdmin(database);
        var moduleHost = new ModuleHost(database, settings);
        var controller = new ProxyHostController(settings, database, moduleHost);

        settings.WebDashboard.Enabled = true;
        settings.WebDashboard.Port = GetFreePort();
        settings.WebDashboard.ListenAddress = "localhost";

        var host = new WebDashboardHost(settings, controller);
        await host.StartAsync();

        HttpClient client = DashboardTestSession.CreateClient(host.Url!, useCookies: true, timeout: TimeSpan.FromSeconds(30));
        await DashboardTestSession.SignInAdminAsync(client);

        return new Bundle
        {
            Host = host,
            Controller = controller,
            Database = database,
            Client = client,
            DbPath = dbPath,
            DataDirectory = dataDirectory,
        };
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed class Bundle : IAsyncDisposable
    {
        public required WebDashboardHost Host { get; init; }
        public required ProxyHostController Controller { get; init; }
        public required AppDatabase Database { get; init; }
        public required HttpClient Client { get; init; }
        public required string DbPath { get; init; }
        public required string DataDirectory { get; init; }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Host.DisposeAsync();
            await Controller.DisposeAsync();
            Database.Dispose();
            try
            {
                if (Directory.Exists(DataDirectory))
                    Directory.Delete(DataDirectory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A loaded module DLL may still be mapped.
            }
        }
    }
}
