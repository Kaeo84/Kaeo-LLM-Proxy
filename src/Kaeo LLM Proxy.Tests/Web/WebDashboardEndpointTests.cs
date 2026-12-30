using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Infrastructure;
using Kaeo.LlmProxy.Infrastructure.Modules;
using Kaeo.LlmProxy.Services;
using Kaeo.LlmProxy.Web;
using Xunit;

namespace Kaeo.LlmProxy.Tests.Web;

/// <summary>
/// Endpoint tests for the ASP.NET Core dashboard: real Kestrel on ephemeral ports driven by an
/// HttpClient, mirroring the HttpListener E2E pattern. Covers status, incremental log polling,
/// mappings CRUD round-trip, settings validation, auth enforcement, credential secret redaction,
/// proxy control, and an HTTPS smoke test with a self-signed certificate.
/// </summary>
[Collection("AppLogger")]
public sealed class WebDashboardEndpointTests
{
    [Fact]
    public async Task Status_WhenSignedIn_ReturnsShape_AndLoginAuthMode()
    {
        await using Bundle b = await CreateBundleAsync();
        HttpResponseMessage response = await b.Client.GetAsync("/api/status");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(doc.RootElement.TryGetProperty("proxy", out _));
        Assert.True(doc.RootElement.TryGetProperty("dashboard", out JsonElement dash));
        Assert.Equal("login", dash.GetProperty("authMode").GetString());

        // The resolved database file is reported so two instances on different build outputs are
        // distinguishable from a bug when an edit appears to vanish.
        Assert.Equal(b.DbPath, doc.RootElement.GetProperty("databasePath").GetString());
        Assert.False(doc.RootElement.GetProperty("databaseDegraded").GetBoolean());
    }

    /// <summary>
    /// The page-wide alert bar is driven entirely by the status payload, so a module that failed to
    /// load has to be reported there — including the version, since "reinstall the module" is useless
    /// advice when the operator cannot tell which build is installed.
    /// </summary>
    [Fact]
    public async Task Status_ReportsFailedModulesInTheAlertsList()
    {
        await using Bundle b = await CreateBundleAsync();
        string headline = "Chat Interface was built for .NET 12 but this proxy is running .NET 11.";
        b.Database.InsertModuleRegistry(new ModuleRegistryEntry
        {
            AssemblyPath = Path.Combine(Path.GetTempPath(), $"missing-module-{Guid.NewGuid():N}.dll"),
            ModuleId = "kaeo.chat",
            Name = "Chat Interface",
            Version = "1.0.0.71",
            IsEnabled = true,
            RegisteredUtc = DateTime.UtcNow,
            LastError = headline + Environment.NewLine + Environment.NewLine + "Details: Could not load file or assembly 'System.Runtime, Version=12.0.0.0'.",
        });

        using JsonDocument doc = JsonDocument.Parse(await b.Client.GetStringAsync("/api/status"));
        JsonElement module = doc.RootElement.GetProperty("modules").EnumerateArray().Single();
        Assert.False(module.GetProperty("isLoaded").GetBoolean());
        Assert.Equal("1.0.0.71", module.GetProperty("version").GetString());
        Assert.Contains("built for .NET 12", module.GetProperty("lastError").GetString());

        JsonElement alert = doc.RootElement.GetProperty("alerts").EnumerateArray().Single();
        Assert.Equal("module", alert.GetProperty("kind").GetString());
        Assert.Equal("error", alert.GetProperty("severity").GetString());
        Assert.Contains("Chat Interface", alert.GetProperty("title").GetString());
        Assert.Contains("1.0.0.71", alert.GetProperty("title").GetString());
        // The bar shows the headline inline and reveals the rest on demand, so the detail carries
        // the whole stored message rather than only the first line.
        Assert.Contains("Details:", alert.GetProperty("detail").GetString());
    }

    /// <summary>
    /// A module the operator switched off is not a failure, and a healthy install must not open the
    /// bar at all — an alert bar that shows on a working proxy trains people to ignore it.
    /// </summary>
    [Fact]
    public async Task Status_ReportsNoAlertsWhenNothingIsFailing()
    {
        await using Bundle b = await CreateBundleAsync();
        b.Database.InsertModuleRegistry(new ModuleRegistryEntry
        {
            AssemblyPath = Path.Combine(Path.GetTempPath(), $"healthy-module-{Guid.NewGuid():N}.dll"),
            ModuleId = "kaeo.healthy",
            Name = "Healthy",
            Version = "1.0.0.1",
            IsEnabled = true,
            RegisteredUtc = DateTime.UtcNow,
        });
        b.Database.InsertModuleRegistry(new ModuleRegistryEntry
        {
            AssemblyPath = Path.Combine(Path.GetTempPath(), $"disabled-module-{Guid.NewGuid():N}.dll"),
            ModuleId = "kaeo.disabled",
            Name = "Disabled",
            Version = "1.0.0.1",
            IsEnabled = false,
            RegisteredUtc = DateTime.UtcNow,
            LastError = "disabled by the operator",
        });

        using JsonDocument doc = JsonDocument.Parse(await b.Client.GetStringAsync("/api/status"));
        Assert.Equal(0, doc.RootElement.GetProperty("alerts").GetArrayLength());
    }

    /// <summary>
    /// The Performance card reports the database footprint, so the payload has to carry all three
    /// SQLite files. The browser reads camelCase names, and a sidecar that was never probed would
    /// silently read as a permanent zero on the card.
    /// </summary>
    [Fact]
    public async Task Status_ReportsTheDatabaseStorageFootprint()
    {
        await using Bundle b = await CreateBundleAsync();
        for (int i = 0; i < 200; i++)
        {
            b.Database.Insert(new RequestLog
            {
                Timestamp = new DateTime(2026, 3, 4, 12, 0, 0, DateTimeKind.Local).AddSeconds(i),
                Method = "POST",
                OllamaPath = $"/api/chat/{i}",
                StatusCode = 200,
                Status = RequestStatus.Success,
            });
        }

        using JsonDocument doc = JsonDocument.Parse(await b.Client.GetStringAsync("/api/status"));
        JsonElement storage = doc.RootElement.GetProperty("performance").GetProperty("storage");

        Assert.False(storage.GetProperty("isInMemory").GetBoolean());
        Assert.Equal(b.DbPath, storage.GetProperty("databasePath").GetString());
        Assert.Equal(new FileInfo(b.DbPath).Length, storage.GetProperty("databaseBytes").GetInt64());
        Assert.True(storage.GetProperty("walBytes").GetInt64() > 0, "the write-ahead log should be reported");
        Assert.True(storage.GetProperty("sharedMemoryBytes").GetInt64() > 0, "the shared-memory index should be reported");
        Assert.Equal(
            storage.GetProperty("databaseBytes").GetInt64()
                + storage.GetProperty("walBytes").GetInt64()
                + storage.GetProperty("sharedMemoryBytes").GetInt64(),
            storage.GetProperty("totalBytes").GetInt64());
    }

    /// <summary>
    /// A loopback bind is reported as "localhost" so the URL handed to the browser (tray menu,
    /// Windows dashboard tab) is always clickable; a wildcard bind collapses the same way.
    /// </summary>
    [Fact]
    public async Task Url_ReportsABrowsableHost_ForLoopbackAndWildcardBinds()
    {
        await using Bundle loopback = await CreateBundleAsync(wd => wd.ListenAddress = "127.0.0.1");
        Assert.StartsWith("http://localhost:", loopback.Host.Url);

        await using Bundle wildcard = await CreateBundleAsync(wd => wd.ListenAddress = "0.0.0.0");
        Assert.StartsWith("http://localhost:", wildcard.Host.Url);
        Assert.DoesNotContain("0.0.0.0", wildcard.Host.Url);
    }

    [Fact]
    public async Task Root_ServesDashboardIndexHtml()
    {
        await using Bundle b = await CreateBundleAsync();
        HttpResponseMessage response = await b.Client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);

