using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Infrastructure;
using Kaeo.LlmProxy.Infrastructure.Modules;
using Kaeo.LlmProxy.Services;
using Kaeo.LlmProxy.Web;
using Xunit;

namespace Kaeo.LlmProxy.Tests.Web;

/// <summary>
/// Installing a module makes it viewable and configurable; Enable is only what turns it on for
/// use. These tests pin that contract on the dashboard endpoints: a disabled (unloaded) module
/// still reports hasSettings, still serves its settings schema and persisted settings, and still
/// accepts a settings write — all answered from a throwaway probe instance that leaves the module
/// unloaded. Real Kestrel on ephemeral ports, same harness as the scan endpoint tests.
/// </summary>
[Collection("AppLogger")]
public sealed class ModuleDisabledSettingsEndpointTests : IDisposable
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
    public async Task DisabledModule_StillReportsHasSettings_AndServesSchemaAndConfig()
    {
        await using Bundle b = await CreateBundleAsync();
        ModuleRegistryEntry entry = await ImportAndDisableAsync(b);

        using (JsonDocument list = JsonDocument.Parse(await b.Client.GetStringAsync("/api/modules")))
        {
            JsonElement card = Assert.Single(list.RootElement.EnumerateArray());
            Assert.Equal(entry.Id, card.GetProperty("id").GetInt32());
            Assert.False(card.GetProperty("isEnabled").GetBoolean());
            Assert.False(card.GetProperty("isLoaded").GetBoolean());
            Assert.True(card.GetProperty("hasSettings").GetBoolean());
        }

        HttpResponseMessage schema = await b.Client.GetAsync($"/api/modules/{entry.Id}/config/schema");
        Assert.Equal(HttpStatusCode.OK, schema.StatusCode);
        using (JsonDocument schemaDoc = JsonDocument.Parse(await schema.Content.ReadAsStringAsync()))
        {
            Assert.True(schemaDoc.RootElement.TryGetProperty("groups", out JsonElement groups));
            Assert.Equal(JsonValueKind.Array, groups.ValueKind);
            Assert.True(groups.GetArrayLength() > 0);
        }

        using (JsonDocument before = JsonDocument.Parse(
                   await b.Client.GetStringAsync($"/api/modules/{entry.Id}/config")))
        {
            Assert.Equal(5, before.RootElement.GetProperty("maxResults").GetInt32());
        }

        // A settings write while disabled must persist and must not leave the module loaded.
        JsonNode doc = JsonNode.Parse(
            await b.Client.GetStringAsync($"/api/modules/{entry.Id}/config"))!;
        doc["maxResults"] = 8;
        HttpResponseMessage put = await b.Client.PutAsync($"/api/modules/{entry.Id}/config",
            new StringContent(doc.ToJsonString(), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        using (JsonDocument after = JsonDocument.Parse(
                   await b.Client.GetStringAsync($"/api/modules/{entry.Id}/config")))
        {
            Assert.Equal(8, after.RootElement.GetProperty("maxResults").GetInt32());
        }

        Assert.Empty(b.Controller.ModuleHost.LoadedModules);
        ModuleRegistryEntry afterToggle = Assert.Single(b.Database.LoadModuleRegistry());
        Assert.False(afterToggle.IsEnabled);
    }

    [Fact]
    public async Task EnabledModule_ServesConfigFromItsLiveInstance()
    {
        await using Bundle b = await CreateBundleAsync();
        ModuleRegistryEntry entry = await ImportAsync(b);

        // The scan imports and enables; the live instance answers, no probe needed.
        Assert.Single(b.Controller.ModuleHost.LoadedModules);

        using JsonDocument list = JsonDocument.Parse(await b.Client.GetStringAsync("/api/modules"));
        JsonElement card = Assert.Single(list.RootElement.EnumerateArray());
        Assert.True(card.GetProperty("isLoaded").GetBoolean());
        Assert.True(card.GetProperty("hasSettings").GetBoolean());

        HttpResponseMessage config = await b.Client.GetAsync($"/api/modules/{entry.Id}/config");
        Assert.Equal(HttpStatusCode.OK, config.StatusCode);
        using JsonDocument doc = JsonDocument.Parse(await config.Content.ReadAsStringAsync());
        Assert.Equal(5, doc.RootElement.GetProperty("maxResults").GetInt32());
    }

    [Fact]
    public async Task UnknownModule_ConfigSchemaAndPut_AreNotFound()
    {
        await using Bundle b = await CreateBundleAsync();

        Assert.Equal(HttpStatusCode.NotFound,
            (await b.Client.GetAsync("/api/modules/9999/config")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await b.Client.GetAsync("/api/modules/9999/config/schema")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await b.Client.PutAsync("/api/modules/9999/config",
            new StringContent("{}", Encoding.UTF8, "application/json"))).StatusCode);
    }

    // ── helpers ─────────────────────────────────────────────────────────────────

    private async Task<ModuleRegistryEntry> ImportAsync(Bundle b)
    {
        string folder = CreateFolderWithPackage();
        HttpResponseMessage scan = await b.Client.PostAsync("/api/modules/scan",
            new StringContent(JsonSerializer.Serialize(new { directory = folder }),
                Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, scan.StatusCode);
        return Assert.Single(b.Database.LoadModuleRegistry());
    }

    private async Task<ModuleRegistryEntry> ImportAndDisableAsync(Bundle b)
    {
        ModuleRegistryEntry entry = await ImportAsync(b);
        HttpResponseMessage toggle = await b.Client.PostAsync($"/api/modules/{entry.Id}/toggle",
            new StringContent(JsonSerializer.Serialize(new { enabled = false }),
                Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, toggle.StatusCode);
        Assert.Empty(b.Controller.ModuleHost.LoadedModules);
        return Assert.Single(b.Database.LoadModuleRegistry());
    }

    /// <summary>
    /// A scan root holding exactly one candidate: the package built from the real Web Search
    /// module DLL, which implements both IModuleSettingsJson and IModuleSettingsSchema — the
    /// same surfaces the Web Browsing crash was reported against.
    /// </summary>
    private string CreateFolderWithPackage()
    {
        string folder = Path.Combine(Path.GetTempPath(), $"kaeo-probe-{Guid.NewGuid():N}");
        string source = Path.Combine(Path.GetTempPath(), $"kaeo-probe-src-{Guid.NewGuid():N}");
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

    private async Task<Bundle> CreateBundleAsync()
    {
        // Packages extract under the database's directory, so each test needs its own.
        string dataDirectory = Path.Combine(Path.GetTempPath(), $"kaeo-probe-data-{Guid.NewGuid():N}");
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
