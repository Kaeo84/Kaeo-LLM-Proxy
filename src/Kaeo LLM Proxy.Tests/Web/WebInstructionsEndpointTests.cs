using System.Net;
using System.Net.Http.Json;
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
/// Endpoint tests for the Instructions tab API: instruction-set CRUD, the rename-follows and
/// delete-clears guarantees for model mappings, validation, and the auth gate. Mirrors the
/// Kestrel Bundle pattern of <see cref="WebDashboardEndpointTests"/>.
/// </summary>
[Collection("AppLogger")]
public sealed class WebInstructionsEndpointTests
{
    [Fact]
    public async Task Instructions_CrudRoundTrip_ServesTextAndPersistsToDatabase()
    {
        await using Bundle b = await CreateBundleAsync();

        HttpResponseMessage created = await b.Client.PostAsJsonAsync("/api/instructions", new
        {
            name = "Concise",
            description = "Keep answers short",
            instructions = "Answer briefly.",
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        // The database seeds a default "Compaction" set, so look the created set up by name.
        using JsonDocument list = JsonDocument.Parse(await b.Client.GetStringAsync("/api/instructions"));
        JsonElement set = FindSet(list.RootElement, "Concise");
        Assert.Equal("Keep answers short", set.GetProperty("description").GetString());
        Assert.Equal("Answer briefly.", set.GetProperty("instructions").GetString());

        // The full text is persisted to the database, not just held in memory.
        InstructionSet stored = b.Database.LoadInstructionSets().Single(i => i.Name == "Concise");
        Assert.Equal("Answer briefly.", stored.Instructions);

        HttpResponseMessage edited = await b.Client.PutAsJsonAsync("/api/instructions/Concise", new
        {
            name = "Concise",
            description = (string?)null,
            instructions = "Answer briefly, no preamble.",
        });
        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);

        using JsonDocument afterEdit = JsonDocument.Parse(await b.Client.GetStringAsync("/api/instructions"));
        JsonElement updated = FindSet(afterEdit.RootElement, "Concise");
        Assert.Equal("Answer briefly, no preamble.", updated.GetProperty("instructions").GetString());
        Assert.False(updated.TryGetProperty("description", out JsonElement description) && description.ValueKind != JsonValueKind.Null);

        HttpResponseMessage deleted = await b.Client.DeleteAsync("/api/instructions/Concise");
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        Assert.DoesNotContain(b.Database.LoadInstructionSets(), i => i.Name == "Concise");
    }

    private static JsonElement FindSet(JsonElement array, string name) =>
        array.EnumerateArray().Single(e => string.Equals(e.GetProperty("name").GetString(), name, StringComparison.OrdinalIgnoreCase));

    [Fact]
    public async Task Instructions_DuplicateName_IsRejectedCaseInsensitively()
    {
        await using Bundle b = await CreateBundleAsync();

        HttpResponseMessage first = await b.Client.PostAsJsonAsync("/api/instructions", new
        {
            name = "Style",
            instructions = "First.",
        });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        HttpResponseMessage duplicate = await b.Client.PostAsJsonAsync("/api/instructions", new
        {
            name = "style",
            instructions = "Second.",
        });
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);

        await b.Client.PostAsJsonAsync("/api/instructions", new { name = "Tone", instructions = "Tone text." });

        // A rename onto another existing name is rejected too, and leaves the original untouched.
        HttpResponseMessage rename = await b.Client.PutAsJsonAsync("/api/instructions/Style", new
        {
            name = "Tone",
            instructions = "Renamed.",
        });
        Assert.Equal(HttpStatusCode.BadRequest, rename.StatusCode);

        using JsonDocument list = JsonDocument.Parse(await b.Client.GetStringAsync("/api/instructions"));
        JsonElement set = FindSet(list.RootElement, "Style");
        Assert.Equal("First.", set.GetProperty("instructions").GetString());
    }

    [Fact]
    public async Task Instructions_Validation_RejectsMissingNameOrInstructions()
    {
        await using Bundle b = await CreateBundleAsync();

        HttpResponseMessage noName = await b.Client.PostAsJsonAsync("/api/instructions", new
        {
            name = "   ",
            instructions = "Text.",
        });
        Assert.Equal(HttpStatusCode.BadRequest, noName.StatusCode);

        HttpResponseMessage noText = await b.Client.PostAsJsonAsync("/api/instructions", new
        {
            name = "Named",
            instructions = "",
        });
        Assert.Equal(HttpStatusCode.BadRequest, noText.StatusCode);

        // Only the seeded "Compaction" set exists; neither rejected write landed.
        Assert.DoesNotContain(b.Database.LoadInstructionSets(), i => i.Name == "Named");
    }

