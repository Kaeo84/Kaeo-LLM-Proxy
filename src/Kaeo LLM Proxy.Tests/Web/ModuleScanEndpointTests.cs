using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Infrastructure;
using Kaeo.LlmProxy.Infrastructure.Modules;
using Kaeo.LlmProxy.Services;
using Kaeo.LlmProxy.Web;
using Xunit;

namespace Kaeo.LlmProxy.Tests.Web;

/// <summary>
/// The Settings-configured Modules folder: the scan endpoint's discovery round-trip and the
/// validation that keeps the configured path absolute. Real Kestrel on ephemeral ports.
/// </summary>
[Collection("AppLogger")]
public sealed class ModuleScanEndpointTests : IDisposable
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
    public async Task Scan_WithNoFolderConfigured_IsRefused()
    {
        await using Bundle b = await CreateBundleAsync();

        HttpResponseMessage response = await PostAsync(b.Client, "{}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("No Modules folder", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Scan_NonExistentFolder_IsRefused()
    {
        await using Bundle b = await CreateBundleAsync();
        string missing = Path.Combine(Path.GetTempPath(), $"kaeo-scan-missing-{Guid.NewGuid():N}");

        HttpResponseMessage response = await PostAsync(b.Client,
            JsonSerializer.Serialize(new { directory = missing }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("does not exist", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Scan_PackageInAFolder_ImportsIt_AndIsIdempotent()
    {
        await using Bundle b = await CreateBundleAsync();
        string folder = CreateFolderWithPackage();

        HttpResponseMessage first = await PostAsync(b.Client,
            JsonSerializer.Serialize(new { directory = folder }));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        using JsonDocument doc = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        Assert.Equal(folder, doc.RootElement.GetProperty("directory").GetString());
        Assert.Equal(1, doc.RootElement.GetProperty("found").GetInt32());
        Assert.Equal(1, doc.RootElement.GetProperty("imported").GetInt32());
        Assert.Equal(0, doc.RootElement.GetProperty("failed").GetInt32());

        ModuleRegistryEntry entry = Assert.Single(b.Database.LoadModuleRegistry());
        // The registry records what the loaded module reports about itself, not the package's
        // manifest identity; only the extraction folder is named after the manifest.
        Assert.Equal("kaeo.websearch", entry.ModuleId);
        Assert.Contains(Path.Combine("Modules", "web-search-test", "1.0.0"), entry.AssemblyPath);

        // The registry is the source of truth once the rows exist, so a second scan must not
        // re-import or report a failure for the module it already knows about.
        using JsonDocument second = JsonDocument.Parse(
            await (await PostAsync(b.Client, JsonSerializer.Serialize(new { directory = folder })))
            .Content.ReadAsStringAsync());
        Assert.Equal(1, second.RootElement.GetProperty("found").GetInt32());
        Assert.Equal(0, second.RootElement.GetProperty("imported").GetInt32());
        Assert.Equal(0, second.RootElement.GetProperty("failed").GetInt32());
        Assert.Single(b.Database.LoadModuleRegistry());
    }

    [Fact]
    public async Task Scan_UsesTheConfiguredFolder_WhenTheBodyOmitsOne()
    {
        string folder = CreateFolderWithPackage();
        await using Bundle b = await CreateBundleAsync(settings => settings.ModuleDirectory = folder);

        HttpResponseMessage response = await PostAsync(b.Client, "{}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(folder, doc.RootElement.GetProperty("directory").GetString());
        Assert.Equal(1, doc.RootElement.GetProperty("imported").GetInt32());
    }

    [Fact]
    public async Task Settings_RelativeModuleDirectory_IsRefused()
    {
        await using Bundle b = await CreateBundleAsync();

        HttpResponseMessage response = await PutAsync(b.Client, JsonSerializer.Serialize(new
        {
            moduleDirectory = @"modules",
        }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("absolute", await response.Content.ReadAsStringAsync());
        Assert.Null(b.Database.LoadRuntimeSettings().ModuleDirectory);
    }

    [Fact]
    public async Task Settings_ModuleDirectory_RoundTripsAndClears()
    {
        await using Bundle b = await CreateBundleAsync();
        string folder = CreateFolderWithPackage();

        Assert.Equal(HttpStatusCode.OK, (await PutAsync(b.Client,
            JsonSerializer.Serialize(new { moduleDirectory = folder }))).StatusCode);

        using JsonDocument view = JsonDocument.Parse(await b.Client.GetStringAsync("/api/settings"));
        Assert.Equal(folder, view.RootElement.GetProperty("moduleDirectory").GetString());
        Assert.Equal(folder, b.Database.LoadRuntimeSettings().ModuleDirectory);

        // An empty string clears it rather than storing a blank path.
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(b.Client,
            JsonSerializer.Serialize(new { moduleDirectory = "" }))).StatusCode);
        Assert.Null(b.Database.LoadRuntimeSettings().ModuleDirectory);
    }

    // ── helpers ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// A scan root holding exactly one candidate: the package. The DLL that feeds the package
    /// lives outside the root, otherwise the loose copy would be discovered as a second module.
    /// </summary>
    private string CreateFolderWithPackage()
    {
        string folder = Path.Combine(Path.GetTempPath(), $"kaeo-scan-{Guid.NewGuid():N}");
        string source = Path.Combine(Path.GetTempPath(), $"kaeo-scan-src-{Guid.NewGuid():N}");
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

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string body)
        => await client.PostAsync("/api/modules/scan",
            new StringContent(body, Encoding.UTF8, "application/json"));

    private static async Task<HttpResponseMessage> PutAsync(HttpClient client, string body)
        => await client.PutAsync("/api/settings",
            new StringContent(body, Encoding.UTF8, "application/json"));

    private async Task<Bundle> CreateBundleAsync(Action<AppSettings>? configureSettings = null)
    {
        // Packages extract under the database's directory, so each test needs its own; sharing
        // %TEMP% would make one test's extracted module collide with the next.
        string dataDirectory = Path.Combine(Path.GetTempPath(), $"kaeo-scan-data-{Guid.NewGuid():N}");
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