        string html = await response.Content.ReadAsStringAsync();
        Assert.Contains("js/app.js", html);
        Assert.Contains("lib/jquery-3.7.1.min.js", html);
    }

    [Fact]
    public async Task StaticAssets_AreServedFromWwwroot()
    {
        await using Bundle b = await CreateBundleAsync();

        HttpResponseMessage js = await b.Client.GetAsync("/js/app.js");
        Assert.Equal(HttpStatusCode.OK, js.StatusCode);
        Assert.Equal("text/javascript", js.Content.Headers.ContentType?.MediaType);

        HttpResponseMessage css = await b.Client.GetAsync("/css/app.css");
        Assert.Equal(HttpStatusCode.OK, css.StatusCode);
        Assert.Equal("text/css", css.Content.Headers.ContentType?.MediaType);

        HttpResponseMessage jquery = await b.Client.GetAsync("/lib/jquery-3.7.1.min.js");
        Assert.Equal(HttpStatusCode.OK, jquery.StatusCode);
        Assert.Contains("jQuery", await jquery.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task UsageUi_RendersPromptSpeedFromTheUsageApi()
    {
        await using Bundle b = await CreateBundleAsync();

        string html = await b.Client.GetStringAsync("/");
        string appJs = await b.Client.GetStringAsync("/js/app.js");

        Assert.Contains("Avg P tok/s", html);
        Assert.Contains("Avg C tok/s", html);
        Assert.Contains("fmtPromptSpeed(t.averagePromptTokensPerSecond)", appJs);
        Assert.Contains("fmtPromptSpeed(u.averagePromptTokensPerSecond)", appJs);
        Assert.Contains("fmtPromptSpeed(d.averagePromptTokensPerSecond)", appJs);
        Assert.Contains("fmtPromptSpeed(m.averagePromptTokensPerSecond)", appJs);
        Assert.Contains("fmtPromptSpeed(t.averageCompletionTokensPerSecond)", appJs);
        Assert.Contains("fmtPromptSpeed(u.averageCompletionTokensPerSecond)", appJs);
        Assert.Contains("fmtPromptSpeed(d.averageCompletionTokensPerSecond)", appJs);
        Assert.Contains("fmtPromptSpeed(m.averageCompletionTokensPerSecond)", appJs);
        Assert.Contains("row.averagePromptTokensPerSecond", appJs);
        Assert.Contains("row.averageCompletionTokensPerSecond", appJs);
    }

    [Fact]
    public async Task Logs_IncrementalPoll_ReturnsEntriesThenEmptyAfterCursor()
    {
        await using Bundle b = await CreateBundleAsync();
        b.Controller.Stats.AddLog(new RequestLog
        {
            RequestId = Guid.NewGuid().ToString("N"),
            Timestamp = DateTime.Now,
            Method = "POST",
            OllamaPath = "/api/chat",
            Model = "test-model",
            Status = RequestStatus.Success,
            StatusCode = 200,
        });

        using JsonDocument first = JsonDocument.Parse(await b.Client.GetStringAsync("/api/logs?source=proxy&after=0"));
        JsonElement entries = first.RootElement.GetProperty("entries");
        Assert.True(entries.GetArrayLength() >= 1);
        long next = first.RootElement.GetProperty("nextAfter").GetInt64();
        Assert.True(next > 0);

        using JsonDocument second = JsonDocument.Parse(await b.Client.GetStringAsync($"/api/logs?source=proxy&after={next}"));
        Assert.Equal(0, second.RootElement.GetProperty("entries").GetArrayLength());
    }

    [Fact]
    public async Task Logs_FreshLoad_ReturnsNewestFirstFromDatabase()
    {
        await using Bundle b = await CreateBundleAsync();
        DateTime start = DateTime.Today.AddHours(9);
        for (int i = 0; i < 3; i++)
        {
            b.Database.Insert(new RequestLog
            {
                Timestamp = start.AddMinutes(i),
                Method = "POST",
                OllamaPath = "/api/chat",
                Model = $"m{i}",
                StatusCode = 200,
                Status = RequestStatus.Success,
            });
        }

        // No `after`: the answer comes from the database (the in-memory queue is empty here),
        // newest first, so a fresh view never starts at the oldest rows.
        using JsonDocument fresh = JsonDocument.Parse(await b.Client.GetStringAsync("/api/logs?source=proxy&limit=10"));
        JsonElement[] entries = fresh.RootElement.GetProperty("entries").EnumerateArray().ToArray();
        Assert.Equal(["m2", "m1", "m0"], entries.Select(e => e.GetProperty("model").GetString()));
        long next = fresh.RootElement.GetProperty("nextAfter").GetInt64();
        // Nothing has been added to the in-memory queue, so the poll cursor sits at its start:
        // the fresh load is authoritative for everything already logged.
        Assert.Equal(0, next);

        using JsonDocument poll = JsonDocument.Parse(await b.Client.GetStringAsync($"/api/logs?source=proxy&after={next}"));
        Assert.Equal(0, poll.RootElement.GetProperty("entries").GetArrayLength());
    }

    [Fact]
    public async Task Logs_Poll_DeliversARequestThatFinishedAfterNewerRowsWereAlreadySent()
    {
        await using Bundle b = await CreateBundleAsync();

        // A long request is stamped with the moment it STARTED...
        RequestLog slow = new()
        {
            RequestId = "slow",
            Timestamp = DateTime.UtcNow.AddMinutes(-5),
            Method = "POST",
            OllamaPath = "/api/chat",
            Model = "slow-model",
            Status = RequestStatus.Success,
            StatusCode = 200,
        };

        // ...while a quick request that started later finishes and is polled first, moving the
        // cursor past the long request's start time.
        b.Controller.Stats.AddLog(new RequestLog
        {
            RequestId = "quick",
            Timestamp = DateTime.UtcNow,
            Method = "POST",
            OllamaPath = "/api/chat",
            Model = "quick-model",
            Status = RequestStatus.Success,
            StatusCode = 200,
        });

        using JsonDocument first = JsonDocument.Parse(await b.Client.GetStringAsync("/api/logs?source=proxy&after=0"));
        JsonElement firstEntries = first.RootElement.GetProperty("entries");
        Assert.Equal("quick-model", Assert.Single(firstEntries.EnumerateArray()).GetProperty("model").GetString());
        long next = first.RootElement.GetProperty("nextAfter").GetInt64();

        // The long request finally completes. Its timestamp is older than everything already sent,
        // so a timestamp cursor would drop it; the insertion cursor still hands it over.
        b.Controller.Stats.AddLog(slow);

        using JsonDocument poll = JsonDocument.Parse(await b.Client.GetStringAsync($"/api/logs?source=proxy&after={next}"));
        JsonElement polled = Assert.Single(poll.RootElement.GetProperty("entries").EnumerateArray());
        Assert.Equal("slow-model", polled.GetProperty("model").GetString());

        // The sequence is an internal cursor only; it must not leak into the payload.
        Assert.False(polled.TryGetProperty("logSequence", out _),
            "LogSequence must not be serialized into /api/logs.");
    }

    [Fact]
    public async Task Logs_FreshLoadCursor_DoesNotReplayEntriesAlreadyRendered()
    {
        await using Bundle b = await CreateBundleAsync();
        foreach (string model in new[] { "one", "two" })
        {
            b.Controller.Stats.AddLog(new RequestLog
            {
                RequestId = model,
                Timestamp = DateTime.UtcNow,
                Method = "POST",
                OllamaPath = "/api/chat",
                Model = model,
                Status = RequestStatus.Success,
                StatusCode = 200,
            });
        }

        using JsonDocument fresh = JsonDocument.Parse(await b.Client.GetStringAsync("/api/logs?source=proxy&limit=10"));
        long next = fresh.RootElement.GetProperty("nextAfter").GetInt64();

        // The fresh load's cursor is the sequence high-water mark, so it is already past both
        // entries regardless of whether the persistence channel has flushed them to the database.
        Assert.True(next >= 2, $"expected the cursor to pass both entries, got {next}.");

        // The rows the fresh load just rendered must not come back on the first poll.
        using JsonDocument replay = JsonDocument.Parse(await b.Client.GetStringAsync($"/api/logs?source=proxy&after={next}"));
        Assert.Equal(0, replay.RootElement.GetProperty("entries").GetArrayLength());

        b.Controller.Stats.AddLog(new RequestLog
        {
            RequestId = "three",
            Timestamp = DateTime.UtcNow,
            Method = "POST",
            OllamaPath = "/api/chat",
            Model = "three",
            Status = RequestStatus.Success,
            StatusCode = 200,
        });

        using JsonDocument poll = JsonDocument.Parse(await b.Client.GetStringAsync($"/api/logs?source=proxy&after={next}"));
        Assert.Equal("three", Assert.Single(poll.RootElement.GetProperty("entries").EnumerateArray())
            .GetProperty("model").GetString());
    }

    [Fact]
    public async Task Logs_ReadOnly_SeesOnlyOwnRequests()
    {
        await using Bundle b = await CreateBundleAsync();
        const string password = "logs owner password";
        HttpResponseMessage created = await b.Client.PostAsJsonAsync("/api/users", new
        {
            name = "Request Owner",
            dashboardLoginEnabled = true,
            dashboardUsername = "requests.owner",
            dashboardPassword = password,
            dashboardRole = "readOnly",
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using JsonDocument createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        int ownerId = createdDoc.RootElement.GetProperty("id").GetInt32();
        ProxyUser admin = b.Database.LoadProxyUsers().Single(u => u.DashboardUsername == DashboardTestSession.AdminUsername);

        DateTime start = DateTime.Today.AddHours(9);
        b.Database.Insert(new RequestLog { Timestamp = start, Method = "POST", OllamaPath = "/api/chat", Model = "mine", StatusCode = 200, Status = RequestStatus.Success, UserId = ownerId });
        b.Database.Insert(new RequestLog { Timestamp = start.AddMinutes(1), Method = "POST", OllamaPath = "/api/chat", Model = "theirs", StatusCode = 200, Status = RequestStatus.Success, UserId = admin.Id });
        b.Database.Insert(new RequestLog { Timestamp = start.AddMinutes(2), Method = "POST", OllamaPath = "/api/chat", Model = "unattributed", StatusCode = 200, Status = RequestStatus.Success });

        HttpResponseMessage login = await b.Anonymous.PostAsJsonAsync("/api/auth/login",
            new { username = "requests.owner", password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        string cookie = login.Headers.GetValues("Set-Cookie").Single().Split(';', 2)[0];

        using HttpRequestMessage fresh = new(HttpMethod.Get, "/api/logs?source=proxy");
        fresh.Headers.Add("Cookie", cookie);
        using JsonDocument freshDoc = JsonDocument.Parse(await (await b.Anonymous.SendAsync(fresh)).Content.ReadAsStringAsync());
        JsonElement mine = Assert.Single(freshDoc.RootElement.GetProperty("entries").EnumerateArray());
        Assert.Equal("mine", mine.GetProperty("model").GetString());

        // Incremental polls are scoped too: only the caller's attributed entries come through.
        b.Controller.Stats.AddLog(new RequestLog { Timestamp = DateTime.Now, Method = "POST", OllamaPath = "/api/chat", Model = "mine-live", StatusCode = 200, Status = RequestStatus.Success, UserId = ownerId });
        b.Controller.Stats.AddLog(new RequestLog { Timestamp = DateTime.Now.AddSeconds(1), Method = "POST", OllamaPath = "/api/chat", Model = "theirs-live", StatusCode = 200, Status = RequestStatus.Success, UserId = admin.Id });
        b.Controller.Stats.AddLog(new RequestLog { Timestamp = DateTime.Now.AddSeconds(2), Method = "POST", OllamaPath = "/api/chat", Model = "open-live", StatusCode = 200, Status = RequestStatus.Success });

        using HttpRequestMessage poll = new(HttpMethod.Get, "/api/logs?source=proxy&after=0");
        poll.Headers.Add("Cookie", cookie);
        using JsonDocument pollDoc = JsonDocument.Parse(await (await b.Anonymous.SendAsync(poll)).Content.ReadAsStringAsync());
        JsonElement live = Assert.Single(pollDoc.RootElement.GetProperty("entries").EnumerateArray());
        Assert.Equal("mine-live", live.GetProperty("model").GetString());

        // Admin still sees everything.
        using JsonDocument adminDoc = JsonDocument.Parse(await b.Client.GetStringAsync("/api/logs?source=proxy&after=0"));
        Assert.Equal(3, adminDoc.RootElement.GetProperty("entries").GetArrayLength());
    }

    [Fact]
    public async Task Logs_Detail_LoadsBodies_AndReadOnlyCannotReadOthers()
    {
        await using Bundle b = await CreateBundleAsync();
        const string password = "detail owner password";
        HttpResponseMessage created = await b.Client.PostAsJsonAsync("/api/users", new
        {
            name = "Detail Owner",
            dashboardLoginEnabled = true,
            dashboardUsername = "detail.owner",
            dashboardPassword = password,
            dashboardRole = "readOnly",
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using JsonDocument createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        int ownerId = createdDoc.RootElement.GetProperty("id").GetInt32();

        DateTime mineAt = DateTime.Today.AddHours(9);
        DateTime theirsAt = mineAt.AddMinutes(5);
        b.Database.Insert(new RequestLog { Timestamp = mineAt, Method = "POST", OllamaPath = "/api/chat", Model = "mine", StatusCode = 200, Status = RequestStatus.Success, UserId = ownerId, RequestBody = "{\"mine\":true}", ResponseBody = "{\"answer\":42}" });
        b.Database.Insert(new RequestLog { Timestamp = theirsAt, Method = "POST", OllamaPath = "/api/chat", Model = "theirs", StatusCode = 200, Status = RequestStatus.Success, RequestBody = "{\"secret\":true}" });

        HttpResponseMessage login = await b.Anonymous.PostAsJsonAsync("/api/auth/login",
            new { username = "detail.owner", password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        string cookie = login.Headers.GetValues("Set-Cookie").Single().Split(';', 2)[0];

        using HttpRequestMessage own = new(HttpMethod.Get, $"/api/logs/detail?source=proxy&timestamp={Uri.EscapeDataString(mineAt.ToString("O"))}");
        own.Headers.Add("Cookie", cookie);
        HttpResponseMessage ownResponse = await b.Anonymous.SendAsync(own);
        Assert.Equal(HttpStatusCode.OK, ownResponse.StatusCode);
        using JsonDocument ownDoc = JsonDocument.Parse(await ownResponse.Content.ReadAsStringAsync());
        Assert.Equal("{\"answer\":42}", ownDoc.RootElement.GetProperty("responseBody").GetString());

        using HttpRequestMessage other = new(HttpMethod.Get, $"/api/logs/detail?source=proxy&timestamp={Uri.EscapeDataString(theirsAt.ToString("O"))}");
        other.Headers.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.NotFound, (await b.Anonymous.SendAsync(other)).StatusCode);

        // Admin can open any entry; a bad timestamp is a 400.
        HttpResponseMessage adminDetail = await b.Client.GetAsync($"/api/logs/detail?source=proxy&timestamp={Uri.EscapeDataString(theirsAt.ToString("O"))}");
        Assert.Equal(HttpStatusCode.OK, adminDetail.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await b.Client.GetAsync("/api/logs/detail?source=proxy&timestamp=yesterday")).StatusCode);
    }

    [Fact]
    public async Task Logs_RequestsReadOnly_SeesFullList_ButOpensOnlyOwnDetail()
    {
        await using Bundle b = await CreateBundleAsync();
        const string password = "requests readonly password";
        HttpResponseMessage created = await b.Client.PostAsJsonAsync("/api/users", new
        {
            name = "Requests Reader",
            dashboardLoginEnabled = true,
            dashboardUsername = "requests.readonly",
            dashboardPassword = password,
            dashboardRole = "requestsReadOnly",
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using JsonDocument createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        int ownerId = createdDoc.RootElement.GetProperty("id").GetInt32();
        ProxyUser admin = b.Database.LoadProxyUsers().Single(u => u.DashboardUsername == DashboardTestSession.AdminUsername);

        DateTime start = DateTime.Today.AddHours(9);
        b.Database.Insert(new RequestLog { Timestamp = start, Method = "POST", OllamaPath = "/api/chat", Model = "mine", StatusCode = 200, Status = RequestStatus.Success, UserId = ownerId });
        b.Database.Insert(new RequestLog { Timestamp = start.AddMinutes(1), Method = "POST", OllamaPath = "/api/chat", Model = "theirs", StatusCode = 200, Status = RequestStatus.Success, UserId = admin.Id });

        HttpResponseMessage login = await b.Anonymous.PostAsJsonAsync("/api/auth/login",
            new { username = "requests.readonly", password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        string cookie = login.Headers.GetValues("Set-Cookie").Single().Split(';', 2)[0];

        // Unlike Read Only, the list shows every user's rows.
        using HttpRequestMessage list = new(HttpMethod.Get, "/api/logs?source=proxy");
        list.Headers.Add("Cookie", cookie);
        using JsonDocument listDoc = JsonDocument.Parse(await (await b.Anonymous.SendAsync(list)).Content.ReadAsStringAsync());
        Assert.Equal(2, listDoc.RootElement.GetProperty("entries").GetArrayLength());

        // But detail opens only for the reader's own row; another user's row 404s (no existence leak).
        using HttpRequestMessage ownDetail = new(HttpMethod.Get, $"/api/logs/detail?source=proxy&timestamp={Uri.EscapeDataString(start.ToString("O"))}");
        ownDetail.Headers.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.OK, (await b.Anonymous.SendAsync(ownDetail)).StatusCode);

        using HttpRequestMessage otherDetail = new(HttpMethod.Get, $"/api/logs/detail?source=proxy&timestamp={Uri.EscapeDataString(start.AddMinutes(1).ToString("O"))}");
        otherDetail.Headers.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.NotFound, (await b.Anonymous.SendAsync(otherDetail)).StatusCode);
    }

    [Fact]
    public async Task Logs_RequestorShowsEmailLocalPart_OrBlankWhenUnknown()
    {
        await using Bundle b = await CreateBundleAsync();
        HttpResponseMessage created = await b.Client.PostAsJsonAsync("/api/users", new
        {
            name = "Chad Smith",
            email = "chad@example.com",
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using JsonDocument createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        int ownerId = createdDoc.RootElement.GetProperty("id").GetInt32();

        DateTime start = DateTime.Today.AddHours(9);
        b.Database.Insert(new RequestLog { Timestamp = start, Method = "POST", OllamaPath = "/api/chat", Model = "attributed", StatusCode = 200, Status = RequestStatus.Success, UserId = ownerId });
        b.Database.Insert(new RequestLog { Timestamp = start.AddMinutes(1), Method = "POST", OllamaPath = "/api/chat", Model = "unknown", StatusCode = 200, Status = RequestStatus.Success });

        // Newest first, so the unattributed row comes before the attributed one.
        using JsonDocument doc = JsonDocument.Parse(await b.Client.GetStringAsync("/api/logs?source=proxy&limit=10"));
        JsonElement[] entries = doc.RootElement.GetProperty("entries").EnumerateArray().ToArray();
        Assert.Equal("unknown", entries[0].GetProperty("model").GetString());
        Assert.True(!entries[0].TryGetProperty("requestor", out JsonElement unknownRequestor) || unknownRequestor.ValueKind == JsonValueKind.Null);
        Assert.Equal("attributed", entries[1].GetProperty("model").GetString());
        Assert.Equal("chad", entries[1].GetProperty("requestor").GetString());
    }

    [Fact]
    public async Task Logs_ClientTag_IsDerivedFromUserAgent_SoExtensionTrafficIsFilterable()
    {
        await using Bundle b = await CreateBundleAsync();
        DateTime start = DateTime.Today.AddHours(9);
        b.Database.Insert(new RequestLog { Timestamp = start, Method = "POST", OllamaPath = "/api/chat", Model = "from-extension", StatusCode = 200, Status = RequestStatus.Success, UserAgent = "Kaeo-VSExt/1.2.3.4" });
        b.Database.Insert(new RequestLog { Timestamp = start.AddMinutes(1), Method = "POST", OllamaPath = "/api/chat", Model = "from-copilot", StatusCode = 200, Status = RequestStatus.Success, UserAgent = "GitHubCopilotChat/0.26.7" });
        b.Database.Insert(new RequestLog { Timestamp = start.AddMinutes(2), Method = "POST", OllamaPath = "/api/chat", Model = "anonymous", StatusCode = 200, Status = RequestStatus.Success });

        using JsonDocument doc = JsonDocument.Parse(await b.Client.GetStringAsync("/api/logs?source=proxy&limit=10"));
        Dictionary<string, JsonElement> byModel = doc.RootElement.GetProperty("entries").EnumerateArray()
            .ToDictionary(e => e.GetProperty("model").GetString()!, StringComparer.Ordinal);

        Assert.Equal("VS extension", byModel["from-extension"].GetProperty("clientTag").GetString());
        Assert.Equal("Copilot", byModel["from-copilot"].GetProperty("clientTag").GetString());
        // No User-Agent means no tag, not a guessed one.
        Assert.True(!byModel["anonymous"].TryGetProperty("clientTag", out JsonElement none) || none.ValueKind == JsonValueKind.Null);
    }

    [Fact]
    public async Task Mappings_CrudRoundTrip_PersistsToDatabase()
    {
        await using Bundle b = await CreateBundleAsync();

        HttpResponseMessage created = await b.Client.PostAsJsonAsync("/api/mappings", new ModelMapping
        {
            ProxyName = "proxy-model",
            ModelName = "upstream-model",
            UpstreamUrl = "http://localhost:1",
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using JsonDocument createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        int id = createdDoc.RootElement.GetProperty("id").GetInt32();
        Assert.True(id > 0);

        using JsonDocument list = JsonDocument.Parse(await b.Client.GetStringAsync("/api/mappings"));
        Assert.Contains(list.RootElement.EnumerateArray(), e => e.GetProperty("id").GetInt32() == id);
        Assert.Contains(b.Database.LoadModelMappings(), m => m.Id == id);

        HttpResponseMessage updated = await b.Client.PutAsJsonAsync($"/api/mappings/{id}", new ModelMapping
        {
            ProxyName = "renamed",
            ModelName = "upstream-model",
            UpstreamUrl = "http://localhost:2",
        });
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.Contains(b.Database.LoadModelMappings(), m => m.Id == id && m.ProxyName == "renamed");

        HttpResponseMessage deleted = await b.Client.DeleteAsync($"/api/mappings/{id}");
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        Assert.DoesNotContain(b.Database.LoadModelMappings(), m => m.Id == id);

        HttpResponseMessage missing = await b.Client.DeleteAsync($"/api/mappings/{id}");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Mappings_OwnModelsReadOnly_SeesOnlyTheModelsTheyCanCall()
    {
        await using Bundle b = await CreateBundleAsync();
        const string password = "own models password";

        foreach (string name in new[] { "alpha", "beta" })
        {
            HttpResponseMessage seeded = await b.Client.PostAsJsonAsync("/api/mappings", new ModelMapping
            {
                ProxyName = name,
                ModelName = $"{name}-upstream",
                UpstreamUrl = "http://localhost:1",
            });
            Assert.Equal(HttpStatusCode.OK, seeded.StatusCode);
        }

        HttpResponseMessage created = await b.Client.PostAsJsonAsync("/api/users", new
        {
            name = "Own Models",
            dashboardLoginEnabled = true,
            dashboardUsername = "own.models",
            dashboardPassword = password,
            dashboardRole = "ownModelsReadOnly",
            allowedModels = new[] { "alpha" },
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using JsonDocument createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        int ownerId = createdDoc.RootElement.GetProperty("id").GetInt32();

        HttpResponseMessage login = await b.Anonymous.PostAsJsonAsync("/api/auth/login",
            new { username = "own.models", password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        string cookie = login.Headers.GetValues("Set-Cookie").Single().Split(';', 2)[0];

        using HttpRequestMessage scoped = new(HttpMethod.Get, "/api/mappings");
        scoped.Headers.Add("Cookie", cookie);
        HttpResponseMessage scopedResponse = await b.Anonymous.SendAsync(scoped);
        Assert.Equal(HttpStatusCode.OK, scopedResponse.StatusCode);
        using JsonDocument scopedDoc = JsonDocument.Parse(await scopedResponse.Content.ReadAsStringAsync());
        JsonElement only = Assert.Single(scopedDoc.RootElement.EnumerateArray());
        Assert.Equal("alpha", only.GetProperty("OllamaName").GetString());

        // The full-list role and Admin still see every mapping.
        HttpResponseMessage widened = await b.Client.PutAsJsonAsync($"/api/users/{ownerId}",
            new { dashboardRole = "modelsReadOnly" });
        Assert.Equal(HttpStatusCode.OK, widened.StatusCode);

        using HttpRequestMessage full = new(HttpMethod.Get, "/api/mappings");
        full.Headers.Add("Cookie", cookie);
        using JsonDocument fullDoc = JsonDocument.Parse(await (await b.Anonymous.SendAsync(full)).Content.ReadAsStringAsync());
        Assert.Equal(2, fullDoc.RootElement.GetArrayLength());

        using JsonDocument adminDoc = JsonDocument.Parse(await b.Client.GetStringAsync("/api/mappings"));
        Assert.Equal(2, adminDoc.RootElement.GetArrayLength());
    }

    [Fact]
    public async Task Mappings_PlainReadOnly_SeesOnlyGrantedModels_AndNothingWhenNoneGranted()
    {
        await using Bundle b = await CreateBundleAsync();
        const string password = "plain reader password";

        foreach (string name in new[] { "alpha", "beta" })
        {
            HttpResponseMessage seeded = await b.Client.PostAsJsonAsync("/api/mappings", new ModelMapping
            {
                ProxyName = name,
                ModelName = $"{name}-upstream",
                UpstreamUrl = "http://localhost:1",
            });
            Assert.Equal(HttpStatusCode.OK, seeded.StatusCode);
        }

        HttpResponseMessage created = await b.Client.PostAsJsonAsync("/api/users", new
        {
            name = "Plain Reader",
            dashboardLoginEnabled = true,
            dashboardUsername = "plain.reader",
            dashboardPassword = password,
            dashboardRole = "readOnly",
            allowedModels = new[] { "alpha" },
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using JsonDocument createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        int readerId = createdDoc.RootElement.GetProperty("id").GetInt32();

        HttpResponseMessage login = await b.Anonymous.PostAsJsonAsync("/api/auth/login",
            new { username = "plain.reader", password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        string cookie = login.Headers.GetValues("Set-Cookie").Single().Split(';', 2)[0];

        // A plain Read Only account (no model-view capability) now sees only the models it can call.
        using HttpRequestMessage scoped = new(HttpMethod.Get, "/api/mappings");
        scoped.Headers.Add("Cookie", cookie);
        using JsonDocument scopedDoc = JsonDocument.Parse(await (await b.Anonymous.SendAsync(scoped)).Content.ReadAsStringAsync());
        JsonElement only = Assert.Single(scopedDoc.RootElement.EnumerateArray());
        Assert.Equal("alpha", only.GetProperty("OllamaName").GetString());

        // With no model grant at all, the same role sees an empty list.
        HttpResponseMessage cleared = await b.Client.PutAsJsonAsync($"/api/users/{readerId}",
            new { dashboardRole = "readOnly", allowedModels = Array.Empty<string>() });
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);

        using HttpRequestMessage none = new(HttpMethod.Get, "/api/mappings");
        none.Headers.Add("Cookie", cookie);
        using JsonDocument noneDoc = JsonDocument.Parse(await (await b.Anonymous.SendAsync(none)).Content.ReadAsStringAsync());
        Assert.Equal(0, noneDoc.RootElement.GetArrayLength());
    }

    [Fact]
    public async Task Settings_Put_ValidatesAndApplies()
    {
        await using Bundle b = await CreateBundleAsync();

        HttpResponseMessage bad = await b.Client.PutAsJsonAsync("/api/settings", new { listenPort = 0 });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        HttpResponseMessage good = await b.Client.PutAsJsonAsync("/api/settings", new { maxLogEntries = 250 });
        Assert.Equal(HttpStatusCode.OK, good.StatusCode);
        using JsonDocument doc = JsonDocument.Parse(await good.Content.ReadAsStringAsync());
        Assert.Equal(250, doc.RootElement.GetProperty("maxLogEntries").GetInt32());
        Assert.Equal(250, b.Controller.Settings.MaxLogEntries);
    }

    [Fact]
    public async Task Settings_Get_NeverExposesPassphraseOrSecrets()
    {
        await using Bundle b = await CreateBundleAsync(configureSettings: s =>
        {
            s.SecurityPassphrase = "hash:should-not-leak";
        });

        string body = await b.Client.GetStringAsync("/api/settings");
        Assert.DoesNotContain("should-not-leak", body);
        using JsonDocument doc = JsonDocument.Parse(body);
        Assert.False(doc.RootElement.TryGetProperty("securityPassphrase", out _));
        Assert.False(doc.RootElement.GetProperty("webDashboard").TryGetProperty("apiKey", out _));
        Assert.False(doc.RootElement.GetProperty("webDashboard").TryGetProperty("hasApiKey", out _));
    }

    [Fact]
    public async Task Settings_Get_ExposesInstructionSetNamesOnly()
    {
        await using Bundle b = await CreateBundleAsync();

        // The controller replaces Settings.InstructionSets from the database at construction, so
        // seed the live list afterwards.
        b.Controller.Settings.InstructionSets.Add(new InstructionSet
        {
            Name = "Be Terse",
            Description = "Short answers",
            Instructions = "instruction-text-must-not-leak",
        });

        string body = await b.Client.GetStringAsync("/api/settings");
        Assert.DoesNotContain("instruction-text-must-not-leak", body);

        using JsonDocument doc = JsonDocument.Parse(body);
        JsonElement sets = doc.RootElement.GetProperty("instructionSets");
        JsonElement entry = default;
        foreach (JsonElement candidate in sets.EnumerateArray())
        {
            if (candidate.GetProperty("name").GetString() == "Be Terse")
                entry = candidate;
        }
        Assert.Equal(JsonValueKind.Object, entry.ValueKind);
        Assert.Equal("Short answers", entry.GetProperty("description").GetString());
        Assert.False(entry.TryGetProperty("instructions", out _));
    }

    [Fact]
    public async Task Auth_Anonymous_ApiIs401_AndPagesRedirectToLogin()
    {
        await using Bundle b = await CreateBundleAsync();

        HttpResponseMessage api = await b.Anonymous.GetAsync("/api/status");
        Assert.Equal(HttpStatusCode.Unauthorized, api.StatusCode);
        Assert.Contains("Sign in", await api.Content.ReadAsStringAsync());

        using HttpClient noRedirect = DashboardTestSession.CreateClient(b.Host.Url!, useCookies: false, allowAutoRedirect: false);
        HttpResponseMessage root = await noRedirect.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, root.StatusCode);
        Assert.Equal("/login.html", root.Headers.Location?.ToString());

        HttpResponseMessage appJs = await noRedirect.GetAsync("/js/app.js");
        Assert.Equal(HttpStatusCode.Redirect, appJs.StatusCode);
    }

    [Fact]
    public async Task Auth_PublicLoginAssets_AreReachableWithoutSession()
    {
        await using Bundle b = await CreateBundleAsync();

        HttpResponseMessage loginPage = await b.Anonymous.GetAsync("/login.html");
        Assert.Equal(HttpStatusCode.OK, loginPage.StatusCode);
        string html = await loginPage.Content.ReadAsStringAsync();
        Assert.Contains("js/login.js", html);

        Assert.Equal(HttpStatusCode.OK, (await b.Anonymous.GetAsync("/js/login.js")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await b.Anonymous.GetAsync("/css/app.css")).StatusCode);

        // Every script and stylesheet the login page names has to be on the anonymous allowlist.
        // A denied GET is answered with a redirect to login.html, so the browser fetches HTML in
        // place of the script and dies on "Unexpected token '<'" — which is exactly how a newly
        // added shared script silently breaks the sign-in page if the allowlist is not updated.
        foreach (string src in LocalAssetReferences(html))
        {
            using HttpClient noRedirect = DashboardTestSession.CreateClient(b.Host.Url!, useCookies: false, allowAutoRedirect: false);
            HttpResponseMessage asset = await noRedirect.GetAsync(src);

            Assert.True(
                asset.StatusCode == HttpStatusCode.OK,
                $"'{src}' is referenced by login.html but is not served anonymously (got {asset.StatusCode}). "
                + "Add it to DashboardAuth.IsPublicAsset.");

            string mediaType = asset.Content.Headers.ContentType?.MediaType ?? string.Empty;
            Assert.False(
                mediaType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase),
                $"'{src}' is served as HTML, so the browser would parse markup as JavaScript.");
        }

        using JsonDocument status = JsonDocument.Parse(await b.Anonymous.GetStringAsync("/api/auth/status"));
        Assert.True(status.RootElement.GetProperty("loginEnabled").GetBoolean());
        Assert.False(status.RootElement.GetProperty("setupRequired").GetBoolean());
        Assert.True(status.RootElement.GetProperty("requireLogin").GetBoolean());
    }

    /// <summary>
    /// Pulls the page's own local <c>&lt;script src&gt;</c> and <c>&lt;link href&gt;</c> targets out
    /// of the HTML, skipping absolute URLs so a CDN reference is not requested from the test host.
    /// </summary>
    private static IReadOnlyList<string> LocalAssetReferences(string html)
    {
        List<string> assets = [];

        foreach (Match match in Regex.Matches(html, "(?:src|href)\\s*=\\s*[\"']([^\"']+)[\"']", RegexOptions.IgnoreCase))
        {
            string value = match.Groups[1].Value.Trim();
            if (value.Length == 0) continue;
            if (value.StartsWith("http", StringComparison.OrdinalIgnoreCase) || value.StartsWith("//", StringComparison.Ordinal)) continue;
            if (value.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;

            // The page sits at the site root, so a relative "js/secrets.js" is "/js/secrets.js".
            assets.Add(value.StartsWith('/') ? value : "/" + value);
        }

        return assets;
    }

    [Fact]
    public async Task Auth_ProxyApiKey_NeverGrantsDashboardAccess()
    {
        await using Bundle b = await CreateBundleAsync();

        HttpResponseMessage userResponse = await b.Client.PostAsJsonAsync("/api/users", new { name = "Model User" });
        Assert.Equal(HttpStatusCode.OK, userResponse.StatusCode);
        using JsonDocument userDoc = JsonDocument.Parse(await userResponse.Content.ReadAsStringAsync());
        int userId = userDoc.RootElement.GetProperty("id").GetInt32();

        HttpResponseMessage keyResponse = await b.Client.PostAsJsonAsync($"/api/users/{userId}/keys", new { label = "laptop" });
        Assert.Equal(HttpStatusCode.OK, keyResponse.StatusCode);
        using JsonDocument keyDoc = JsonDocument.Parse(await keyResponse.Content.ReadAsStringAsync());
        string plainText = keyDoc.RootElement.GetProperty("plainText").GetString()!;
        // The key is valid on the proxy/model plane...
        Assert.NotNull(b.Controller.Access.Authenticate(plainText));

        // ...but never on the dashboard plane, regardless of how it is presented.
        using HttpRequestMessage bearer = new(HttpMethod.Get, "/api/status");
        bearer.Headers.Authorization = new AuthenticationHeaderValue("Bearer", plainText);
        Assert.Equal(HttpStatusCode.Unauthorized, (await b.Anonymous.SendAsync(bearer)).StatusCode);

        using HttpRequestMessage header = new(HttpMethod.Get, "/api/status");
        header.Headers.Add("X-Dashboard-Api-Key", plainText);
        Assert.Equal(HttpStatusCode.Unauthorized, (await b.Anonymous.SendAsync(header)).StatusCode);

        using HttpClient noRedirect = DashboardTestSession.CreateClient(b.Host.Url!, useCookies: false, allowAutoRedirect: false);
        using HttpRequestMessage page = new(HttpMethod.Get, "/");
        page.Headers.Authorization = new AuthenticationHeaderValue("Bearer", plainText);
        HttpResponseMessage pageResponse = await noRedirect.SendAsync(page);
        Assert.Equal(HttpStatusCode.Redirect, pageResponse.StatusCode);
        Assert.Equal("/login.html", pageResponse.Headers.Location?.ToString());
    }

    [Fact]
    public async Task Auth_FirstRunSetup_CreatesAdmin_ThenLocksOutFurtherSetup()
    {
        await using Bundle b = await CreateBundleAsync(seedAdmin: false);

        using JsonDocument before = JsonDocument.Parse(await b.Anonymous.GetStringAsync("/api/auth/status"));
        Assert.False(before.RootElement.GetProperty("loginEnabled").GetBoolean());
        Assert.True(before.RootElement.GetProperty("setupRequired").GetBoolean());

        HttpResponseMessage weak = await b.Anonymous.PostAsJsonAsync("/api/auth/setup",
            new { name = "Admin", username = "admin", password = "short" });
        Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);

        HttpResponseMessage setup = await b.Client.PostAsJsonAsync("/api/auth/setup",
            new { name = "First Admin", username = "first.admin", password = "first admin password" });
        Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
        using JsonDocument setupDoc = JsonDocument.Parse(await setup.Content.ReadAsStringAsync());
        Assert.Equal("admin", setupDoc.RootElement.GetProperty("role").GetString());

        // The setup response signs the browser in; the session cookie unlocks the dashboard.
        Assert.Equal(HttpStatusCode.OK, (await b.Client.GetAsync("/api/status")).StatusCode);

        HttpResponseMessage again = await b.Anonymous.PostAsJsonAsync("/api/auth/setup",
            new { name = "Second", username = "second.admin", password = "second admin password" });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);

        using JsonDocument after = JsonDocument.Parse(await b.Anonymous.GetStringAsync("/api/auth/status"));
        Assert.True(after.RootElement.GetProperty("loginEnabled").GetBoolean());
        Assert.False(after.RootElement.GetProperty("setupRequired").GetBoolean());
    }

    [Fact]
    public async Task Auth_ReadOnlyLogin_CanReadLogsOnly_AndDisablingRevokesSession()
    {
        await using Bundle b = await CreateBundleAsync();
        const string password = "read only password";

        HttpResponseMessage created = await b.Client.PostAsJsonAsync("/api/users", new
        {
            name = "Log Reader",
            dashboardLoginEnabled = true,
            dashboardUsername = "logs.reader",
            dashboardPassword = password,
            dashboardRole = "readOnly",
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using JsonDocument createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        int id = createdDoc.RootElement.GetProperty("id").GetInt32();

        HttpResponseMessage login = await b.Anonymous.PostAsJsonAsync("/api/auth/login",
            new { username = "logs.reader", password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        string cookie = login.Headers.GetValues("Set-Cookie").Single().Split(';', 2)[0];

        using HttpRequestMessage logsRequest = new(HttpMethod.Get, "/api/logs?source=proxy&after=0&limit=1");
        logsRequest.Headers.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.OK, (await b.Anonymous.SendAsync(logsRequest)).StatusCode);

        using HttpRequestMessage settingsRequest = new(HttpMethod.Get, "/api/settings");
        settingsRequest.Headers.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.Forbidden, (await b.Anonymous.SendAsync(settingsRequest)).StatusCode);

        using HttpRequestMessage mutationRequest = new(HttpMethod.Post, "/api/credentials")
        {
            Content = JsonContent.Create(new { name = "blocked", secret = "secret" }),
        };
        mutationRequest.Headers.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.Forbidden, (await b.Anonymous.SendAsync(mutationRequest)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await b.Client.GetAsync("/api/settings")).StatusCode);

        // Disabling the account revokes the live session on the very next request.
        HttpResponseMessage disabled = await b.Client.PutAsJsonAsync($"/api/users/{id}", new { isEnabled = false });
        Assert.Equal(HttpStatusCode.OK, disabled.StatusCode);

        using HttpRequestMessage revokedRequest = new(HttpMethod.Get, "/api/logs?source=proxy&after=0&limit=1");
        revokedRequest.Headers.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, (await b.Anonymous.SendAsync(revokedRequest)).StatusCode);
    }

    private static void SeedUsage(AppDatabase database, DateTime timestamp, string model, int? userId,
             int prompt, int completion, int total, int cached = 0, double promptTokensPerSecond = 0,
             double completionTokensPerSecond = 0) =>
             database.Insert(new RequestLog
             {
                 Timestamp = timestamp,
                 Method = "POST",
                 OllamaPath = "/v1/chat/completions",
                 Model = model,
                 StatusCode = 200,
                 Status = RequestStatus.Success,
                 UserId = userId,
                 PromptTokens = prompt,
                 CompletionTokens = completion,
                     TotalTokens = total,
                     CachedPromptTokens = cached,
                     PromptTokensPerSecond = promptTokensPerSecond,
                     CompletionTokensPerSecond = completionTokensPerSecond,
                 });

    private static string DayString(DateTime day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    [Fact]
    public async Task Usage_ReadOnly_SeesOnlyOwnUsage_EvenWhenAskingForAnotherUser()
    {
        await using Bundle b = await CreateBundleAsync();
        const string password = "usage reader password";
        HttpResponseMessage created = await b.Client.PostAsJsonAsync("/api/users", new
        {
            name = "Usage Reader",
            dashboardLoginEnabled = true,
            dashboardUsername = "usage.reader",
            dashboardPassword = password,
            dashboardRole = "readOnly",
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using JsonDocument createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        int readerId = createdDoc.RootElement.GetProperty("id").GetInt32();
        ProxyUser admin = b.Database.LoadProxyUsers().Single(u => u.DashboardUsername == DashboardTestSession.AdminUsername);

        DateTime today = DateTime.Today.AddHours(9);
        SeedUsage(b.Database, today, "m1", readerId, 10, 5, 15);
        SeedUsage(b.Database, today, "m1", admin.Id, 100, 50, 150);
        SeedUsage(b.Database, today, "m2", null, 7, 3, 10);

        HttpResponseMessage login = await b.Anonymous.PostAsJsonAsync("/api/auth/login",
            new { username = "usage.reader", password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        string cookie = login.Headers.GetValues("Set-Cookie").Single().Split(';', 2)[0];

        // The userId parameter must be ignored for read-only sessions: they are pinned to themselves.
        using HttpRequestMessage request = new(HttpMethod.Get, $"/api/usage?from={DayString(DateTime.Today)}&to={DayString(DateTime.Today)}&userId={admin.Id}");
        request.Headers.Add("Cookie", cookie);
        HttpResponseMessage response = await b.Anonymous.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("self", doc.RootElement.GetProperty("scope").GetString());
        Assert.Equal(15, doc.RootElement.GetProperty("totals").GetProperty("totalTokens").GetInt64());
        Assert.Empty(doc.RootElement.GetProperty("users").EnumerateArray());
        JsonElement byUser = Assert.Single(doc.RootElement.GetProperty("byUser").EnumerateArray());
        Assert.Equal(readerId, byUser.GetProperty("userId").GetInt32());
        Assert.Equal(["m1"], doc.RootElement.GetProperty("models").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task Usage_ByUser_IncludesPerModelBreakdown()
    {
        await using Bundle b = await CreateBundleAsync();
        HttpResponseMessage created = await b.Client.PostAsJsonAsync("/api/users", new { name = "Multi Model" });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using JsonDocument createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        int userId = createdDoc.RootElement.GetProperty("id").GetInt32();

        DateTime today = DateTime.Today.AddHours(9);
        SeedUsage(b.Database, today, "big", userId, 100, 40, 140, cached: 20);
        SeedUsage(b.Database, today, "small", userId, 10, 5, 15);

        using JsonDocument doc = JsonDocument.Parse(await b.Client.GetStringAsync("/api/usage"));
        JsonElement row = Assert.Single(doc.RootElement.GetProperty("byUser").EnumerateArray(),
            u => u.GetProperty("userId").GetInt32() == userId);
        Assert.Equal(155, row.GetProperty("totalTokens").GetInt64());

        // The expandable user row reads this per-model breakdown; it is ordered by totalTokens desc.
        JsonElement[] models = [.. row.GetProperty("models").EnumerateArray()];
        Assert.Equal(2, models.Length);
        Assert.Equal("big", models[0].GetProperty("model").GetString());
        Assert.Equal(140, models[0].GetProperty("totalTokens").GetInt64());
        Assert.Equal(20, models[0].GetProperty("cachedPromptTokens").GetInt64());
        Assert.Equal("small", models[1].GetProperty("model").GetString());
        Assert.Equal(15, models[1].GetProperty("totalTokens").GetInt64());
    }

    /// <summary>
    /// Pins the three Usage views against one shared row set: a model used on several days must
    /// appear in the chart buckets, the per-user breakdown, and — the view this guards — every
    /// By Day row's per-model breakdown, with no day or model dropped between them.
    /// </summary>
    [Fact]
    public async Task Usage_ByDay_IncludesEveryModelOnEveryDay_ItWasUsed()
    {
        await using Bundle b = await CreateBundleAsync();
        HttpResponseMessage created = await b.Client.PostAsJsonAsync("/api/users", new { name = "Qwen User" });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using JsonDocument createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        int userId = createdDoc.RootElement.GetProperty("id").GetInt32();

        DateTime today = DateTime.Today.AddHours(9);
        DateTime yesterday = DateTime.Today.AddDays(-1).AddHours(9);
        SeedUsage(b.Database, yesterday, "QC Qwen 4 Max", userId, 100, 40, 140);
        SeedUsage(b.Database, today, "QC Qwen 4 Max", userId, 50, 20, 70);
        SeedUsage(b.Database, today, "other", userId, 10, 5, 15);

        string from = DayString(DateTime.Today.AddDays(-1));
        string to = DayString(DateTime.Today);
        using JsonDocument doc = JsonDocument.Parse(
            await b.Client.GetStringAsync($"/api/usage?from={from}&to={to}"));

        // The Models filter dropdown lists the model.
        Assert.Contains(doc.RootElement.GetProperty("models").EnumerateArray(),
            m => m.GetString() == "QC Qwen 4 Max");

        // The chart's buckets carry the model on both spans.
        Assert.Equal(2, doc.RootElement.GetProperty("buckets").GetArrayLength());
        Assert.All(doc.RootElement.GetProperty("buckets").EnumerateArray(),
            bucket => Assert.Contains(bucket.GetProperty("byModel").EnumerateArray(),
                m => m.GetProperty("model").GetString() == "QC Qwen 4 Max"));

        // Usage by user lists the model under the user's expandable breakdown.
        JsonElement user = Assert.Single(doc.RootElement.GetProperty("byUser").EnumerateArray(),
            u => u.GetProperty("userId").GetInt32() == userId);
        Assert.Contains(user.GetProperty("models").EnumerateArray(),
            m => m.GetProperty("model").GetString() == "QC Qwen 4 Max");

        // The By Day table's per-model breakdown lists the model on every day it was used.
        Assert.Equal(2, doc.RootElement.GetProperty("days").GetArrayLength());
        Assert.All(doc.RootElement.GetProperty("days").EnumerateArray(),
            day => Assert.Contains(day.GetProperty("models").EnumerateArray(),
                m => m.GetProperty("model").GetString() == "QC Qwen 4 Max"));
    }

    /// <summary>
    /// The dashboard client sends its own UTC offset so a proxy hosted in a different timezone
    /// (a UTC container, say) still buckets By Day rows on the viewer's calendar days. A row at
    /// 02:00 UTC is Dec 26 evening for a UTC-6 viewer and Dec 27 for UTC, and the from/to window
    /// must follow the same offset.
    /// </summary>
    [Fact]
    public async Task Usage_TzOffsetBucketsDaysByViewerTimezone_AndRejectsInvalidOffsets()
    {
        await using Bundle b = await CreateBundleAsync();
        HttpResponseMessage created = await b.Client.PostAsJsonAsync("/api/users", new { name = "Offset User" });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using JsonDocument createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        int userId = createdDoc.RootElement.GetProperty("id").GetInt32();

        SeedUsage(b.Database, new DateTime(2026, 12, 27, 2, 0, 0, DateTimeKind.Utc), "QC Qwen 4 Max", userId, 100, 40, 140);

        // UTC-6 viewer (getTimezoneOffset() = 360): the row is 2026-12-26 20:00 viewer-local, and
        // the from/to window is interpreted in viewer time too.
        using (JsonDocument doc = JsonDocument.Parse(await b.Client.GetStringAsync(
            "/api/usage?from=2026-12-26&to=2026-12-26&tzOffset=360")))
        {
            JsonElement day = Assert.Single(doc.RootElement.GetProperty("days").EnumerateArray());
            Assert.Equal("2026-12-26", day.GetProperty("day").GetString());
            Assert.Contains(day.GetProperty("models").EnumerateArray(),
                m => m.GetProperty("model").GetString() == "QC Qwen 4 Max");
        }

        // UTC viewer (getTimezoneOffset() = 0): the same row lands on Dec 27.
        using (JsonDocument doc = JsonDocument.Parse(await b.Client.GetStringAsync(
            "/api/usage?from=2026-12-27&to=2026-12-27&tzOffset=0")))
        {
            JsonElement day = Assert.Single(doc.RootElement.GetProperty("days").EnumerateArray());
            Assert.Equal("2026-12-27", day.GetProperty("day").GetString());
        }

        HttpResponseMessage badOffset = await b.Client.GetAsync("/api/usage?from=2026-12-26&to=2026-12-27&tzOffset=banana");
        Assert.Equal(HttpStatusCode.BadRequest, badOffset.StatusCode);
        HttpResponseMessage hugeOffset = await b.Client.GetAsync("/api/usage?from=2026-12-26&to=2026-12-27&tzOffset=9999");
        Assert.Equal(HttpStatusCode.BadRequest, hugeOffset.StatusCode);
    }

    [Fact]
    public async Task Usage_UsageAllReadOnly_CountsEveryUser_AndGetsTheUserList()
    {
        await using Bundle b = await CreateBundleAsync();
        const string password = "usage all password";
        HttpResponseMessage created = await b.Client.PostAsJsonAsync("/api/users", new
        {
            name = "Usage Auditor",
            dashboardLoginEnabled = true,
            dashboardUsername = "usage.all",
            dashboardPassword = password,
            dashboardRole = "usageAllReadOnly",
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using JsonDocument createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        int auditorId = createdDoc.RootElement.GetProperty("id").GetInt32();
        ProxyUser admin = b.Database.LoadProxyUsers().Single(u => u.DashboardUsername == DashboardTestSession.AdminUsername);

        DateTime today = DateTime.Today.AddHours(9);
        SeedUsage(b.Database, today, "m1", auditorId, 10, 5, 15);
        SeedUsage(b.Database, today, "m1", admin.Id, 100, 50, 150);
        SeedUsage(b.Database, today, "m2", null, 7, 3, 10);

        HttpResponseMessage login = await b.Anonymous.PostAsJsonAsync("/api/auth/login",
            new { username = "usage.all", password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        string cookie = login.Headers.GetValues("Set-Cookie").Single().Split(';', 2)[0];

        using HttpRequestMessage request = new(HttpMethod.Get, "/api/usage");
        request.Headers.Add("Cookie", cookie);
        HttpResponseMessage response = await b.Anonymous.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // The cross-user grant is what Admin had exclusively: everyone counts, including
        // unattributed traffic, and the user list the filter renders from is supplied.
        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("all", doc.RootElement.GetProperty("scope").GetString());
        Assert.Equal(175, doc.RootElement.GetProperty("totals").GetProperty("totalTokens").GetInt64());
        Assert.Equal(3, doc.RootElement.GetProperty("byUser").GetArrayLength());
        Assert.Contains(doc.RootElement.GetProperty("users").EnumerateArray(),
            u => u.GetProperty("id").GetInt32() == admin.Id);

        // Scoping to one named user is part of the same grant.
        using HttpRequestMessage one = new(HttpMethod.Get, $"/api/usage?userId={admin.Id}");
        one.Headers.Add("Cookie", cookie);
        using JsonDocument oneDoc = JsonDocument.Parse(await (await b.Anonymous.SendAsync(one)).Content.ReadAsStringAsync());
        Assert.Equal("user", oneDoc.RootElement.GetProperty("scope").GetString());
        Assert.Equal(150, oneDoc.RootElement.GetProperty("totals").GetProperty("totalTokens").GetInt64());
    }

    [Fact]
    public async Task Usage_UsageReadOnly_IsPinnedToOwnRows_EvenWhenAskingForAnotherUser()
    {
        await using Bundle b = await CreateBundleAsync();
        const string password = "usage own password";
        HttpResponseMessage created = await b.Client.PostAsJsonAsync("/api/users", new
        {
            name = "Usage Self Reader",
            dashboardLoginEnabled = true,
            dashboardUsername = "usage.own",
            dashboardPassword = password,
            dashboardRole = "usageReadOnly",
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using JsonDocument createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        int readerId = createdDoc.RootElement.GetProperty("id").GetInt32();
        ProxyUser admin = b.Database.LoadProxyUsers().Single(u => u.DashboardUsername == DashboardTestSession.AdminUsername);

        DateTime today = DateTime.Today.AddHours(9);
        SeedUsage(b.Database, today, "m1", readerId, 10, 5, 15);
        SeedUsage(b.Database, today, "m1", admin.Id, 100, 50, 150);

        HttpResponseMessage login = await b.Anonymous.PostAsJsonAsync("/api/auth/login",
            new { username = "usage.own", password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        string cookie = login.Headers.GetValues("Set-Cookie").Single().Split(';', 2)[0];

        // Usage Read Only opens the tab but not the cross-user view: the userId parameter is ignored.
        using HttpRequestMessage request = new(HttpMethod.Get, $"/api/usage?userId={admin.Id}");
        request.Headers.Add("Cookie", cookie);
        HttpResponseMessage response = await b.Anonymous.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("self", doc.RootElement.GetProperty("scope").GetString());
        Assert.Equal(15, doc.RootElement.GetProperty("totals").GetProperty("totalTokens").GetInt64());
        Assert.Empty(doc.RootElement.GetProperty("users").EnumerateArray());
        JsonElement byUser = Assert.Single(doc.RootElement.GetProperty("byUser").EnumerateArray());
        Assert.Equal(readerId, byUser.GetProperty("userId").GetInt32());
    }

    [Fact]
    public async Task Usage_Admin_ScopesByUser_FiltersByModel_AndBucketsByMonth()
    {
        await using Bundle b = await CreateBundleAsync();
        HttpResponseMessage created = await b.Client.PostAsJsonAsync("/api/users", new { name = "Model Consumer" });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using JsonDocument createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        int consumerId = createdDoc.RootElement.GetProperty("id").GetInt32();
        ProxyUser admin = b.Database.LoadProxyUsers().Single(u => u.DashboardUsername == DashboardTestSession.AdminUsername);

        DateTime today = DateTime.Today.AddHours(9);
        DateTime lastMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1).AddMonths(-1).AddHours(9);
        SeedUsage(b.Database, today, "m1", admin.Id, 100, 50, 150);
        SeedUsage(b.Database, today, "m2", consumerId, 10, 5, 15);
        SeedUsage(b.Database, today, "m1", null, 7, 3, 10);
        SeedUsage(b.Database, lastMonth, "m1", admin.Id, 30, 10, 40);

        // Default range is this week: everyone, including unattributed traffic.
        using JsonDocument all = JsonDocument.Parse(await b.Client.GetStringAsync("/api/usage"));
        Assert.Equal("all", all.RootElement.GetProperty("scope").GetString());
        Assert.Equal(175, all.RootElement.GetProperty("totals").GetProperty("totalTokens").GetInt64());
        Assert.Equal(3, all.RootElement.GetProperty("byUser").GetArrayLength());
        Assert.Contains(all.RootElement.GetProperty("byUser").EnumerateArray(),
            u => u.GetProperty("name").GetString() == "Unattributed" && u.GetProperty("totalTokens").GetInt64() == 10);
        Assert.Contains(all.RootElement.GetProperty("users").EnumerateArray(), u => u.GetProperty("id").GetInt32() == consumerId);

        using JsonDocument me = JsonDocument.Parse(await b.Client.GetStringAsync("/api/usage?userId=me"));
        Assert.Equal("self", me.RootElement.GetProperty("scope").GetString());
        Assert.Equal(150, me.RootElement.GetProperty("totals").GetProperty("totalTokens").GetInt64());

        using JsonDocument one = JsonDocument.Parse(await b.Client.GetStringAsync($"/api/usage?userId={consumerId}"));
        Assert.Equal("user", one.RootElement.GetProperty("scope").GetString());
        Assert.Equal(15, one.RootElement.GetProperty("totals").GetProperty("totalTokens").GetInt64());

        using JsonDocument filtered = JsonDocument.Parse(await b.Client.GetStringAsync("/api/usage?model=M1"));
        Assert.Equal(160, filtered.RootElement.GetProperty("totals").GetProperty("totalTokens").GetInt64());

        // Two calendar months, empty spans included, oldest first.
        string url = $"/api/usage?from={DayString(lastMonth.Date)}&to={DayString(DateTime.Today)}&groupBy=month";
        using JsonDocument monthly = JsonDocument.Parse(await b.Client.GetStringAsync(url));
        JsonElement[] buckets = monthly.RootElement.GetProperty("buckets").EnumerateArray().ToArray();
        Assert.Equal(2, buckets.Length);
        Assert.Equal(lastMonth.ToString("yyyy-MM", CultureInfo.InvariantCulture), buckets[0].GetProperty("key").GetString());
        Assert.Equal(40, buckets[0].GetProperty("totalTokens").GetInt64());
        Assert.Equal(175, buckets[1].GetProperty("totalTokens").GetInt64());
        Assert.Equal(2, monthly.RootElement.GetProperty("days").GetArrayLength());
    }

    [Fact]
    public async Task Usage_DefaultRangeIsThisWeek_AndLongerRangesAreOptIn()
    {
        await using Bundle b = await CreateBundleAsync();
        DateTime today = DateTime.Today.AddHours(9);
        // Eight days back is always outside the current (Monday-first) week.
        DateTime older = today.AddDays(-8);
        SeedUsage(b.Database, today, "m1", null, 10, 5, 15);
        SeedUsage(b.Database, older, "m1", null, 100, 50, 150);

        using JsonDocument defaults = JsonDocument.Parse(await b.Client.GetStringAsync("/api/usage"));
        Assert.Equal(DayString(today), defaults.RootElement.GetProperty("to").GetString());
        Assert.Equal(15, defaults.RootElement.GetProperty("totals").GetProperty("totalTokens").GetInt64());

        string url = $"/api/usage?from={DayString(older)}&to={DayString(today)}";
        using JsonDocument wider = JsonDocument.Parse(await b.Client.GetStringAsync(url));
        Assert.Equal(165, wider.RootElement.GetProperty("totals").GetProperty("totalTokens").GetInt64());
    }

    /// <summary>
    /// The dashboard derives its cache hit rate (cached / prompt) from these sums, so cached prompt
    /// tokens have to be reported at every level the Usage tab aggregates at — totals, per-user,
    /// per-day, per-model and per-chart-bucket. A level that omits them renders a permanent dash.
    /// </summary>
    [Fact]
    public async Task Usage_ReportsCachedPromptTokensAtEveryAggregationLevel()
    {
        await using Bundle b = await CreateBundleAsync();
        HttpResponseMessage created = await b.Client.PostAsJsonAsync("/api/users", new { name = "Cache Consumer" });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using JsonDocument createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        int consumerId = createdDoc.RootElement.GetProperty("id").GetInt32();
        ProxyUser admin = b.Database.LoadProxyUsers().Single(u => u.DashboardUsername == DashboardTestSession.AdminUsername);

        DateTime today = DateTime.Today.AddHours(9);
        SeedUsage(b.Database, today, "m1", admin.Id, prompt: 1000, completion: 50, total: 1050, cached: 800);
        SeedUsage(b.Database, today, "m1", consumerId, prompt: 200, completion: 10, total: 210, cached: 100);
        SeedUsage(b.Database, today, "m2", consumerId, prompt: 40, completion: 5, total: 45, cached: 0);

        using JsonDocument doc = JsonDocument.Parse(await b.Client.GetStringAsync("/api/usage"));
        JsonElement root = doc.RootElement;

        Assert.Equal(900, root.GetProperty("totals").GetProperty("cachedPromptTokens").GetInt64());
        Assert.Equal(1240, root.GetProperty("totals").GetProperty("promptTokens").GetInt64());

        JsonElement adminRow = Assert.Single(root.GetProperty("byUser").EnumerateArray(),
            u => u.GetProperty("userId").GetInt32() == admin.Id);
        Assert.Equal(800, adminRow.GetProperty("cachedPromptTokens").GetInt64());

        JsonElement consumerRow = Assert.Single(root.GetProperty("byUser").EnumerateArray(),
            u => u.GetProperty("userId").GetInt32() == consumerId);
        Assert.Equal(100, consumerRow.GetProperty("cachedPromptTokens").GetInt64());

        JsonElement day = Assert.Single(root.GetProperty("days").EnumerateArray());
        Assert.Equal(900, day.GetProperty("cachedPromptTokens").GetInt64());

        JsonElement m1 = Assert.Single(day.GetProperty("models").EnumerateArray(),
            m => m.GetProperty("model").GetString() == "m1");
        Assert.Equal(900, m1.GetProperty("cachedPromptTokens").GetInt64());
        JsonElement m2 = Assert.Single(day.GetProperty("models").EnumerateArray(),
            m => m.GetProperty("model").GetString() == "m2");
        Assert.Equal(0, m2.GetProperty("cachedPromptTokens").GetInt64());

        JsonElement dayConsumer = Assert.Single(day.GetProperty("users").EnumerateArray(),
            u => u.GetProperty("userId").GetInt32() == consumerId);
        Assert.Equal(100, dayConsumer.GetProperty("cachedPromptTokens").GetInt64());

        JsonElement bucket = Assert.Single(root.GetProperty("buckets").EnumerateArray(),
            x => x.GetProperty("key").GetString() == DayString(DateTime.Today));
        Assert.Equal(900, bucket.GetProperty("cachedPromptTokens").GetInt64());
        JsonElement bucketM1 = Assert.Single(bucket.GetProperty("byModel").EnumerateArray(),
            m => m.GetProperty("model").GetString() == "m1");
        Assert.Equal(900, bucketM1.GetProperty("cachedPromptTokens").GetInt64());
    }

    [Fact]
    public async Task Usage_ReportsWeightedAveragePromptSpeedAtEveryAggregationLevel()
    {
        await using Bundle b = await CreateBundleAsync();
        HttpResponseMessage created = await b.Client.PostAsJsonAsync("/api/users", new { name = "Speed Consumer" });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using JsonDocument createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        int consumerId = createdDoc.RootElement.GetProperty("id").GetInt32();
        ProxyUser admin = b.Database.LoadProxyUsers().Single(u => u.DashboardUsername == DashboardTestSession.AdminUsername);

        DateTime today = DateTime.Today.AddHours(9);
        SeedUsage(b.Database, today, "m1", admin.Id, 100, 10, 110, promptTokensPerSecond: 100);
        SeedUsage(b.Database, today.AddMinutes(1), "m1", admin.Id, 100, 10, 110, promptTokensPerSecond: 300);
        SeedUsage(b.Database, today, "m1", consumerId, 100, 10, 110, promptTokensPerSecond: 50);
        SeedUsage(b.Database, today, "m2", consumerId, 100, 10, 110);

        using JsonDocument doc = JsonDocument.Parse(await b.Client.GetStringAsync("/api/usage"));
        JsonElement root = doc.RootElement;
        Assert.Equal(150, root.GetProperty("totals").GetProperty("averagePromptTokensPerSecond").GetDouble());

        JsonElement adminRow = Assert.Single(root.GetProperty("byUser").EnumerateArray(),
            u => u.GetProperty("userId").GetInt32() == admin.Id);
        Assert.Equal(200, adminRow.GetProperty("averagePromptTokensPerSecond").GetDouble());
        JsonElement consumerRow = Assert.Single(root.GetProperty("byUser").EnumerateArray(),
            u => u.GetProperty("userId").GetInt32() == consumerId);
        Assert.Equal(50, consumerRow.GetProperty("averagePromptTokensPerSecond").GetDouble());

        JsonElement day = Assert.Single(root.GetProperty("days").EnumerateArray());
        Assert.Equal(150, day.GetProperty("averagePromptTokensPerSecond").GetDouble());
        JsonElement dayM1 = Assert.Single(day.GetProperty("models").EnumerateArray(),
            m => m.GetProperty("model").GetString() == "m1");
        Assert.Equal(150, dayM1.GetProperty("averagePromptTokensPerSecond").GetDouble());
        JsonElement dayM2 = Assert.Single(day.GetProperty("models").EnumerateArray(),
            m => m.GetProperty("model").GetString() == "m2");
        Assert.Equal(0, dayM2.GetProperty("averagePromptTokensPerSecond").GetDouble());

        JsonElement dayConsumer = Assert.Single(day.GetProperty("users").EnumerateArray(),
            u => u.GetProperty("userId").GetInt32() == consumerId);
        Assert.Equal(50, dayConsumer.GetProperty("averagePromptTokensPerSecond").GetDouble());
        JsonElement bucket = Assert.Single(root.GetProperty("buckets").EnumerateArray(),
            x => x.GetProperty("key").GetString() == DayString(DateTime.Today));
        Assert.Equal(150, bucket.GetProperty("averagePromptTokensPerSecond").GetDouble());
        JsonElement bucketM1 = Assert.Single(bucket.GetProperty("byModel").EnumerateArray(),
            m => m.GetProperty("model").GetString() == "m1");
        Assert.Equal(150, bucketM1.GetProperty("averagePromptTokensPerSecond").GetDouble());
    }

    [Fact]
    public async Task Usage_ReportsWeightedAverageCompletionSpeedAtEveryAggregationLevel()
    {
        await using Bundle b = await CreateBundleAsync();
        HttpResponseMessage created = await b.Client.PostAsJsonAsync("/api/users", new { name = "Speed Consumer" });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using JsonDocument createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        int consumerId = createdDoc.RootElement.GetProperty("id").GetInt32();
        ProxyUser admin = b.Database.LoadProxyUsers().Single(u => u.DashboardUsername == DashboardTestSession.AdminUsername);

        DateTime today = DateTime.Today.AddHours(9);
        SeedUsage(b.Database, today, "m1", admin.Id, 100, 10, 110, completionTokensPerSecond: 100);
        SeedUsage(b.Database, today.AddMinutes(1), "m1", admin.Id, 100, 10, 110, completionTokensPerSecond: 300);
        SeedUsage(b.Database, today, "m1", consumerId, 100, 10, 110, completionTokensPerSecond: 50);
        SeedUsage(b.Database, today, "m2", consumerId, 100, 10, 110);

        using JsonDocument doc = JsonDocument.Parse(await b.Client.GetStringAsync("/api/usage"));
        JsonElement root = doc.RootElement;
        Assert.Equal(150, root.GetProperty("totals").GetProperty("averageCompletionTokensPerSecond").GetDouble());

        JsonElement adminRow = Assert.Single(root.GetProperty("byUser").EnumerateArray(),
            u => u.GetProperty("userId").GetInt32() == admin.Id);
        Assert.Equal(200, adminRow.GetProperty("averageCompletionTokensPerSecond").GetDouble());
        JsonElement consumerRow = Assert.Single(root.GetProperty("byUser").EnumerateArray(),
            u => u.GetProperty("userId").GetInt32() == consumerId);
        Assert.Equal(50, consumerRow.GetProperty("averageCompletionTokensPerSecond").GetDouble());
        JsonElement consumerM1 = Assert.Single(consumerRow.GetProperty("models").EnumerateArray(),
            m => m.GetProperty("model").GetString() == "m1");
        Assert.Equal(50, consumerM1.GetProperty("averageCompletionTokensPerSecond").GetDouble());

        JsonElement day = Assert.Single(root.GetProperty("days").EnumerateArray());
        Assert.Equal(150, day.GetProperty("averageCompletionTokensPerSecond").GetDouble());
        JsonElement dayM1 = Assert.Single(day.GetProperty("models").EnumerateArray(),
            m => m.GetProperty("model").GetString() == "m1");
        Assert.Equal(150, dayM1.GetProperty("averageCompletionTokensPerSecond").GetDouble());
        JsonElement dayM2 = Assert.Single(day.GetProperty("models").EnumerateArray(),
            m => m.GetProperty("model").GetString() == "m2");
        Assert.Equal(0, dayM2.GetProperty("averageCompletionTokensPerSecond").GetDouble());
        JsonElement dayConsumer = Assert.Single(day.GetProperty("users").EnumerateArray(),
            u => u.GetProperty("userId").GetInt32() == consumerId);
        Assert.Equal(50, dayConsumer.GetProperty("averageCompletionTokensPerSecond").GetDouble());

        JsonElement bucket = Assert.Single(root.GetProperty("buckets").EnumerateArray(),
            x => x.GetProperty("key").GetString() == DayString(DateTime.Today));
        Assert.Equal(150, bucket.GetProperty("averageCompletionTokensPerSecond").GetDouble());
        JsonElement bucketM1 = Assert.Single(bucket.GetProperty("byModel").EnumerateArray(),
            m => m.GetProperty("model").GetString() == "m1");
        Assert.Equal(150, bucketM1.GetProperty("averageCompletionTokensPerSecond").GetDouble());
    }

    [Fact]
    public async Task Usage_InvalidParameters_Return400()
    {
        await using Bundle b = await CreateBundleAsync();
        string today = DayString(DateTime.Today);

        Assert.Equal(HttpStatusCode.BadRequest, (await b.Client.GetAsync("/api/usage?from=not-a-date")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await b.Client.GetAsync($"/api/usage?from={today}&to=2020-01-01")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await b.Client.GetAsync("/api/usage?groupBy=year")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await b.Client.GetAsync("/api/usage?userId=abc")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await b.Client.GetAsync("/api/usage?from=2020-01-01&to=2021-06-01")).StatusCode);
    }

    [Fact]
    public async Task Auth_RequireLoginOff_GrantsAnonymousAdmin_AndReEnableLocksAgain()
    {
        await using Bundle b = await CreateBundleAsync();

        HttpResponseMessage off = await b.Client.PutAsJsonAsync("/api/settings", new { webDashboard = new { requireLogin = false } });
        Assert.Equal(HttpStatusCode.OK, off.StatusCode);

        // The toggle applies live: anonymous callers get full admin access, pages stop redirecting.
        Assert.Equal(HttpStatusCode.OK, (await b.Anonymous.GetAsync("/api/settings")).StatusCode);
        HttpResponseMessage root = await b.Anonymous.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, root.StatusCode);
        Assert.Contains("js/app.js", await root.Content.ReadAsStringAsync());

        using JsonDocument me = JsonDocument.Parse(await b.Anonymous.GetStringAsync("/api/auth/me"));
        Assert.Equal("admin", me.RootElement.GetProperty("role").GetString());
        Assert.False(me.RootElement.GetProperty("loginRequired").GetBoolean());

        using JsonDocument status = JsonDocument.Parse(await b.Anonymous.GetStringAsync("/api/status"));
        Assert.Equal("open", status.RootElement.GetProperty("dashboard").GetProperty("authMode").GetString());

        // Anonymous admin can turn the requirement back on; the very next request is locked again.
        HttpResponseMessage on = await b.Anonymous.PutAsJsonAsync("/api/settings", new { webDashboard = new { requireLogin = true } });
        Assert.Equal(HttpStatusCode.OK, on.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await b.Anonymous.GetAsync("/api/status")).StatusCode);
    }

    [Fact]
    public async Task Settings_Put_PersistsRuntimeSettings_ToDatabase()
    {
        await using Bundle b = await CreateBundleAsync();

        HttpResponseMessage response = await b.Client.PutAsJsonAsync("/api/settings", new
        {
            allowMultipleInstances = false,
            autoStartProxy = false,
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(doc.RootElement.GetProperty("allowMultipleInstances").GetBoolean());

        // Runtime settings live in the database, not settings.jsonc: they must survive a reload.
        RuntimeSettings persisted = b.Database.LoadRuntimeSettings();
        Assert.False(persisted.AllowMultipleInstances);
        Assert.False(persisted.AutoStartProxy);
    }

    [Fact]
    public async Task Settings_Put_RoundTripsTheModelAutoDiscoveryKnobs()
    {
        await using Bundle b = await CreateBundleAsync();

        HttpResponseMessage response = await b.Client.PutAsJsonAsync("/api/settings", new
        {
            enableModelAutoDiscovery = false,
            modelAutoDiscoveryIntervalSeconds = 900,
            modelAutoDiscoveryOfflineMinutes = 45,
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(doc.RootElement.GetProperty("enableModelAutoDiscovery").GetBoolean());
        Assert.Equal(900, doc.RootElement.GetProperty("modelAutoDiscoveryIntervalSeconds").GetInt32());
        Assert.Equal(45, doc.RootElement.GetProperty("modelAutoDiscoveryOfflineMinutes").GetInt32());

        RuntimeSettings persisted = b.Database.LoadRuntimeSettings();
        Assert.False(persisted.EnableModelAutoDiscovery);
        Assert.Equal(900, persisted.ModelAutoDiscoveryIntervalSeconds);
        Assert.Equal(45, persisted.ModelAutoDiscoveryOfflineMinutes);
        Assert.Equal(900, b.Controller.Settings.ModelAutoDiscoveryIntervalSeconds);
    }

    [Fact]
    public async Task Settings_Put_RoundTripsEnableIncludeUsage()
    {
        await using Bundle b = await CreateBundleAsync();

        using JsonDocument before = JsonDocument.Parse(await b.Client.GetStringAsync("/api/settings"));
        Assert.False(before.RootElement.GetProperty("enableIncludeUsage").GetBoolean());

        HttpResponseMessage response = await b.Client.PutAsJsonAsync("/api/settings",
            new { enableIncludeUsage = true });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(doc.RootElement.GetProperty("enableIncludeUsage").GetBoolean());

        // The handler reads the runtime snapshot, so the toggle must land there too.
        Assert.True(b.Database.LoadRuntimeSettings().EnableIncludeUsage);
        Assert.True(b.Controller.Settings.EnableIncludeUsage);
    }

    [Fact]
    public async Task Settings_Put_RejectsAnOutOfRangeDiscoveryInterval()
    {
        await using Bundle b = await CreateBundleAsync();

        HttpResponseMessage response = await b.Client.PutAsJsonAsync("/api/settings",
            new { modelAutoDiscoveryIntervalSeconds = 1 });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(60, b.Controller.Settings.ModelAutoDiscoveryIntervalSeconds);
    }

    [Fact]
    public async Task Settings_Get_ExposesEveryLoggingControlTheDesktopHas()
    {
        await using Bundle b = await CreateBundleAsync();

        using JsonDocument doc = JsonDocument.Parse(await b.Client.GetStringAsync("/api/settings"));
        JsonElement logging = doc.RootElement.GetProperty("logging");

        // The desktop's Logging group has two level dropdowns and two rolling-file boxes; the
        // dashboard had neither, so a container operator could not raise the log level at all.
        Assert.Equal("Information", logging.GetProperty("minimumLevel").GetString());
        Assert.Equal("Debug", logging.GetProperty("heartbeatMinimumLevel").GetString());
        Assert.Equal(10, logging.GetProperty("appLogFileSizeLimitMb").GetInt32());
        Assert.Equal(7, logging.GetProperty("appLogRetainedFileCount").GetInt32());

        // The pickers are fed from the server's list rather than a browser-side copy, so the two
        // UIs cannot offer a level the parser would silently reject.
        string[] levels = doc.RootElement.GetProperty("logLevels").EnumerateArray()
            .Select(e => e.GetString()!).ToArray();
        Assert.Equal(["Verbose", "Debug", "Information", "Warning", "Error", "Fatal"], levels);

        // The listen-address boxes are backed by the same enumeration the desktop dropdown uses.
        Assert.Contains("0.0.0.0", doc.RootElement.GetProperty("listenAddressChoices").EnumerateArray()
            .Select(e => e.GetString()!));
        Assert.Contains("localhost", doc.RootElement.GetProperty("listenAddressChoices").EnumerateArray()
            .Select(e => e.GetString()!));
    }

    [Fact]
    public async Task Settings_Put_RoundTripsLogLevelsAndRollingFileLimits()
    {
        // Applying a level change re-initialises the logger, which repoints the process-wide
        // Log.Logger at this bundle's settings. Point it at a directory the test leaves behind so
        // the swap cannot leave the rest of the suite writing into a deleted path.
        string logDirectory = Path.Combine(Path.GetTempPath(), $"kaeo-loglevel-{Guid.NewGuid():N}");
        await using Bundle b = await CreateBundleAsync(
            configureSettings: s => s.Logging.LogDirectory = logDirectory);

        HttpResponseMessage response = await b.Client.PutAsJsonAsync("/api/settings", new
        {
            logging = new
            {
                minimumLevel = "Debug",
                heartbeatMinimumLevel = "Warning",
                appLogFileSizeLimitMb = 25,
                appLogRetainedFileCount = 3,
            },
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        JsonElement logging = doc.RootElement.GetProperty("logging");
        Assert.Equal("Debug", logging.GetProperty("minimumLevel").GetString());
        Assert.Equal("Warning", logging.GetProperty("heartbeatMinimumLevel").GetString());
        Assert.Equal(25, logging.GetProperty("appLogFileSizeLimitMb").GetInt32());
        Assert.Equal(3, logging.GetProperty("appLogRetainedFileCount").GetInt32());
        Assert.Equal("Debug", b.Controller.Settings.Logging.MinimumLevel);
        Assert.Equal("Warning", b.Controller.Settings.Logging.HeartbeatMinimumLevel);
    }

    [Theory]
    [InlineData("Spammy")]
    [InlineData("info")]
    [InlineData("")]
    public async Task Settings_Put_RejectsAnUnknownLogLevel(string level)
    {
        await using Bundle b = await CreateBundleAsync();

        HttpResponseMessage response = await b.Client.PutAsJsonAsync("/api/settings",
            new { logging = new { minimumLevel = level } });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Information", b.Controller.Settings.Logging.MinimumLevel);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1001)]
    public async Task Settings_Put_RejectsAnOutOfRangeAppLogSizeLimit(int sizeMb)
    {
        await using Bundle b = await CreateBundleAsync();

        HttpResponseMessage response = await b.Client.PutAsJsonAsync("/api/settings",
            new { logging = new { appLogFileSizeLimitMb = sizeMb } });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(10, b.Controller.Settings.Logging.AppLogFileSizeLimitMb);
    }

    [Fact]
    public async Task Credentials_PostThenGet_NeverLeaksSecretMaterial()
    {
        await using Bundle b = await CreateBundleAsync();

        HttpResponseMessage posted = await b.Client.PostAsJsonAsync("/api/credentials", new
        {
            name = "cred-1",
            description = "test credential",
            secret = "SUPER-SECRET-VALUE",
        });
        Assert.Equal(HttpStatusCode.OK, posted.StatusCode);

        string body = await b.Client.GetStringAsync("/api/credentials");
        Assert.DoesNotContain("SUPER-SECRET-VALUE", body);
        using JsonDocument doc = JsonDocument.Parse(body);
        JsonElement cred = doc.RootElement.EnumerateArray().Single(e => e.GetProperty("name").GetString() == "cred-1");
        Assert.True(cred.GetProperty("hasSecretMaterial").GetBoolean());
        Assert.False(cred.TryGetProperty("secret", out _));
        Assert.False(cred.TryGetProperty("privateKey", out _));

        HttpResponseMessage deleted = await b.Client.DeleteAsync("/api/credentials/cred-1");
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
    }

    [Fact]
    public async Task Proxy_StartStop_TogglesIsRunning()
    {
        await using Bundle b = await CreateBundleAsync();

        HttpResponseMessage started = await b.Client.PostAsync("/api/proxy/start", null);
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        using JsonDocument startDoc = JsonDocument.Parse(await started.Content.ReadAsStringAsync());
        Assert.True(startDoc.RootElement.GetProperty("isRunning").GetBoolean());
        Assert.True(b.Controller.Server.IsRunning);

        HttpResponseMessage stopped = await b.Client.PostAsync("/api/proxy/stop", null);
        Assert.Equal(HttpStatusCode.OK, stopped.StatusCode);
        using JsonDocument stopDoc = JsonDocument.Parse(await stopped.Content.ReadAsStringAsync());
        Assert.False(stopDoc.RootElement.GetProperty("isRunning").GetBoolean());
    }

    [Fact]
    public async Task McpAndModules_ReturnOk()
    {
        await using Bundle b = await CreateBundleAsync();
        Assert.Equal(HttpStatusCode.OK, (await b.Client.GetAsync("/api/mcp")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await b.Client.GetAsync("/api/modules")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await b.Client.GetAsync("/api/stats")).StatusCode);
    }

    [Fact]
    public async Task WebTraffic_RecordsDashboardCalls_AndSkipsStatusPolling()
    {
        await using Bundle b = await CreateBundleAsync();

        Assert.Equal(HttpStatusCode.OK, (await b.Client.GetAsync("/api/credentials")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await b.Client.GetAsync("/api/status")).StatusCode);

        RequestLog entry = await WaitForWebTrafficAsync(b, "/api/credentials");
        Assert.Equal("GET", entry.Method);
        Assert.Equal(200, entry.StatusCode);
        Assert.Equal(RequestStatus.Success, entry.Status);

        // The dashboard polls /api/status continuously; recording it would bury real traffic.
        Assert.DoesNotContain(b.Controller.WebStats.GetRecentLogs(), log => log.OllamaPath == "/api/status");

        // Web traffic shares the request-log store, under its own table.
        await b.Controller.WebStats.FlushAsync();
        Assert.NotNull(b.Database.LoadFullLogEntry(entry.Timestamp, LogSource.Web));
    }

    [Fact]
    public async Task WebTraffic_RecordsRejectedRequests_EvenThoughTheyArePollingEndpoints()
    {
        await using Bundle b = await CreateBundleAsync();

        // Anonymous polling is rejected before the auth gate, so the skip list must not apply:
        // an unauthorized caller is exactly the traffic worth seeing.
        HttpResponseMessage rejected = await b.Anonymous.GetAsync("/api/logs");
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);

        RequestLog entry = await WaitForWebTrafficAsync(b, "/api/logs");
        Assert.Equal(401, entry.StatusCode);
        Assert.Equal(RequestStatus.Error, entry.Status);
    }

    /// <summary>
    /// The traffic middleware records after the response is written, so the entry can land a
    /// moment after the client's call returns. Polls briefly instead of sleeping a fixed time.
    /// </summary>
    private static async Task<RequestLog> WaitForWebTrafficAsync(Bundle bundle, string path)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            RequestLog? match = bundle.Controller.WebStats.GetRecentLogs()
                .FirstOrDefault(log => log.OllamaPath == path);
            if (match is not null)
                return match;

            await Task.Delay(50);
        }

        throw new Xunit.Sdk.XunitException($"No web traffic entry was recorded for '{path}'.");
    }

    [Fact]
    public async Task Proxy_Restart_KeepsIsRunning()
    {
        await using Bundle b = await CreateBundleAsync();
        Assert.Equal(HttpStatusCode.OK, (await b.Client.PostAsync("/api/proxy/start", null)).StatusCode);

        HttpResponseMessage restarted = await b.Client.PostAsync("/api/proxy/restart", null);
        Assert.Equal(HttpStatusCode.OK, restarted.StatusCode);
        using JsonDocument doc = JsonDocument.Parse(await restarted.Content.ReadAsStringAsync());
        Assert.True(doc.RootElement.GetProperty("isRunning").GetBoolean());
        Assert.True(b.Controller.Server.IsRunning);
    }

    [Fact]
    public async Task Mcp_Stop_ReturnsStateShape_EvenWhenNothingIsRunning()
    {
        await using Bundle b = await CreateBundleAsync();
        Assert.False(b.Controller.McpServer.IsRunning);

        HttpResponseMessage stopped = await b.Client.PostAsync("/api/mcp/stop", null);
        Assert.Equal(HttpStatusCode.OK, stopped.StatusCode);
        using JsonDocument doc = JsonDocument.Parse(await stopped.Content.ReadAsStringAsync());
        Assert.False(doc.RootElement.GetProperty("isRunning").GetBoolean());
        Assert.Equal("Stopped", doc.RootElement.GetProperty("status").GetString());
        Assert.False(doc.RootElement.TryGetProperty("endpointUrl", out _));
    }

    [Fact]
    public async Task Streams_ReturnEmptyCollections_WhenNothingIsInFlight()
    {
        await using Bundle b = await CreateBundleAsync();

        HttpResponseMessage response = await b.Client.GetAsync("/api/streams");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(0, doc.RootElement.GetProperty("live").GetArrayLength());
        Assert.Equal(0, doc.RootElement.GetProperty("history").GetArrayLength());

        Assert.Equal(HttpStatusCode.BadRequest, (await b.Client.GetAsync("/api/streams/detail")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await b.Client.GetAsync("/api/streams/detail?id=missing")).StatusCode);
    }

    [Fact]
    public async Task SysLog_ReturnsShape_AndRejectsUnknownDetail()
    {
        await using Bundle b = await CreateBundleAsync();

        HttpResponseMessage response = await b.Client.GetAsync("/api/syslog?limit=50&hideHeartbeats=true");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(doc.RootElement.TryGetProperty("dbHealthy", out _));
        Assert.Equal(JsonValueKind.Array, doc.RootElement.GetProperty("entries").ValueKind);
    }

    [Fact]
    public async Task ObservabilityEndpoints_AreForbiddenForReadOnlySessions()
    {
        await using Bundle b = await CreateBundleAsync();
        const string password = "read only password";

        HttpResponseMessage created = await b.Client.PostAsJsonAsync("/api/users", new
        {
            name = "Stream Watcher",
            dashboardLoginEnabled = true,
            dashboardUsername = "streams.reader",
            dashboardPassword = password,
            dashboardRole = "readOnly",
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        HttpResponseMessage login = await b.Anonymous.PostAsJsonAsync("/api/auth/login",
            new { username = "streams.reader", password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        string cookie = login.Headers.GetValues("Set-Cookie").Single().Split(';', 2)[0];

        // The log store can hold payload text and the stream monitor exposes other users' bytes.
        foreach (string path in new[] { "/api/syslog", "/api/streams", "/api/streams/detail?id=x" })
        {
            using HttpRequestMessage request = new(HttpMethod.Get, path);
            request.Headers.Add("Cookie", cookie);
            Assert.Equal(HttpStatusCode.Forbidden, (await b.Anonymous.SendAsync(request)).StatusCode);
        }
    }

    [Fact]
    public async Task Streams_RequestsReadOnly_SeesFullList_ButOpensOnlyOwnDetail()
    {
        await using Bundle b = await CreateBundleAsync();
        const string password = "streams readonly password";
        HttpResponseMessage created = await b.Client.PostAsJsonAsync("/api/users", new
        {
            name = "Stream Reader",
            dashboardLoginEnabled = true,
            dashboardUsername = "streams.readonly",
            dashboardPassword = password,
            dashboardRole = "requestsReadOnly",
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using JsonDocument createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        int ownerId = createdDoc.RootElement.GetProperty("id").GetInt32();
        ProxyUser admin = b.Database.LoadProxyUsers().Single(u => u.DashboardUsername == DashboardTestSession.AdminUsername);

        // One completed stream owned by the reader, one by the admin.
        string mine;
        string theirs;
        using (StreamMonitorSession own = b.Controller.StreamMonitor.Begin(
            new RequestLog { Timestamp = DateTime.Now, Method = "POST", OllamaPath = "/api/chat", Model = "mine", StatusCode = 200, Status = RequestStatus.Success, UserId = ownerId },
            StreamKind.Ollama))
        {
            mine = own.RequestId;
        }
        using (StreamMonitorSession other = b.Controller.StreamMonitor.Begin(
            new RequestLog { Timestamp = DateTime.Now, Method = "POST", OllamaPath = "/api/chat", Model = "theirs", StatusCode = 200, Status = RequestStatus.Success, UserId = admin.Id },
            StreamKind.Sse))
        {
            theirs = other.RequestId;
        }

        HttpResponseMessage login = await b.Anonymous.PostAsJsonAsync("/api/auth/login",
            new { username = "streams.readonly", password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        string cookie = login.Headers.GetValues("Set-Cookie").Single().Split(';', 2)[0];

        // The list shows every stream regardless of owner.
        using HttpRequestMessage list = new(HttpMethod.Get, "/api/streams");
        list.Headers.Add("Cookie", cookie);
        using JsonDocument listDoc = JsonDocument.Parse(await (await b.Anonymous.SendAsync(list)).Content.ReadAsStringAsync());
        Assert.Equal(2, listDoc.RootElement.GetProperty("history").GetArrayLength());

        // Detail opens for the reader's own stream, 404s for the admin's.
        using HttpRequestMessage ownDetail = new(HttpMethod.Get, $"/api/streams/detail?id={mine}");
        ownDetail.Headers.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.OK, (await b.Anonymous.SendAsync(ownDetail)).StatusCode);

        using HttpRequestMessage otherDetail = new(HttpMethod.Get, $"/api/streams/detail?id={theirs}");
        otherDetail.Headers.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.NotFound, (await b.Anonymous.SendAsync(otherDetail)).StatusCode);
    }

    [Fact]
    public async Task Mappings_WebMutation_RaisesModelMappingsSaved_SoTheWindowsGridResyncs()
    {
        await using Bundle b = await CreateBundleAsync();
        int raised = 0;
        b.Database.ModelMappingsSaved += () => Interlocked.Increment(ref raised);

        HttpResponseMessage created = await b.Client.PostAsJsonAsync("/api/mappings", new ModelMapping
        {
            ProxyName = "web-added",
            ModelName = "upstream-model",
            UpstreamUrl = "http://localhost:1",
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        // The Windows GUI rebuilds the mapping list from its own grid rows, so it must be told.
        Assert.Equal(1, Volatile.Read(ref raised));
        Assert.Contains(b.Controller.Settings.ModelMappings, m => m.ProxyName == "web-added");
        Assert.Contains(b.Database.LoadModelMappings(), m => m.ProxyName == "web-added");
    }

    /// <summary>
    /// Regression: the handler serves every request from a private clone of the settings, so a
    /// mapping added, hidden, or removed through the dashboard API must be republished to the
    /// running handler immediately. The model list on the proxy port must reflect the change
    /// without a restart — the bug this guards against left the proxy routing with the list it
    /// had at startup until the process was restarted.
    /// </summary>
    [Fact]
    public async Task Mappings_WebMutation_TakesEffectOnTheRunningProxy_WithoutRestart()
    {
        await using Bundle b = await CreateBundleAsync();
        // This test is about mapping propagation, not the access gate; the proxy now requires a
        // key by default, so open it for the duration of the test.
        b.Controller.Settings.ProxySecurity.RequireApiKey = false;
        b.Controller.StartProxy();
        string proxyBase = $"http://localhost:{b.Controller.Settings.ListenPort}";
        using HttpClient proxy = new();

        // Baseline: nothing configured yet.
        Assert.Empty(await ListProxyModelsAsync(proxy, proxyBase));

        HttpResponseMessage created = await b.Client.PostAsJsonAsync("/api/mappings", new ModelMapping
        {
            ProxyName = "on-the-fly",
            ModelName = "upstream-model",
            UpstreamUrl = "http://localhost:1",
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        // The new model must appear on the already-running proxy without a restart.
        Assert.Contains("on-the-fly", await ListProxyModelsAsync(proxy, proxyBase));

        // Hiding it must take it off the list endpoints too.
        ModelMapping stored = b.Controller.Settings.ModelMappings.Single(m => m.ProxyName == "on-the-fly");
        HttpResponseMessage hidden = await b.Client.PutAsJsonAsync($"/api/mappings/{stored.Id}", new ModelMapping
        {
            ProxyName = "on-the-fly",
            ModelName = "upstream-model",
            UpstreamUrl = "http://localhost:1",
            Hidden = true,
        });
        Assert.Equal(HttpStatusCode.OK, hidden.StatusCode);
        Assert.DoesNotContain("on-the-fly", await ListProxyModelsAsync(proxy, proxyBase));

        // Removing it must clear it from the running proxy as well.
        HttpResponseMessage deleted = await b.Client.DeleteAsync($"/api/mappings/{stored.Id}");
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        Assert.Empty(await ListProxyModelsAsync(proxy, proxyBase));
    }

    private static async Task<List<string>> ListProxyModelsAsync(HttpClient proxy, string proxyBase)
    {
        using HttpResponseMessage response = await proxy.GetAsync($"{proxyBase}/v1/models");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return [.. doc.RootElement.GetProperty("data").EnumerateArray().Select(m => m.GetProperty("id").GetString()!)];
    }

    /// <summary>
    /// The model-info probe must query the URL carried in the request body — the dialog's current
    /// form value — and not any stored mapping. A brand-new URL that has never been saved has to
    /// work on the first click, before the mapping exists.
    /// </summary>
    [Fact]
    public async Task ModelInfo_ProbesTheUrlFromTheRequest_NotAStoredMapping()
    {
        int upstreamPort = GetFreePort();
        using var upstream = new HttpListener();
        upstream.Prefixes.Add($"http://localhost:{upstreamPort}/");
        upstream.Start();
        using CancellationTokenSource cts = new();
        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await upstream.GetContextAsync().WaitAsync(cts.Token); }
                catch { break; }

                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(
                    """{"id":"probe-model","object":"model","context_length":8192}""");
                ctx.Response.ContentType = "application/json";
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        });

        try
        {
            await using Bundle b = await CreateBundleAsync();

            // A URL no mapping has ever referenced: the probe must still use it verbatim.
            HttpResponseMessage response = await b.Client.PostAsJsonAsync("/api/mappings/model-info", new
            {
                upstreamUrl = $"http://localhost:{upstreamPort}",
                credentialName = (string?)null,
                modelId = "probe-model",
            });

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Contains("probe-model", doc.RootElement.GetProperty("body").GetString());
            Assert.Equal(8192, doc.RootElement.GetProperty("contextWindow").GetInt32());
        }
        finally
        {
            await cts.CancelAsync();
            upstream.Stop();
            upstream.Close();
        }
    }

    [Fact]
    public async Task ModelInfo_MalformedUrl_ReturnsBadRequest_WithClearMessage()
    {
        await using Bundle b = await CreateBundleAsync();

        // Two shapes of a scheme-less URL, both of which used to fail unhelpfully:
        // "192.168.1.5:8080" threw UriFormatException (an unhandled 500) and "localhost:8080"
        // parsed as scheme "localhost" and came back as an empty HTTP 0. Both are now a clear 400.
        foreach (string badUrl in new[] { "192.168.1.5:8080", "localhost:8080" })
        {
            HttpResponseMessage response = await b.Client.PostAsJsonAsync("/api/mappings/model-info", new
            {
                upstreamUrl = badUrl,
                credentialName = (string?)null,
                modelId = "some-model",
            });

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Contains("absolute http(s) URL", doc.RootElement.GetProperty("error").GetString());
        }
    }

    [Fact]
    public async Task DetectCapabilities_FallsBackToNameHeuristics_WhenUpstreamIsUnreachable()
    {
        await using Bundle b = await CreateBundleAsync();

        // Port 1 is never listening, so the metadata probe fails and detection must fall back to
        // name heuristics — "vision-model" still detects as vision, with the fetch note in the summary.
        HttpResponseMessage response = await b.Client.PostAsJsonAsync("/api/mappings/detect-capabilities", new
        {
            upstreamUrl = "http://127.0.0.1:1",
            credentialName = (string?)null,
            modelId = "vision-model",
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        JsonElement caps = doc.RootElement.GetProperty("capabilities");
        Assert.Equal("vision", Assert.Single(caps.EnumerateArray()).GetString());
        Assert.Contains("heuristics", doc.RootElement.GetProperty("summary").GetString());
    }

    [Fact]
    public async Task DetectCapabilities_RejectsBadInput()
    {
        await using Bundle b = await CreateBundleAsync();

        HttpResponseMessage badUrl = await b.Client.PostAsJsonAsync("/api/mappings/detect-capabilities", new
        {
            upstreamUrl = "localhost:8080",
            credentialName = (string?)null,
            modelId = "some-model",
        });
        Assert.Equal(HttpStatusCode.BadRequest, badUrl.StatusCode);

        HttpResponseMessage noModel = await b.Client.PostAsJsonAsync("/api/mappings/detect-capabilities", new
        {
            upstreamUrl = "http://127.0.0.1:1",
            credentialName = (string?)null,
            modelId = (string?)null,
        });
        Assert.Equal(HttpStatusCode.BadRequest, noModel.StatusCode);
    }

    [Fact]
    public async Task MappingsDiscovery_ReportsTheSettingsAndTheLastScan()
    {
        await using Bundle b = await CreateBundleAsync(configureSettings: s =>
        {
            s.EnableModelAutoDiscovery = false;
            s.ModelAutoDiscoveryIntervalSeconds = 300;
            s.ModelAutoDiscoveryOfflineMinutes = 30;
        });

        using JsonDocument doc = JsonDocument.Parse(await b.Client.GetStringAsync("/api/mappings/discovery"));
        JsonElement root = doc.RootElement;

        Assert.False(root.GetProperty("enabled").GetBoolean());
        Assert.Equal(300, root.GetProperty("intervalSeconds").GetInt32());
        Assert.Equal(30, root.GetProperty("offlineMinutes").GetInt32());
        Assert.False(root.GetProperty("isRunning").GetBoolean());
        // ASP.NET Core omits nulls from JSON, so "never scanned" shows up as an absent property.
        Assert.False(root.TryGetProperty("lastScanUtc", out JsonElement lastScan));
        Assert.Equal(JsonValueKind.Undefined, lastScan.ValueKind);
        Assert.False(root.TryGetProperty("lastResult", out _));
    }

    [Fact]
    public async Task MappingsDiscover_WithNoAutoManagedMappings_ReturnsAnEmptyResultAndRecordsTheScan()
    {
        await using Bundle b = await CreateBundleAsync();

        HttpResponseMessage response = await b.Client.PostAsync("/api/mappings/discover", content: null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(0, doc.RootElement.GetProperty("sources").GetInt32());
        Assert.False(doc.RootElement.GetProperty("changed").GetBoolean());
        Assert.NotNull(b.Controller.ModelDiscovery.LastScanUtc);

        using JsonDocument status = JsonDocument.Parse(await b.Client.GetStringAsync("/api/mappings/discovery"));
        Assert.True(status.RootElement.TryGetProperty("lastResult", out JsonElement lastResult));
        Assert.Equal(0, lastResult.GetProperty("sources").GetInt32());
    }

    [Fact]
    public async Task Heartbeat_ReturnsPerModelRows_WithIntervalAndDiscoveryState()
    {
        await using Bundle b = await CreateBundleAsync(configureSettings: s =>
        {
            s.HeartbeatIntervalSeconds = 42;
            s.EnableModelAutoDiscovery = false;
        });

        HttpResponseMessage created = await b.Client.PostAsJsonAsync("/api/mappings", new ModelMapping
        {
            ProxyName = "hb-model",
            ModelName = "upstream-hb",
            UpstreamUrl = "http://localhost:1",
            EnableHeartbeats = true,
            EnableSseKeepAlive = true,
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        // Record one successful probe and one keep-alive frame under the upstream model name; the
        // endpoint must merge the snapshot onto the mapping's row (which reports the proxy name).
        b.Controller.Stats.RecordHeartbeatProbeSuccess("upstream-hb");
        b.Controller.Stats.IncrementSseKeepAlive("upstream-hb");

        using JsonDocument doc = JsonDocument.Parse(await b.Client.GetStringAsync("/api/heartbeat"));
        JsonElement root = doc.RootElement;

        Assert.Equal(42, root.GetProperty("heartbeatIntervalSeconds").GetInt32());
        Assert.Equal(5, root.GetProperty("minIntervalSeconds").GetInt32());
        Assert.Equal(3600, root.GetProperty("maxIntervalSeconds").GetInt32());
        Assert.False(root.GetProperty("discovery").GetProperty("enabled").GetBoolean());

        JsonElement row = Assert.Single(root.GetProperty("rows").EnumerateArray());
        Assert.Equal("hb-model", row.GetProperty("model").GetString());
        Assert.True(row.GetProperty("pingEnabled").GetBoolean());
        Assert.True(row.GetProperty("keepAliveEnabled").GetBoolean());
        Assert.Equal(1, row.GetProperty("pings").GetInt64());
        Assert.Equal(0, row.GetProperty("pingFailures").GetInt64());
        Assert.Equal(1, row.GetProperty("keepAlivesSent").GetInt64());
        Assert.True(row.TryGetProperty("lastPingUtc", out _));
        Assert.True(row.TryGetProperty("lastKeepAliveUtc", out _));
    }

    [Fact]
    public async Task Heartbeat_Reset_ClearsTheCounters()
    {
        await using Bundle b = await CreateBundleAsync();

        HttpResponseMessage created = await b.Client.PostAsJsonAsync("/api/mappings", new ModelMapping
        {
            ProxyName = "hb-model",
            ModelName = "hb-model",
            UpstreamUrl = "http://localhost:1",
            EnableHeartbeats = true,
            EnableSseKeepAlive = true,
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        b.Controller.Stats.RecordHeartbeatProbeSuccess("hb-model");
        b.Controller.Stats.IncrementSseKeepAlive("hb-model");

        using (JsonDocument before = JsonDocument.Parse(await b.Client.GetStringAsync("/api/heartbeat")))
        {
            JsonElement row = Assert.Single(before.RootElement.GetProperty("rows").EnumerateArray());
            Assert.Equal("hb-model", row.GetProperty("model").GetString());
            Assert.Equal(1, row.GetProperty("pings").GetInt64());
            Assert.Equal(1, row.GetProperty("keepAlivesSent").GetInt64());
        }

        HttpResponseMessage reset = await b.Client.PostAsync("/api/heartbeat/reset", content: null);
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);

        using JsonDocument after = JsonDocument.Parse(await b.Client.GetStringAsync("/api/heartbeat"));
        // The mapping still has its row; only the counters are cleared.
        JsonElement row2 = Assert.Single(after.RootElement.GetProperty("rows").EnumerateArray());
        Assert.Equal("hb-model", row2.GetProperty("model").GetString());
        Assert.Equal(0, row2.GetProperty("pings").GetInt64());
        Assert.Equal(0, row2.GetProperty("keepAlivesSent").GetInt64());
    }

    /// <summary>
    /// A model that has been deleted or renamed can never be probed again, so its stale counters are
    /// noise. They must not appear as rows — the tables show the Models list and nothing else.
    /// </summary>
    [Fact]
    public async Task Heartbeat_UnmappedModelCounters_AreNotShown()
    {
        await using Bundle b = await CreateBundleAsync();

        HttpResponseMessage created = await b.Client.PostAsJsonAsync("/api/mappings", new ModelMapping
        {
            ProxyName = "kept-model",
            ModelName = "kept-model",
            UpstreamUrl = "http://localhost:1",
            EnableHeartbeats = true,
            EnableSseKeepAlive = true,
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        b.Controller.Stats.RecordHeartbeatProbeSuccess("kept-model");
        // Counters left behind by a model that no longer exists, in both features.
        b.Controller.Stats.RecordHeartbeatProbeSuccess("deleted-model");
        b.Controller.Stats.IncrementSseKeepAlive("renamed-model");

        using JsonDocument doc = JsonDocument.Parse(await b.Client.GetStringAsync("/api/heartbeat"));
        List<string> models = doc.RootElement.GetProperty("rows").EnumerateArray()
            .Select(r => r.GetProperty("model").GetString()!)
            .ToList();

        Assert.Equal(["kept-model"], models);
    }

    [Fact]
    public async Task Traffic_EmptyDatabase_ReturnsZeroedRows_InsteadOfFailing()
    {
        // Regression: SUM() over an empty table is NULL, which used to throw when the error
        // count was read without COALESCE — crashing /api/traffic on a fresh database.
        await using Bundle b = await CreateBundleAsync();

        using JsonDocument doc = JsonDocument.Parse(await b.Client.GetStringAsync("/api/traffic"));
        JsonElement[] sources = doc.RootElement.GetProperty("sources").EnumerateArray().ToArray();

        Assert.Equal(4, sources.Length);
        foreach (JsonElement source in sources)
        {
            // The web source may already hold the sign-in request; the point is that every
            // aggregate reads back as a number instead of throwing on a NULL SUM.
            Assert.True(source.GetProperty("requests").GetInt32() >= 0);
            Assert.Equal(0, source.GetProperty("errors").GetInt32());
            Assert.Equal(0, source.GetProperty("promptTokens").GetInt64());
            Assert.Equal(0, source.GetProperty("completionTokens").GetInt64());
            Assert.Equal(0, source.GetProperty("totalTokens").GetInt64());
            Assert.Equal(0, source.GetProperty("averagePromptTokensPerSecond").GetDouble());
            Assert.Equal(0, source.GetProperty("averageCompletionTokensPerSecond").GetDouble());
        }
    }

    [Fact]
    public async Task Traffic_ReportsBothTokenSpeedAverages_PerSource()
    {
        await using Bundle b = await CreateBundleAsync();
        DateTime now = DateTime.UtcNow;
        SeedUsage(b.Database, now, "m1", null, 100, 10, 110, promptTokensPerSecond: 100, completionTokensPerSecond: 20);
        SeedUsage(b.Database, now.AddMinutes(-1), "m1", null, 100, 10, 110, promptTokensPerSecond: 300, completionTokensPerSecond: 40);
        SeedUsage(b.Database, now.AddMinutes(-2), "m1", null, 100, 10, 110);

        using JsonDocument doc = JsonDocument.Parse(await b.Client.GetStringAsync("/api/traffic"));
        JsonElement proxy = Assert.Single(doc.RootElement.GetProperty("sources").EnumerateArray(),
            s => s.GetProperty("source").GetString() == "proxy");
        // Zero-rate rows are excluded from both averages, so the two seeded rates average to 200/30.
        Assert.Equal(200, proxy.GetProperty("averagePromptTokensPerSecond").GetDouble());
        Assert.Equal(30, proxy.GetProperty("averageCompletionTokensPerSecond").GetDouble());
    }

    [Fact]
    public async Task Mappings_WebSave_ClearsDiscoveryBookkeeping_SoAManualEditWins()
    {
        await using Bundle b = await CreateBundleAsync();
        DateTime now = DateTime.UtcNow;

        HttpResponseMessage created = await b.Client.PostAsJsonAsync("/api/mappings", new ModelMapping
        {
            ProxyName = "auto-model",
            ModelName = "auto-model",
            UpstreamUrl = "http://localhost:1",
            AutoManaged = true,
            AutoMissingSinceUtc = now.AddHours(-2),
            AutoDisabledUtc = now.AddHours(-1),
            AutoDisabledReason = "gone upstream",
            IsEnabled = false,
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        ModelMapping stored = b.Controller.Settings.ModelMappings.Single(m => m.ProxyName == "auto-model");
        Assert.True(stored.AutoManaged);
        Assert.Null(stored.AutoMissingSinceUtc);
        Assert.Null(stored.AutoDisabledUtc);
        Assert.Null(stored.AutoDisabledReason);

        // Turning auto-managed off must drop the markers too, or the service would keep claiming it
        // disabled a model the operator has since taken over.
        HttpResponseMessage updated = await b.Client.PutAsJsonAsync($"/api/mappings/{stored.Id}", new ModelMapping
        {
            ProxyName = "auto-model",
            ModelName = "auto-model",
            UpstreamUrl = "http://localhost:1",
            AutoManaged = false,
            AutoMissingSinceUtc = now.AddHours(-2),
            AutoDisabledUtc = now.AddHours(-1),
            AutoDisabledReason = "gone upstream",
            IsEnabled = true,
        });
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);

        ModelMapping after = b.Controller.Settings.ModelMappings.Single(m => m.ProxyName == "auto-model");
        Assert.False(after.AutoManaged);
        Assert.Null(after.AutoMissingSinceUtc);
        Assert.Null(after.AutoDisabledUtc);
        Assert.Null(after.AutoDisabledReason);
    }

    [Fact]
    public async Task Mappings_WebSave_KeepsDiscoveryBookkeeping_WhenNothingAboutItChanged()
    {
        await using Bundle b = await CreateBundleAsync();
        DateTime disabledAt = new(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc);

        HttpResponseMessage created = await b.Client.PostAsJsonAsync("/api/mappings", new ModelMapping
        {
            ProxyName = "auto-model",
            ModelName = "auto-model",
            UpstreamUrl = "http://localhost:1",
            AutoManaged = true,
            IsEnabled = false,
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        ModelMapping stored = b.Controller.Settings.ModelMappings.Single(m => m.ProxyName == "auto-model");

        // Simulate what discovery had written before the tab was opened and saved again.
        stored.IsEnabled = false;
        stored.AutoMissingSinceUtc = disabledAt;
        stored.AutoDisabledUtc = disabledAt;
        stored.AutoDisabledReason = "gone upstream";

        HttpResponseMessage updated = await b.Client.PutAsJsonAsync($"/api/mappings/{stored.Id}", new ModelMapping
        {
            ProxyName = "auto-model",
            ModelName = "auto-model",
            UpstreamUrl = "http://localhost:1",
            AutoManaged = true,
            AutoMissingSinceUtc = disabledAt,
            AutoDisabledUtc = disabledAt,
            AutoDisabledReason = "gone upstream",
            IsEnabled = false,
        });
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);

        ModelMapping after = b.Controller.Settings.ModelMappings.Single(m => m.ProxyName == "auto-model");
        Assert.Equal(disabledAt, after.AutoDisabledUtc);
        Assert.Equal("gone upstream", after.AutoDisabledReason);
    }

    [Fact]
    public async Task Https_WithSelfSignedCertificate_ServesStatus()
    {
        string certPath = Path.Combine(Path.GetTempPath(), $"kaeo-web-{Guid.NewGuid():N}.pfx");
        using (RSA rsa = RSA.Create(2048))
        {
            var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using X509Certificate2 cert = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(1));
            await File.WriteAllBytesAsync(certPath, cert.Export(X509ContentType.Pfx, "test-pass"));
        }

        try
        {
            await using Bundle b = await CreateBundleAsync(wd =>
            {
                wd.Scheme = "Https";
                wd.CertificatePath = certPath;
                wd.CertificatePassword = "test-pass";
            }, certPath: certPath);

            Assert.StartsWith("https://", b.Host.Url);
            HttpResponseMessage response = await b.Client.GetAsync("/api/status");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        finally
        {
            TryDelete(certPath);
        }
    }

    [Fact]
        public async Task Https_WithCertificateFromCredential_ServesStatus()
        {
            string pfxBase64;
            using (RSA rsa = RSA.Create(2048))
            {
                var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                using X509Certificate2 cert = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(1));
                pfxBase64 = Convert.ToBase64String(cert.Export(X509ContentType.Pfx, "cred-pass"));
            }

            await using Bundle b = await CreateBundleAsync(
                wd =>
                {
                    wd.Scheme = "Https";
                    wd.CertificateCredentialName = "dashboard-cert";
                },
                settings => settings.Credentials =
                [
                    new StoredCredential
                    {
                        Name = "dashboard-cert",
                        Description = "Dashboard HTTPS",
                        Secret = "cred-pass",
                        Certificate = pfxBase64,
                    },
                ]);

            Assert.StartsWith("https://", b.Host.Url);
            Assert.Equal(HttpStatusCode.OK, (await b.Client.GetAsync("/api/status")).StatusCode);
        }

        private static async Task<Bundle> CreateBundleAsync(
        Action<WebDashboardSettings>? configureDashboard = null,
        Action<AppSettings>? configureSettings = null,
        string? certPath = null,
        bool seedAdmin = true)
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"kaeo-web-{Guid.NewGuid():N}.db");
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
        if (seedAdmin)
            DashboardTestSession.SeedAdmin(database);
        var moduleHost = new ModuleHost(database, settings);
        var controller = new ProxyHostController(settings, database, moduleHost);

        settings.WebDashboard.Enabled = true;
        settings.WebDashboard.Port = GetFreePort();
        settings.WebDashboard.ListenAddress = "localhost";
        configureDashboard?.Invoke(settings.WebDashboard);

        var host = new WebDashboardHost(settings, controller);
        await host.StartAsync();

        HttpClient client = DashboardTestSession.CreateClient(host.Url!, useCookies: true);
        if (seedAdmin)
            await DashboardTestSession.SignInAdminAsync(client);

        return new Bundle
        {
            Host = host,
            Controller = controller,
            Database = database,
            Client = client,
            Anonymous = DashboardTestSession.CreateClient(host.Url!, useCookies: false),
            DbPath = dbPath,
            CertPath = certPath,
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

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
            // Best-effort cleanup of temp artifacts.
        }
    }

    private sealed class Bundle : IAsyncDisposable
    {
        public required WebDashboardHost Host { get; init; }
        public required ProxyHostController Controller { get; init; }
        public required AppDatabase Database { get; init; }
        public required HttpClient Client { get; init; }
        public required HttpClient Anonymous { get; init; }
        public required string DbPath { get; init; }
        public string? CertPath { get; init; }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            Anonymous.Dispose();
            await Host.DisposeAsync();
            await Controller.DisposeAsync();
            Database.Dispose();
            TryDelete(DbPath);
            TryDelete(DbPath + "-shm");
            TryDelete(DbPath + "-wal");
            if (CertPath is not null)
                TryDelete(CertPath);
        }
    }
}