    [Fact]
    public async Task Instructions_Rename_FollowsReferencingMappings()
    {
        await using Bundle b = await CreateBundleAsync();

        await b.Client.PostAsJsonAsync("/api/instructions", new { name = "OldName", instructions = "Text." });
        HttpResponseMessage seeded = await b.Client.PostAsJsonAsync("/api/mappings", new ModelMapping
        {
            ProxyName = "alpha",
            ModelName = "alpha-upstream",
            UpstreamUrl = "http://localhost:1",
            InstructionSetName = "OldName",
        });
        Assert.Equal(HttpStatusCode.OK, seeded.StatusCode);

        HttpResponseMessage renamed = await b.Client.PutAsJsonAsync("/api/instructions/OldName", new
        {
            name = "NewName",
            instructions = "Text.",
        });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);

        // The mapping now references the new name, in memory and in the database.
        ModelMapping mapping = Assert.Single(b.Controller.Settings.ModelMappings);
        Assert.Equal("NewName", mapping.InstructionSetName);
        using JsonDocument mappings = JsonDocument.Parse(await b.Client.GetStringAsync("/api/mappings"));
        Assert.Equal("NewName", mappings.RootElement.EnumerateArray().Single().GetProperty("instructionSetName").GetString());
    }

    [Fact]
    public async Task Instructions_Delete_ClearsReferencingMappings()
    {
        await using Bundle b = await CreateBundleAsync();

        await b.Client.PostAsJsonAsync("/api/instructions", new { name = "Doomed", instructions = "Text." });
        await b.Client.PostAsJsonAsync("/api/mappings", new ModelMapping
        {
            ProxyName = "alpha",
            ModelName = "alpha-upstream",
            UpstreamUrl = "http://localhost:1",
            InstructionSetName = "Doomed",
        });
        await b.Client.PostAsJsonAsync("/api/mappings", new ModelMapping
        {
            ProxyName = "beta",
            ModelName = "beta-upstream",
            UpstreamUrl = "http://localhost:1",
        });

        HttpResponseMessage deleted = await b.Client.DeleteAsync("/api/instructions/Doomed");
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        using JsonDocument deletedDoc = JsonDocument.Parse(await deleted.Content.ReadAsStringAsync());
        Assert.Equal(1, deletedDoc.RootElement.GetProperty("clearedMappings").GetInt32());

        // The referencing mapping lost only its instruction set; the other mapping is untouched.
        ModelMapping alpha = b.Controller.Settings.ModelMappings.Single(m => m.ProxyName == "alpha");
        ModelMapping beta = b.Controller.Settings.ModelMappings.Single(m => m.ProxyName == "beta");
        Assert.Null(alpha.InstructionSetName);
        Assert.Null(beta.InstructionSetName);
        Assert.DoesNotContain(b.Database.LoadInstructionSets(), i => i.Name == "Doomed");
    }

    [Fact]
    public async Task Instructions_MissingSet_ReturnsNotFound()
    {
        await using Bundle b = await CreateBundleAsync();

        Assert.Equal(HttpStatusCode.NotFound,
            (await b.Client.PutAsJsonAsync("/api/instructions/Ghost", new { name = "Ghost", instructions = "Text." })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await b.Client.DeleteAsync("/api/instructions/Ghost")).StatusCode);
    }

    [Fact]
    public async Task Instructions_Anonymous_IsUnauthorized()
    {
        await using Bundle b = await CreateBundleAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, (await b.Anonymous.GetAsync("/api/instructions")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await b.Anonymous.PostAsJsonAsync("/api/instructions", new { name = "X", instructions = "Y" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await b.Anonymous.DeleteAsync("/api/instructions/X")).StatusCode);
    }

    private static async Task<Bundle> CreateBundleAsync()
    {
        string dbDirectory = Path.Combine(Path.GetTempPath(), $"kaeo-instructions-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dbDirectory);
        string dbPath = Path.Combine(dbDirectory, "kaeo.db");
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

        HttpClient client = DashboardTestSession.CreateClient(host.Url!, useCookies: true);
        await DashboardTestSession.SignInAdminAsync(client);

        return new Bundle
        {
            Host = host,
            Controller = controller,
            Database = database,
            Client = client,
            Anonymous = DashboardTestSession.CreateClient(host.Url!, useCookies: false),
            DbPath = dbPath,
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
        public required HttpClient Anonymous { get; init; }
        public required string DbPath { get; init; }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            Anonymous.Dispose();
            await Host.DisposeAsync();
            await Controller.DisposeAsync();
            Database.Dispose();
            try
            {
                string? directory = Path.GetDirectoryName(DbPath);
                if (directory is not null && Directory.Exists(directory))
                    Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
                // A lingering file handle is not worth failing teardown over.
            }
        }
    }
}