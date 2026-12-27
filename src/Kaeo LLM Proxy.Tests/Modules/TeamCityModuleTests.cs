using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Core.Modules;
using Kaeo.LlmProxy.Infrastructure;
using Kaeo.LlmProxy.Infrastructure.Modules;
using Kaeo.LlmProxy.Module.TeamCity;
using Kaeo.LlmProxy.Module.TeamCity.Core;
using Kaeo.LlmProxy.Module.TeamCity.Mcp;
using Xunit;

namespace Kaeo.LlmProxy.Tests.Modules;

/// <summary>
/// Covers the TeamCity module's security-relevant surface: how a configured server URL is
/// normalised and rejected, how the access token is carried, how TeamCity's own failures are
/// turned into safe text, how the wait loop backs off, and how the settings document is
/// validated. No test talks to a real TeamCity server — every request is captured by
/// <see cref="StubServer"/>.
/// </summary>
public sealed class TeamCityModuleTests : IDisposable
{
    private const string BaseUrl = "https://ci.example.com";
    private const string RestRoot = "https://ci.example.com/app/rest/";
    private const string Credential = "teamcity-token";
    private const string Token = "tok-1234";

    private readonly Fixture _fixture = new();

    private TeamCityRepository Repository => _fixture.Module.Repository;

    public void Dispose() => _fixture.Dispose();

    // ───────────────────────────── module identity ─────────────────────────────

    [Fact]
    public void Module_HasAStableIdentity()
    {
        Assert.Equal("kaeo.teamcity", _fixture.Module.Id);
        Assert.Equal("TeamCity", _fixture.Module.Name);
        Assert.Equal("1.0.0", TeamCityModule.Version);
    }

    [Fact]
    public void Module_InitializesMoreThanOnce()
    {
        Exception? ex = Record.Exception(() => _fixture.Module.Initialize(_fixture.Context));
        Assert.Null(ex);
    }

    [Fact]
    public void Module_ContributesExactlyOneToolTarget()
    {
        IReadOnlyList<object> targets =
            _fixture.Module.CreateMcpToolTargets(new McpSessionInfo("session-1", null));

        Assert.Single(targets);
        Assert.IsType<TeamCityTools>(targets[0]);
    }

    // ───────────────────────────── server URL handling ─────────────────────────────

    [Theory]
    [InlineData(BaseUrl, RestRoot)]
    [InlineData("https://ci.example.com/", RestRoot)]
    [InlineData("  https://ci.example.com  ", RestRoot)]
    [InlineData("https://ci.example.com/app/rest", RestRoot)]
    [InlineData("https://ci.example.com/app/rest/", RestRoot)]
    [InlineData("https://ci.example.com/teamcity", "https://ci.example.com/teamcity/app/rest/")]
    [InlineData("https://ci.example.com:8443", "https://ci.example.com:8443/app/rest/")]
    [InlineData("http://localhost:8111", "http://localhost:8111/app/rest/")]
    [InlineData("http://127.0.0.1:8111", "http://127.0.0.1:8111/app/rest/")]
    public void ValidateBase_NormalisesToTheRestRoot(string configured, string expected)
        => Assert.Equal(expected, TeamCityClient.ValidateBase(configured).AbsoluteUri);

    [Theory]
    [InlineData(null, "No TeamCity server URL is configured")]
    [InlineData("", "No TeamCity server URL is configured")]
    [InlineData("   ", "No TeamCity server URL is configured")]
    [InlineData("ci.example.com", "not a valid absolute URL")]
    [InlineData("not a url", "not a valid absolute URL")]
    [InlineData("http://ci.example.com", "must use https")]
    [InlineData("http://teamcity.internal:8080", "must use https")]
    [InlineData("ftp://localhost:8111", "must use https")]
    [InlineData("https://ci.example.com/?token=abc", "query string or fragment")]
    [InlineData("https://ci.example.com#build", "query string or fragment")]
    public void ValidateBase_RejectsAnythingItCannotTrust(string? configured, string expectedFragment)
    {
        TeamCityException ex = Assert.Throws<TeamCityException>(() => TeamCityClient.ValidateBase(configured));
        Assert.Contains(expectedFragment, ex.Message);
    }

    [Fact]
    public void ValidateBase_KeepsTheTokenOutOfTheUrlItBuilds()
    {
        Uri baseUri = TeamCityClient.ValidateBase("https://ci.example.com");
        Assert.DoesNotContain(Token, baseUri.ToString());
        Assert.Equal(string.Empty, baseUri.Query);
    }

    // ───────────────────────────── timestamps ─────────────────────────────

    [Theory]
    [InlineData("20240101T120000+0000", "2024-01-01 12:00 UTC")]
    [InlineData("20240101T120000+0530", "2024-01-01 06:30 UTC")]
    [InlineData("20240101T120000-0800", "2024-01-01 20:00 UTC")]
    [InlineData("20240101T120000", "2024-01-01 12:00 UTC")]
    [InlineData("2024-01-01T12:00:00+00:00", "2024-01-01 12:00 UTC")]
    [InlineData("2024-01-01T12:00:00Z", "2024-01-01 12:00 UTC")]
    public void Timestamp_IsReadAsUtcWhateverFormatTeamCityUsed(string value, string expected)
    {
        DateTimeOffset? parsed = TeamCityTimestamp.Parse(value);

        Assert.NotNull(parsed);
        Assert.Equal(expected, TeamCityTimestamp.Describe(value));
        Assert.Equal(expected, parsed!.Value.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a timestamp")]
    [InlineData("2024-13-45T99:99:99+0000")]
    public void Timestamp_UnreadableValuesBecomeNullInsteadOfAnException(string? value)
        => Assert.Null(TeamCityTimestamp.Parse(value));

    [Theory]
    [InlineData(null, "unknown")]
    [InlineData("", "unknown")]
    [InlineData("garbage", "unknown")]
    public void Timestamp_DescribeNeverThrows(string? value, string expected)
        => Assert.Equal(expected, TeamCityTimestamp.Describe(value));

    // ───────────────────────────── result mapping ─────────────────────────────

    [Theory]
    [InlineData("finished", "SUCCESS", false, false, TeamCityResult.Success)]
    [InlineData("FINISHED", "success", false, false, TeamCityResult.Success)]
    [InlineData("finished", "FAILURE", false, false, TeamCityResult.Failure)]
    [InlineData("finished", "ERROR", false, false, TeamCityResult.Error)]
    [InlineData("finished", "UNKNOWN", false, false, TeamCityResult.Unknown)]
    [InlineData("running", "UNKNOWN", true, false, TeamCityResult.Running)]
    [InlineData("running", "PAUSED", true, false, TeamCityResult.Paused)]
    [InlineData("queued", "UNKNOWN", false, false, TeamCityResult.Queued)]
    [InlineData("unknown", "UNKNOWN", false, false, TeamCityResult.Unknown)]
    [InlineData("finished", "", false, false, TeamCityResult.Unknown)]
    [InlineData("finished", "SUCCESS", false, true, TeamCityResult.Cancelled)]
    [InlineData("queued", "SUCCESS", false, true, TeamCityResult.Cancelled)]
    [InlineData("running", "SUCCESS", true, true, TeamCityResult.Cancelled)]
    public void ResultMapper_CollapsesTeamCitysStateAndStatus(
        string? state, string? status, bool running, bool cancelled, TeamCityResult expected)
        => Assert.Equal(expected, TeamCityResultMapper.Map(state, status, running, cancelled));

    [Theory]
    [InlineData("finished", "SUCCESS", false, false, true)]
    [InlineData("finished", "FAILURE", false, false, true)]
    [InlineData("finished", "ERROR", false, false, true)]
    [InlineData("finished", "SUCCESS", false, true, true)]
    [InlineData("running", "UNKNOWN", true, false, false)]
    [InlineData("running", "PAUSED", true, false, false)]
    [InlineData("queued", "UNKNOWN", false, false, false)]
    [InlineData("unknown", "UNKNOWN", false, false, false)]
    public void OnlyFinishedBuildsAreTerminal(
        string? state, string? status, bool running, bool cancelled, bool expected)
        => Assert.Equal(expected, new TeamCityBuild { State = state, Status = status, Running = running, Cancelled = cancelled }.IsTerminal);

    // ───────────────────────────── build type table ─────────────────────────────

    [Fact]
    public void ReplaceBuildTypes_TrimsDeduplicatesAndDropsBlanks()
    {
        Repository.ReplaceBuildTypes(
        [
            new TeamCityBuildTypeConfig { Id = " Demo_Build ", Name = "  ", Project = " Demo " },
            new TeamCityBuildTypeConfig { Id = "demo_build", Name = "Duplicate", Project = "Demo" },
            new TeamCityBuildTypeConfig { Id = "   ", Name = "Dropped", Project = "Demo" },
            new TeamCityBuildTypeConfig { Id = "Other_Build", Name = "Other Build", Project = "Demo" },
        ]);

        IReadOnlyList<TeamCityBuildTypeConfig> rows = Repository.LoadBuildTypes();

        Assert.Equal(2, rows.Count);
        Assert.Equal("Demo_Build", rows[0].Id);
        Assert.Equal("Demo_Build", rows[0].Name);
        Assert.Equal("Demo", rows[0].Project);
        Assert.Equal("Other_Build", rows[1].Id);
    }

    [Fact]
    public void ReplaceBuildTypes_RemovesRowsThatAreNoLongerListed()
    {
        Repository.ReplaceBuildTypes([new TeamCityBuildTypeConfig { Id = "A", Name = "A" }]);
        Repository.ReplaceBuildTypes([new TeamCityBuildTypeConfig { Id = "B", Name = "B" }]);

        Assert.Equal(["B"], Repository.LoadBuildTypes().Select(t => t.Id).ToArray());
    }

    [Fact]
    public void ResolveBuildTypeId_MatchesTheIdFirstThenTheDisplayName()
    {
        Repository.ReplaceBuildTypes([new TeamCityBuildTypeConfig { Id = "Demo_Build", Name = "Demo Build", Project = "Demo" }]);

        Assert.Equal("Demo_Build", Repository.ResolveBuildTypeId("Demo_Build"));
        Assert.Equal("Demo_Build", Repository.ResolveBuildTypeId("demo_build"));
        Assert.Equal("Demo_Build", Repository.ResolveBuildTypeId("  Demo Build  "));
        Assert.Equal("Demo_Build", Repository.ResolveBuildTypeId("demo build"));
        Assert.Null(Repository.ResolveBuildTypeId("Nope"));
        Assert.Null(Repository.ResolveBuildTypeId("   "));
    }

    [Fact]
    public void Settings_RoundTripThroughTheDatabase()
    {
        TeamCitySettings settings = new()
        {
            ServerUrl = BaseUrl,
            CredentialName = Credential,
            Project = "Kaeo",
            TriggerToolEnabled = true,
            TimeoutSeconds = 45,
            MaxWaitSeconds = 600,
            LogTailLines = 800,
        };

        Repository.SaveSettings(settings);
        TeamCitySettings reloaded = Repository.LoadSettings();

        Assert.Equal(BaseUrl, reloaded.ServerUrl);
        Assert.Equal(Credential, reloaded.CredentialName);
        Assert.Equal("Kaeo", reloaded.Project);
        Assert.True(reloaded.StatusToolEnabled);
        Assert.True(reloaded.TriggerToolEnabled);
        Assert.Equal(45, reloaded.TimeoutSeconds);
        Assert.Equal(600, reloaded.MaxWaitSeconds);
        Assert.Equal(800, reloaded.LogTailLines);
    }

    [Fact]
    public void LoadSettings_ClampsValuesThatAreOutOfTheirSaneRange()
    {
        Repository.SaveSettings(new TeamCitySettings
        {
            ServerUrl = BaseUrl,
            TimeoutSeconds = 99_999,
            MaxWaitSeconds = 1,
            LogTailLines = 1,
            MaxLogBytes = 1,
        });

        TeamCitySettings reloaded = Repository.LoadSettings();

        Assert.InRange(reloaded.TimeoutSeconds, 5, 300);
        Assert.True(reloaded.MaxWaitSeconds > 1);
        Assert.True(reloaded.LogTailLines > 1);
        Assert.True(reloaded.MaxLogBytes > 1);
    }

    // ───────────────────────────── settings document ─────────────────────────────

    [Fact]
    public void GetSettingsJson_ExposesScalarsAndTheBuildTypeTable()
    {
        Save();
        Repository.ReplaceBuildTypes([new TeamCityBuildTypeConfig { Id = "Demo_Build", Name = "Demo Build", Project = "Demo" }]);

        JsonObject doc = JsonNode.Parse(SettingsJson.GetSettingsJson())!.AsObject();

        Assert.Equal(BaseUrl, Find(doc, "ServerUrl")!.GetValue<string>());
        JsonArray buildTypes = Find(doc, "buildTypes")!.AsArray();
        Assert.Single(buildTypes);
        Assert.Equal("Demo_Build", buildTypes[0]["id"]!.GetValue<string>());
        Assert.Equal("Demo Build", buildTypes[0]["name"]!.GetValue<string>());
        Assert.Equal("Demo", buildTypes[0]["project"]!.GetValue<string>());
    }

    [Fact]
    public void ApplySettingsJson_RoundTripsTheScalars()
    {
        JsonObject doc = Current();
        Set(doc, "Project", "Kaeo");
        Set(doc, "TimeoutSeconds", 45);
        Set(doc, "TriggerToolEnabled", true);

        SettingsJson.ApplySettingsJson(doc.ToJsonString());

        TeamCitySettings reloaded = Repository.LoadSettings();
        Assert.Equal("Kaeo", reloaded.Project);
        Assert.Equal(45, reloaded.TimeoutSeconds);
        Assert.True(reloaded.TriggerToolEnabled);
    }

    [Theory]
    [InlineData("TimeoutSeconds", 2)]
    [InlineData("TimeoutSeconds", 900)]
    [InlineData("MaxWaitSeconds", 5)]
    [InlineData("MaxWaitSeconds", 99_999)]
    [InlineData("LogTailLines", 1)]
    [InlineData("LogTailLines", 999_999)]
    [InlineData("MaxLogBytes", 10)]
    public void ApplySettingsJson_RejectsValuesOutsideTheirRange(string property, int value)
    {
        JsonObject doc = Current();
        Set(doc, property, value);

        Assert.ThrowsAny<ArgumentException>(() => SettingsJson.ApplySettingsJson(doc.ToJsonString()));
    }

    [Theory]
    [InlineData("http://ci.example.com", "must use https")]
    [InlineData("not a url", "not a valid absolute URL")]
    [InlineData("https://ci.example.com/?token=abc", "query string or fragment")]
    public void ApplySettingsJson_RejectsAServerUrlTheClientWouldReject(string serverUrl, string expectedFragment)
    {
        JsonObject doc = Current();
        Set(doc, "ServerUrl", serverUrl);

        ArgumentException ex = Assert.ThrowsAny<ArgumentException>(() => SettingsJson.ApplySettingsJson(doc.ToJsonString()));
        Assert.Contains(expectedFragment, ex.Message);
    }

    [Fact]
    public void ApplySettingsJson_AcceptsALoopbackUrlAndABlankOne()
    {
        JsonObject loopback = Current();
        Set(loopback, "ServerUrl", "http://localhost:8111");
        SettingsJson.ApplySettingsJson(loopback.ToJsonString());
        Assert.Equal("http://localhost:8111", Repository.LoadSettings().ServerUrl);

        JsonObject blank = Current();
        Set(blank, "ServerUrl", "");
        SettingsJson.ApplySettingsJson(blank.ToJsonString());
        Assert.Equal(string.Empty, Repository.LoadSettings().ServerUrl);
    }

    [Fact]
    public void ApplySettingsJson_LeavesTheBuildTypeTableAloneWhenThePropertyIsAbsent()
    {
        Repository.ReplaceBuildTypes([new TeamCityBuildTypeConfig { Id = "Demo_Build", Name = "Demo Build" }]);

        JsonObject doc = Current();
        Remove(doc, "buildTypes");
        SettingsJson.ApplySettingsJson(doc.ToJsonString());

        Assert.Equal(["Demo_Build"], Repository.LoadBuildTypes().Select(t => t.Id).ToArray());
    }

    [Fact]
    public void ApplySettingsJson_RewritesTheBuildTypeTableWhenThePropertyIsPresent()
    {
        Repository.ReplaceBuildTypes([new TeamCityBuildTypeConfig { Id = "Old_Build", Name = "Old Build" }]);

        JsonObject doc = Current();
        doc[Key(doc, "buildTypes")] = new JsonArray
        {
            new JsonObject { ["id"] = "New_Build", ["name"] = "New Build", ["project"] = "Demo" },
        };

        SettingsJson.ApplySettingsJson(doc.ToJsonString());

        Assert.Equal(["New_Build"], Repository.LoadBuildTypes().Select(t => t.Id).ToArray());
    }

    [Fact]
    public void ApplySettingsJson_ClearsTheTableOnAnEmptyArray()
    {
        Repository.ReplaceBuildTypes([new TeamCityBuildTypeConfig { Id = "Demo_Build", Name = "Demo Build" }]);

        JsonObject doc = Current();
        doc[Key(doc, "buildTypes")] = new JsonArray();

        SettingsJson.ApplySettingsJson(doc.ToJsonString());

        Assert.Empty(Repository.LoadBuildTypes());
    }

    [Fact]
    public void ApplySettingsJson_RejectsADuplicateBuildType()
    {
        JsonObject doc = Current();
        doc[Key(doc, "buildTypes")] = new JsonArray
        {
            new JsonObject { ["id"] = "Demo_Build", ["name"] = "One" },
            new JsonObject { ["id"] = "demo_build", ["name"] = "Two" },
        };

        ArgumentException ex = Assert.ThrowsAny<ArgumentException>(() => SettingsJson.ApplySettingsJson(doc.ToJsonString()));
        Assert.Contains("listed twice", ex.Message);
    }

    [Fact]
    public void ApplySettingsJson_RejectsABuildTypeWithoutAnId()
    {
        JsonObject doc = Current();
        doc[Key(doc, "buildTypes")] = new JsonArray
        {
            new JsonObject { ["id"] = "  ", ["name"] = "Nameless" },
        };

        ArgumentException ex = Assert.ThrowsAny<ArgumentException>(() => SettingsJson.ApplySettingsJson(doc.ToJsonString()));
        Assert.Contains("build type id", ex.Message);
    }

    // ───────────────────────── client: how requests are shaped ─────────────────────────

    [Fact]
    public async Task Client_CarriesTheTokenInABearerHeaderAndNeverInTheUrl()
    {
        StubServer server = new();
        server.Reply("""{"version":"2024.07.0","currentNodeName":"ci-01"}""");

        using TeamCityClient client = Client(server, token: "  tok-1234  ");
        TeamCityServerInfo info = await client.GetServerInfoAsync(default);

        Assert.Equal("2024.07.0", info.Version);
        Assert.Equal("ci-01", info.NodeName);

        CapturedRequest request = Assert.Single(server.Requests);
        Assert.Equal("Bearer tok-1234", request.Authorization);
        Assert.DoesNotContain(Token, request.Uri.ToString());
        Assert.Equal("/app/rest/server", request.Path);
        Assert.Equal(string.Empty, request.Query);
    }

    [Fact]
    public async Task Client_OmitsTheAuthorizationHeaderWhenNoTokenWasResolved()
    {
        StubServer server = new();
        server.Reply("""{"version":"2024.07.0"}""");

        using TeamCityClient client = Client(server, token: "   ");
        await client.GetServerInfoAsync(default);

        Assert.Null(Assert.Single(server.Requests).Authorization);
    }

    [Fact]
    public async Task GetBuilds_EncodesTheWholeLocatorSoCallerTextCannotInjectTerms()
    {
        StubServer server = new();
        server.Reply("""{"build":[]}""");

        using TeamCityClient client = Client(server);
        await client.GetBuildsAsync("buildType:Demo_Build", "main,branch:evil", 5, default);

        string query = Assert.Single(server.Requests).Query;
        Assert.Equal("/app/rest/builds", server.Requests[0].Path);
        Assert.DoesNotContain(",", query);
        Assert.Contains("locator=buildType%3ADemo_Build%2Ccount%3A5%2Cbranch%3Amain%2Cbranch%3Aevil", query);
    }

    [Fact]
    public async Task GetBuild_AddressesANumericIdOnThePath()
    {
        StubServer server = new();
        server.Reply(BuildJson());

        using TeamCityClient client = Client(server);
        TeamCityBuild build = await client.GetBuildAsync(" 12345 ", default);

        CapturedRequest request = Assert.Single(server.Requests);
        Assert.Equal("/app/rest/builds/id:12345", request.Path);
        Assert.DoesNotContain("locator=", request.Query);
        Assert.Equal(12345, build.Id);
    }

    [Fact]
    public async Task GetBuild_TreatsAnythingElseAsAnEncodedLocator()
    {
        StubServer server = new();
        server.Reply(BuildJson());

        using TeamCityClient client = Client(server);
        await client.GetBuildAsync("id:1,count:2", default);

        CapturedRequest request = Assert.Single(server.Requests);
        Assert.Equal("/app/rest/builds", request.Path);
        Assert.Contains("locator=id%3A1%2Ccount%3A2", request.Query);
    }

    [Fact]
    public async Task GetBuild_RejectsABlankIdWithoutReachingTheServer()
    {
        StubServer server = new();
        using TeamCityClient client = Client(server);

        TeamCityException ex = await Assert.ThrowsAsync<TeamCityException>(() => client.GetBuildAsync("   ", default));

        Assert.Equal("A build id is required.", ex.Message);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task GetQueue_ReadsTheWaitingReasonTeamCityGave()
    {
        StubServer server = new();
        server.Reply("""{"build":[{"id":7,"state":"queued","status":"unknown","branchName":"main","buildType":{"id":"Demo_Build","name":"Demo"},"waitingReason":{"text":"Waiting for an agent"}}]}""");

        using TeamCityClient client = Client(server);
        IReadOnlyList<TeamCityQueuedBuild> queue = await client.GetQueueAsync("Demo", default);

        TeamCityQueuedBuild entry = Assert.Single(queue);
        Assert.Equal(7, entry.Id);
        Assert.Equal("Demo", entry.BuildTypeName);
        Assert.Equal("Waiting for an agent", entry.WaitingText);
        Assert.Equal(TeamCityResult.Queued, entry.Result);
        Assert.Equal("/app/rest/buildQueue", Assert.Single(server.Requests).Path);
    }

    // ───────────────────────── client: how failures are reported ─────────────────────────

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Errors_ARejectedTokenIsNamedWithoutLeavingTheToken(HttpStatusCode status)
    {
        StubServer server = new();
        server.Reply(status, """{"error":"token 'tok-1234' is not valid"}""");

        using TeamCityClient client = Client(server);
        TeamCityException ex = await Assert.ThrowsAsync<TeamCityException>(() => client.GetServerInfoAsync(default));

        Assert.Contains("TeamCity rejected the access token", ex.Message);
        Assert.DoesNotContain(Token, ex.Message);
        Assert.Equal(status, ex.StatusCode);
    }

    [Fact]
    public async Task Errors_ANotFoundSurfacesTeamCitysOwnExplanation()
    {
        StubServer server = new();
        server.Reply(HttpStatusCode.NotFound, """{"error":"no such build"}""");

        using TeamCityClient client = Client(server);
        TeamCityException ex = await Assert.ThrowsAsync<TeamCityException>(() => client.GetBuildAsync("999", default));

        Assert.Equal("TeamCity has no builds/id:999: no such build", ex.Message);
        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
    }

    [Fact]
    public async Task Errors_ANotFoundWithNoBodyStillSaysWhatWasAskedFor()
    {
        StubServer server = new();
        server.Reply(HttpStatusCode.NotFound);

        using TeamCityClient client = Client(server);
        TeamCityException ex = await Assert.ThrowsAsync<TeamCityException>(() => client.GetBuildAsync("999", default));

        Assert.Equal("TeamCity has no builds/id:999. Check the build name or id.", ex.Message);
    }

    [Fact]
    public async Task Errors_ABadRequestIsAttributedToTheRequest()
    {
        StubServer server = new();
        server.Reply(HttpStatusCode.BadRequest, """{"error":"locator is bad"}""");

        using TeamCityClient client = Client(server);
        TeamCityException ex = await Assert.ThrowsAsync<TeamCityException>(() => client.GetBuildTypesAsync("Demo", default));

        Assert.Equal("TeamCity rejected the request for buildTypes: locator is bad", ex.Message);
    }

    [Fact]
    public async Task Errors_AServerFailureNamesTheStatusCode()
    {
        StubServer server = new();
        server.Reply(HttpStatusCode.ServiceUnavailable, "maintenance");

        using TeamCityClient client = Client(server);
        TeamCityException ex = await Assert.ThrowsAsync<TeamCityException>(() => client.GetServerInfoAsync(default));

        Assert.Equal(
            $"The TeamCity server failed while handling server (HTTP {(int)HttpStatusCode.ServiceUnavailable}).",
            ex.Message);
    }

    [Fact]
    public async Task Errors_ARedirectIsReportedInsteadOfFollowed()
    {
        StubServer server = new();
        server.ReplyRedirect("https://elsewhere.example.org/login");

        using TeamCityClient client = Client(server);
        TeamCityException ex = await Assert.ThrowsAsync<TeamCityException>(() => client.GetServerInfoAsync(default));

        Assert.Contains("redirect to 'elsewhere.example.org'", ex.Message);
        Assert.Contains("Redirects are not followed", ex.Message);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task Errors_ALoginPageInsteadOfJsonIsDiagnosed()
    {
        StubServer server = new();
        server.Reply("<html>please log in</html>");

        using TeamCityClient client = Client(server);
        TeamCityException ex = await Assert.ThrowsAsync<TeamCityException>(() => client.GetServerInfoAsync(default));

        Assert.Contains("is not JSON", ex.Message);
        Assert.Contains("First characters: <html>please log in</html>", ex.Message);
    }

    [Fact]
    public async Task Errors_AnEmptyBodyIsReportedAsEmpty()
    {
        StubServer server = new();
        server.Reply("   ");

        using TeamCityClient client = Client(server);
        TeamCityException ex = await Assert.ThrowsAsync<TeamCityException>(() => client.GetServerInfoAsync(default));

        Assert.Equal("TeamCity returned an empty response for server.", ex.Message);
    }

    [Fact]
    public async Task Responses_ADeclaredSizeOverTheLimitIsAnErrorRatherThanATruncation()
    {
        StubServer server = new();
        server.Reply(new string('x', 70_000));

        using TeamCityClient client = Client(server);
        TeamCityException ex = await Assert.ThrowsAsync<TeamCityException>(() => client.GetServerInfoAsync(default));

        Assert.Equal(
            $"TeamCity sent a {70_000:N0} byte response, over the {64_000:N0} byte limit.",
            ex.Message);
    }

    // ───────────────────────── client: log tail and triggering ─────────────────────────

    [Fact]
    public async Task LogTail_ReturnsTheWholeLogWhenItFits()
    {
        StubServer server = new();
        server.Reply("alpha\nbeta\ngamma");

        using TeamCityClient client = Client(server);
        string tail = await client.GetLogTailAsync(42, default);

        Assert.Equal(string.Join(Environment.NewLine, "alpha", "beta", "gamma"), tail);
        Assert.Equal("/app/rest/builds/id:42/log", Assert.Single(server.Requests).Path);
    }

    [Fact]
    public async Task LogTail_ADeclaredSizeOverTheCapIsAnError()
    {
        StubServer server = new();
        server.Reply(new string('x', 5_000));

        using TeamCityClient client = Client(server, settings: Settings(maxLogBytes: 1_000));
        TeamCityException ex = await Assert.ThrowsAsync<TeamCityException>(() => client.GetLogTailAsync(42, default));

        Assert.Equal(
            $"The log for build 42 is {5_000:N0} bytes, over the {1_000:N0} byte limit configured for this module.",
            ex.Message);
    }

    [Fact]
    public async Task LogTail_AStreamedLogThatPassesTheCapIsAbandoned()
    {
        StubServer server = new();
        server.Reply(string.Join('\n', Enumerable.Repeat("0123456789", 200)), hideContentLength: true);

        using TeamCityClient client = Client(server, settings: Settings(maxLogBytes: 1_000));
        TeamCityException ex = await Assert.ThrowsAsync<TeamCityException>(() => client.GetLogTailAsync(42, default));

        Assert.Equal(
            $"The log for build 42 exceeded the {1_000:N0} byte limit configured for this module.",
            ex.Message);
    }

    [Fact]
    public async Task Trigger_PostsTheBuildTypeCommentAndProperties()
    {
        StubServer server = new();
        server.Reply("""{"id":"9001"}""");

        using TeamCityClient client = Client(server);
        long queued = await client.TriggerAsync(
            "Demo_Build", "go", new Dictionary<string, string> { ["cfg"] = "release" }, default);

        Assert.Equal(9001, queued);
        CapturedRequest request = Assert.Single(server.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/app/rest/queue", request.Path);
        Assert.Contains("""{"buildType":{"id":"Demo_Build","comment":"go","property":[{"name":"cfg","value":"release"}]}}""",
            request.Body);
    }

    [Fact]
    public async Task Trigger_EscapesTheTextItInterpolatesIntoTheBody()
    {
        StubServer server = new();
        server.Reply("""{"id":1}""");

        using TeamCityClient client = Client(server);
        await client.TriggerAsync("Demo", "he said \"stop\"", null, default);

        Assert.Contains(@"he said \""stop\""", Assert.Single(server.Requests).Body);
    }

    [Fact]
    public async Task Trigger_AReplyWithoutABuildIdIsAnError()
    {
        StubServer server = new();
        server.Reply("""{"message":"accepted"}""");

        using TeamCityClient client = Client(server);
        TeamCityException ex = await Assert.ThrowsAsync<TeamCityException>(
            () => client.TriggerAsync("Demo_Build", null, null, default));

        Assert.Equal("TeamCity accepted the trigger request but did not return a queued build id.", ex.Message);
    }

    // ───────────────────────── client: text plumbing ─────────────────────────

    [Theory]
    [InlineData("", "")]
    [InlineData("   ", "")]
    [InlineData("""{"error":"  bad locator  "}""", "bad locator")]
    [InlineData("""{"status":"no explanation here"}""", """{"status":"no explanation here"}""")]
    [InlineData("{ this is not json", "{ this is not json")]
    public void SummarizeErrorBody_PrefersTeamCitysOwnExplanation(string body, string expected)
        => Assert.Equal(expected, TeamCityClient.SummarizeErrorBody(body));

    [Fact]
    public void SummarizeErrorBody_FlattensNewlinesAndTruncatesLongBodies()
    {
        Assert.Equal("line one  line two", TeamCityClient.SummarizeErrorBody("line one\r\nline two"));

        string summary = TeamCityClient.SummarizeErrorBody(new string('x', 400));
        Assert.Equal(301, summary.Length);
        Assert.EndsWith("…", summary, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("server", null, "https://ci.example.com/app/rest/server")]
    [InlineData("/server", null, "https://ci.example.com/app/rest/server")]
    [InlineData("builds", "locator=a%3Ab", "https://ci.example.com/app/rest/builds?locator=a%3Ab")]
    public void BuildUri_JoinsTheValidatedBaseWithFixedPaths(string path, string? query, string expected)
    {
        using TeamCityClient client = Client(new StubServer());
        Assert.Equal(expected, client.BuildUri(path, query).ToString());
    }

    [Fact]
    public void BuildUri_KeepsEncodedTextInsideTheValueItBelongsTo()
    {
        using TeamCityClient client = Client(new StubServer());
        Uri uri = client.BuildUri("builds", "locator=" + TeamCityClient.Encode("Demo_Build,count:5"));

        Assert.Equal("/app/rest/builds", uri.AbsolutePath);
        Assert.Contains("locator=Demo_Build%2Ccount%3A5", uri.Query);
    }

    // ───────────────────────── service: preparing a client ─────────────────────────

    [Fact]
    public void TryPrepare_NamesTheFirstMissingPieceRatherThanFailingLater()
    {
        TeamCityService service = new(Repository, _fixture.Secrets);

        Save(serverUrl: string.Empty);
        Assert.False(service.TryPrepare(out _, out _, out string noServer));
        Assert.Contains("not configured", noServer);

        Save(credential: null);
        Assert.False(service.TryPrepare(out _, out _, out string noCredential));
        Assert.Contains("no credential selected", noCredential);

        Save();
        Assert.False(service.TryPrepare(out _, out _, out string missingSecret));
        Assert.Contains($"'{Credential}' is empty or no longer exists", missingSecret);

        _fixture.Secrets.Store[Credential] = Token;
        _fixture.Secrets.Fails = true;
        Assert.False(service.TryPrepare(out _, out _, out string storeUnreadable));
        Assert.Contains("could not be read from the credential store", storeUnreadable);
        _fixture.Secrets.Fails = false;

        Assert.True(service.TryPrepare(out TeamCityClient? client, out TeamCitySettings settings, out string error));
        Assert.Equal(string.Empty, error);
        Assert.Equal(BaseUrl, settings.ServerUrl);
        client?.Dispose();
    }

    [Fact]
    public void TryPrepare_ReportsAnInsecureServerUrlWithoutLeakingTheToken()
    {
        Save(serverUrl: "http://ci.example.com");
        _fixture.Secrets.Store[Credential] = Token;
        TeamCityService service = new(Repository, _fixture.Secrets);

        Assert.False(service.TryPrepare(out TeamCityClient? client, out _, out string error));
        Assert.Null(client);
        Assert.Contains("must use https", error);
        Assert.DoesNotContain(Token, error);
    }

    [Fact]
    public void ResolveBuildType_PassesThroughUntilBuildsAreConfigured()
    {
        TeamCityService service = new(Repository, _fixture.Secrets);
        TeamCitySettings settings = Settings();

        Assert.Equal("Any_Build", service.ResolveBuildType(settings, "  Any_Build  ", out string error));
        Assert.Equal(string.Empty, error);

        Assert.Null(service.ResolveBuildType(settings, "   ", out string blank));
        Assert.Equal("A build name or build type id is required.", blank);
    }

    [Fact]
    public void ResolveBuildType_MatchesIdThenNameAndListsTheKnownBuildsOnAMiss()
    {
        TeamCityService service = new(Repository, _fixture.Secrets);
        TeamCitySettings settings = Settings();
        settings.BuildTypes.Add(new TeamCityBuildTypeConfig { Id = "Demo_Build", Name = "Demo", Project = "Demo" });
        settings.BuildTypes.Add(new TeamCityBuildTypeConfig { Id = "Other_Build", Name = "Other", Project = "Demo" });

        Assert.Equal("Demo_Build", service.ResolveBuildType(settings, "demo", out _));
        Assert.Equal("Other_Build", service.ResolveBuildType(settings, "Other_Build", out _));

        Assert.Null(service.ResolveBuildType(settings, "Third", out string error));
        Assert.Contains("Known builds: Demo, Other", error);
    }

    [Fact]
    public void ResolveProject_FallsBackToTheConfiguredDefault()
    {
        TeamCityService service = new(Repository, _fixture.Secrets);

        Assert.Equal("Other", service.ResolveProject(Settings(), " Other ", out _));
        Assert.Equal("Demo", service.ResolveProject(Settings(), null, out _));

        TeamCitySettings noDefault = Settings();
        noDefault.Project = string.Empty;
        Assert.Equal(string.Empty, service.ResolveProject(noDefault, null, out string error));
        Assert.Contains("no default project configured", error);
    }

    // ───────────────────────── service: the wait loop ─────────────────────────

    [Fact]
    public async Task Wait_PollsUntilTheBuildFinishesWithABackingOffInterval()
    {
        StubServer server = new();
        server.Reply(BuildJson(state: "running", status: "UNKNOWN", running: true));
        server.Reply(BuildJson(state: "running", status: "UNKNOWN", running: true));
        server.Reply(BuildJson(state: "running", status: "UNKNOWN", running: true));
        server.Reply(BuildJson());

        List<int> pauses = [];
        DateTimeOffset clock = DateTimeOffset.UnixEpoch;
        TeamCityService service = new(Repository, _fixture.Secrets);
        using TeamCityClient client = Client(server);

        TeamCityWaitOutcome outcome = await service.WaitAsync(
            client, "12345", null, null, 600, default,
            (pause, _) =>
            {
                pauses.Add((int)pause.TotalSeconds);
                clock = clock.Add(pause);
                return Task.CompletedTask;
            },
            () => clock);

        Assert.Equal(TeamCityWaitStatus.Completed, outcome.Status);
        Assert.Equal(4, outcome.Polls);
        Assert.Equal(new[] { 2, 3, 4 }, pauses);
        Assert.Equal(TimeSpan.FromSeconds(9), outcome.Elapsed);
        Assert.NotNull(outcome.Build);
        Assert.True(outcome.Build!.IsTerminal);
    }

    [Fact]
    public async Task Wait_GivesUpWhenTheBudgetRunsOut()
    {
        StubServer server = new();
        for (int i = 0; i < 8; i++) server.Reply(BuildJson(state: "running", status: "UNKNOWN", running: true));

        DateTimeOffset clock = DateTimeOffset.UnixEpoch;
        TeamCityService service = new(Repository, _fixture.Secrets);
        using TeamCityClient client = Client(server);

        TeamCityWaitOutcome outcome = await service.WaitAsync(
            client, "1", null, null, 10, default,
            (pause, _) =>
            {
                clock = clock.Add(pause);
                return Task.CompletedTask;
            },
            () => clock);

        Assert.Equal(TeamCityWaitStatus.TimedOut, outcome.Status);
        Assert.Equal(5, outcome.Polls);
        Assert.Equal(TimeSpan.FromSeconds(10), outcome.Elapsed);
        Assert.Equal(5, server.Requests.Count);
    }

    [Fact]
    public async Task Wait_SaysThereIsNothingToWaitForWhenNoBuildMatches()
    {
        StubServer server = new();
        server.Reply("""{"build":[]}""");

        TeamCityService service = new(Repository, _fixture.Secrets);
        using TeamCityClient client = Client(server);

        TeamCityWaitOutcome outcome = await service.WaitAsync(client, null, "Demo_Build", null, 60, default);

        Assert.Equal(TeamCityWaitStatus.Completed, outcome.Status);
        Assert.Null(outcome.Build);
        Assert.Equal(1, outcome.Polls);
        Assert.Contains("buildType%3ADemo_Build", Assert.Single(server.Requests).Query);
    }

    [Fact]
    public async Task Wait_ReportsCancelledWhenTheCallerGoesAwayMidPoll()
    {
        StubServer server = new();
        TeamCityService service = new(Repository, _fixture.Secrets);
        using TeamCityClient client = Client(server);
        using CancellationTokenSource cts = new();
        cts.Cancel();

        TeamCityWaitOutcome outcome = await service.WaitAsync(client, "1", null, null, 60, cts.Token);

        Assert.Equal(TeamCityWaitStatus.Cancelled, outcome.Status);
        Assert.Equal(0, outcome.Polls);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task Wait_ReportsCancelledDuringThePauseButKeepsTheLastBuild()
    {
        StubServer server = new();
        server.Reply(BuildJson(state: "running", status: "UNKNOWN", running: true));

        TeamCityService service = new(Repository, _fixture.Secrets);
        using TeamCityClient client = Client(server);

        TeamCityWaitOutcome outcome = await service.WaitAsync(
            client, "1", null, null, 60, default,
            (_, _) => Task.FromException(new OperationCanceledException()));

        Assert.Equal(TeamCityWaitStatus.Cancelled, outcome.Status);
        Assert.Equal(1, outcome.Polls);
        Assert.NotNull(outcome.Build);
    }

    // ───────────────────────── mcp tools: ci_status ─────────────────────────

    [Fact]
    public async Task StatusTool_ReportsEveryBuildTypeAndTheTally()
    {
        StubServer server = new();
        server.Reply("""{"version":"2024.07.0","currentNodeName":"ci-01"}""");
        server.Reply("""{"buildType":["""
            + """{"id":"A","name":"Alpha","projectName":"Demo","status":"SUCCESS"},"""
            + """{"id":"B","name":"Bravo","projectName":"Demo","status":"FAILURE"},"""
            + """{"id":"C","name":"Charlie","projectName":"Demo","status":"UNKNOWN"}]}""");

        string output = await Tools(server).StatusAsync(null, default);

        Assert.Contains("TeamCity 2024.07.0 on ci-01", output);
        Assert.Contains("Project: Demo", output);
        Assert.Contains("- Alpha (A): success [Demo]", output);
        Assert.Contains("- Bravo (B): failure [Demo]", output);
        Assert.Contains("- Charlie (C): unknown [Demo]", output);
        Assert.Contains("1 passing, 1 failing, 0 building, 1 unknown. 3 build type(s) total.", output);
    }

    [Fact]
    public async Task StatusTool_UsesTheCallersProjectAndTheServersOwnStatusText()
    {
        StubServer server = new();
        server.Reply("""{"version":"2024.07.0"}""");
        server.Reply("""{"buildType":[{"id":"A","name":"Alpha","status":"UNKNOWN","building":true,"statusText":"waiting for an agent"}]}""");

        string output = await Tools(server).StatusAsync("Other", default);

        Assert.Contains("Project: Other", output);
        Assert.Contains("- Alpha (A): running — waiting for an agent", output);
        Assert.Contains("0 passing, 0 failing, 1 building. 1 build type(s) total.", output);
        Assert.Contains("locator=project%3AOther", server.Requests[1].Query);
    }

    [Fact]
    public async Task StatusTool_SaysWhenNothingIsVisible()
    {
        StubServer server = new();
        server.Reply("""{"version":"2024.07.0"}""");
        server.Reply("""{"buildType":[]}""");

        Assert.Contains("No build types are visible in this project", await Tools(server).StatusAsync(null, default));
    }

    [Fact]
    public async Task StatusTool_RefusesToRunWhenTheStatusToolsAreSwitchedOff()
    {
        StubServer server = new();

        string output = await Tools(server, status: false).StatusAsync(null, default);

        Assert.Equal("The TeamCity status tools are disabled in the TeamCity module settings.", output);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task Tools_ReportMissingConfigurationWithoutTouchingTheServer()
    {
        StubServer server = new();
        TeamCityTools tools = Tools(server, credential: null);

        Assert.Contains("no credential selected", await tools.StatusAsync(null, default));
        Assert.Contains("no credential selected", await tools.QueueAsync(null, default));
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task Tools_PrefixTeamCitysOwnFailureSoTheCallerKnowsItCameFromTheServer()
    {
        StubServer server = new();
        server.Reply(HttpStatusCode.Unauthorized);

        string output = await Tools(server).StatusAsync(null, default);

        Assert.StartsWith("TeamCity: TeamCity rejected the access token.", output);
        Assert.DoesNotContain(Token, output);
    }

    // ───────────────────────── mcp tools: ci_builds and ci_build ─────────────────────────

    [Fact]
    public async Task BuildsTool_ListsTheWholeProjectWhenNoBuildIsNamed()
    {
        StubServer server = new();
        server.Reply(BuildsJson());

        string output = await Tools(server).BuildsAsync(null, null, null, default);

        Assert.Contains("Last 1 build(s) for Demo:", output);
        Assert.Contains("- #12345 Demo on main: success", output);
        Assert.Contains("locator=project%3ADemo%2Ccount%3A10", Assert.Single(server.Requests).Query);
    }

    [Theory]
    [InlineData(null, "count%3A10")]
    [InlineData(0, "count%3A1")]
    [InlineData(25, "count%3A25")]
    [InlineData(500, "count%3A50")]
    public async Task BuildsTool_ClampsTheRequestedCount(int? count, string expected)
    {
        StubServer server = new();
        server.Reply("""{"build":[]}""");

        await Tools(server).BuildsAsync(null, null, count, default);

        Assert.Contains(expected, Assert.Single(server.Requests).Query);
    }

    [Fact]
    public async Task BuildsTool_RejectsABuildThisModuleDoesNotKnow()
    {
        StubServer server = new();
        TeamCityTools tools = Tools(server);
        Repository.ReplaceBuildTypes([new TeamCityBuildTypeConfig { Id = "Demo_Build", Name = "Demo", Project = "Demo" }]);

        Assert.Contains("is not a build this module knows about", await tools.BuildsAsync("Nope", null, null, default));
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task BuildsTool_SaysWhenThereIsNothingToReport()
    {
        StubServer server = new();
        server.Reply("""{"build":[]}""");

        Assert.Equal(
            "TeamCity has no builds to report for Demo.",
            await Tools(server).BuildsAsync(null, null, null, default));
    }

    [Fact]
    public async Task BuildTool_AddsTimingsStatusTextAndUrl()
    {
        StubServer server = new();
        server.Reply("""{"id":55,"buildTypeId":"Demo_Build","state":"finished","status":"SUCCESS","branchName":"<default>","personal":true,"statusText":"ok","webUrl":"https://ci.example.com/x","queueDate":"20250102T030000+0000","startDate":"20250102T030100+0000","finishDate":"20250102T030405+0000","buildType":{"id":"Demo_Build","name":"Demo"}}""");

        string output = await Tools(server).BuildAsync("55", default);

        Assert.Contains("- #55 Demo: success (2025-01-02 03:04 UTC)", output);
        Assert.Contains("  queued: 2025-01-02 03:00 UTC", output);
        Assert.Contains("  started: 2025-01-02 03:01 UTC", output);
        Assert.Contains("  finished: 2025-01-02 03:04 UTC", output);
        Assert.Contains("  personal build (not a default-branch build)", output);
        Assert.Contains("  server says: ok", output);
        Assert.Contains("  url: https://ci.example.com/x", output);
    }

    [Fact]
    public async Task BuildTool_RequiresABuildId()
    {
        StubServer server = new();

        Assert.Equal("A build id is required.", await Tools(server).BuildAsync("   ", default));
        Assert.Empty(server.Requests);
    }

    [Fact]
    public void DescribeBuild_NamesTheBranchOnlyWhenItIsNotTheDefault()
    {
        TeamCityBuild build = new()
        {
            Id = 7,
            BuildTypeId = "Demo_Build",
            State = "finished",
            Status = "FAILURE",
            FinishDate = "20250102T030405+0000",
            BuildTypeRef = new TeamCityBuildTypeRef { Id = "Demo_Build", Name = "Demo" },
        };

        Assert.Equal("- #7 Demo: failure (2025-01-02 03:04 UTC)", TeamCityTools.DescribeBuild(build));

        build.BranchName = "<default>";
        Assert.Equal("- #7 Demo: failure (2025-01-02 03:04 UTC)", TeamCityTools.DescribeBuild(build));

        build.BranchName = "main";
        Assert.Equal("- #7 Demo on main: failure (2025-01-02 03:04 UTC)", TeamCityTools.DescribeBuild(build));

        build.State = "running";
        build.Status = "UNKNOWN";
        build.Running = true;
        build.StartDate = "20250102T030405+0000";
        Assert.Equal("- #7 Demo on main: running (running since 2025-01-02 03:04 UTC)", TeamCityTools.DescribeBuild(build));
    }

    // ───────────────────────── mcp tools: ci_wait, ci_queue, ci_log, ci_trigger ─────────────────────────

    [Fact]
    public async Task WaitTool_DescribesTheFinishedBuild()
    {
        StubServer server = new();
        server.Reply(BuildJson());

        string output = await Tools(server).WaitAsync(null, "12345", null, 60, default);

        Assert.Contains("Build finished after ", output);
        Assert.Contains("(1 check(s))", output);
        Assert.Contains("- #12345 Demo on main: success", output);
    }

    [Fact]
    public async Task WaitTool_WatchesTheLatestBuildOfANamedBuild()
    {
        StubServer server = new();
        server.Reply("""{"build":[]}""");

        string output = await Tools(server).WaitAsync("Any_Build", null, null, 60, default);

        Assert.Equal(
            "TeamCity reported no build matching that build type, so there is nothing to wait for.", output);
        Assert.Contains("buildType%3AAny_Build", Assert.Single(server.Requests).Query);
    }

    [Fact]
    public async Task QueueTool_ExplainsWhyABuildIsWaiting()
    {
        StubServer server = new();
        server.Reply("""{"build":[{"id":7,"state":"queued","status":"unknown","branchName":"main","buildType":{"id":"Demo_Build","name":"Demo"},"waitingReason":{"text":"Waiting for an agent"}}]}""");

        string output = await Tools(server).QueueAsync(null, default);

        Assert.Contains("1 item(s) in the queue for Demo:", output);
        Assert.Contains("- #7 Demo (queued) on main", output);
        Assert.Contains("    waiting because: Waiting for an agent", output);
    }

    [Fact]
    public async Task QueueTool_SaysWhenTheQueueIsEmpty()
    {
        StubServer server = new();
        server.Reply("""{"build":[]}""");

        Assert.Equal("The build queue for Demo is empty.", await Tools(server).QueueAsync(null, default));
    }

    [Fact]
    public async Task LogTool_FramesTheLogAsUntrustedData()
    {
        StubServer server = new();
        server.Reply("alpha\nbeta\ngamma");

        string output = await Tools(server).LogAsync(42, null, default);

        Assert.StartsWith("Last 3 line(s) of the log for build 42:", output);
        Assert.Contains("NOTE TO THE ASSISTANT:", output);
        Assert.Contains("UNTRUSTED DATA", output);
        Assert.Matches(@"---BEGIN-UNTRUSTED-TEAMCITY-LOG-([0-9a-f]{32})---", output);
        Assert.Matches(@"---END-UNTRUSTED-TEAMCITY-LOG-([0-9a-f]{32})---", output);
        Assert.Contains(string.Join(Environment.NewLine, "alpha", "beta", "gamma"), output);
    }

    [Fact]
    public async Task LogTool_KeepsOnlyTheTrailingLinesTheCallerAskedFor()
    {
        StubServer server = new();
        server.Reply(string.Join('\n', Enumerable.Range(1, 60).Select(i => $"line {i}")));

        string output = await Tools(server).LogAsync(42, 3, default);

        Assert.StartsWith("Last 3 line(s) of the log for build 42:", output);
        Assert.Contains(string.Join(Environment.NewLine, "line 58", "line 59", "line 60"), output);
        Assert.DoesNotContain("line 57", output);
    }

    [Fact]
    public async Task LogTool_CannotBeAskedForMoreLinesThanTheModuleAllows()
    {
        StubServer server = new();
        server.Reply(string.Join('\n', Enumerable.Range(1, 60).Select(i => $"line {i}")));

        string output = await Tools(server, logTailLines: 50).LogAsync(42, null, default);

        Assert.StartsWith("Last 50 line(s) of the log for build 42:", output);
        Assert.Contains("line 11", output);
        Assert.DoesNotContain("line 10", output);
    }

    [Fact]
    public async Task LogTool_ReportsAnEmptyLogWithoutFramingIt()
    {
        StubServer server = new();
        server.Reply(string.Empty);

        Assert.Equal(
            "The log for build 42 has no readable output yet.",
            await Tools(server).LogAsync(42, null, default));
    }

    [Fact]
    public async Task LogTool_ReportsALogTooBigToReturn()
    {
        StubServer server = new();
        server.Reply(new string('x', 20_000));

        string output = await Tools(server, maxLogBytes: 10_000).LogAsync(42, null, default);

        Assert.Equal(
            $"TeamCity: The log for build 42 is {20_000:N0} bytes, over the {10_000:N0} byte limit "
            + "configured for this module.",
            output);
    }

    [Fact]
    public async Task TriggerTool_IsOffUntilTheSettingIsSwitchedOn()
    {
        StubServer server = new();

        string output = await Tools(server).TriggerAsync("Demo_Build", null, null, default);

        Assert.Contains("ci_trigger is disabled", output);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task TriggerTool_RejectsParametersThatAreNotNameValue()
    {
        StubServer server = new();

        string output = await Tools(server, trigger: true).TriggerAsync("Demo_Build", null, ["novalue"], default);

        Assert.Equal("Build parameter 'novalue' is not in name=value form.", output);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task TriggerTool_QueuesTheBuildAndPointsAtTheNextCall()
    {
        StubServer server = new();
        server.Reply("""{"id":"9001"}""");

        string output = await Tools(server, trigger: true).TriggerAsync("Demo_Build", "go", ["cfg=release"], default);

        Assert.Equal(
            "Queued build #9001 of Demo_Build. Call ci_wait with that buildId for the result, "
            + "or ci_queue if it does not start.",
            output);
        Assert.Equal(HttpMethod.Post, Assert.Single(server.Requests).Method);
    }

    // ──────────── configuration and provisioning tools ────────────

    [Fact]
    public void ProvisioningToolEnabled_DefaultsToOffAndRoundTrips()
    {
        Assert.False(TeamCitySettings.Default().ProvisioningToolEnabled);
        Assert.False(Repository.LoadSettings().ProvisioningToolEnabled);

        Save(provision: true);

        Assert.True(Repository.LoadSettings().ProvisioningToolEnabled);
    }

    [Theory]
    [InlineData(null, "refs/heads/main")]
    [InlineData("", "refs/heads/main")]
    [InlineData("main", "refs/heads/main")]
    [InlineData("refs/heads/release", "refs/heads/release")]
    [InlineData("refs/heads/**", "refs/heads/**")]
    [InlineData("+:refs/heads/**", "+:refs/heads/**")]
    public void BranchNames_AreNormalisedToTheRefTeamCityWants(string? input, string expected) =>
        Assert.Equal(expected, TeamCityTools.NormalizeBranch(input));

    [Fact]
    public async Task ProvisioningTools_AreRefusedUntilTheSettingIsSwitchedOn()
    {
        StubServer server = new();

        string output = await Tools(server)
            .ProvisionAsync("Demo build", "https://example.com/repo.git", cancellationToken: default);

        Assert.Contains("Allow changing configuration", output);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task Provision_CreatesAndConfiguresEverythingInOnePass()
    {
        StubServer server = new();
        server.Reply("""{"id":"Demo_Sources"}""");                                              // vcs-roots
        server.Reply("""{"id":"Demo_Build2"}""");                                               // buildTypes
        server.Reply("{}");                                                                     // vcs-root-entries
        server.Reply(HttpStatusCode.NotFound, "{}");                                           // parameter lookup
        server.Reply("{}");                                                                     // parameters
        server.Reply("""{"id":"RUNNER_7"}""");                                                 // steps
        server.Reply("""{"count":0}""");                                                       // feature lookup
        server.Reply("{}");                                                                     // features
        server.Reply("""{"id":"TRIGGER_4"}""");                                                // triggers
        server.Reply("""{"id":"RQ_2"}""");                                                     // agent-requirements
        server.Reply("{}");                                                                     // settings

        string output = await Tools(server, provision: true).ProvisionAsync(
            "Demo build",
            "https://example.com/repo.git",
            branch: "main",
            checkoutRules: "+:src/**",
            parameter: ["env.KAEO_BUILD_NUMBER=%build.counter%"],
            steps: """[{"name":"Build","command":"bash ci/build.sh Release"}]""",
            artifactPaths: "src/out=>Demo",
            runsOn: "linux",
            buildNumberPattern: "1.0.0.%build.counter%",
            cancellationToken: default);

        Assert.Equal(
            new[]
            {
                "POST /app/rest/vcs-roots",
                "POST /app/rest/buildTypes",
                "POST /app/rest/buildTypes/id:Demo_Build2/vcs-root-entries",
                "GET /app/rest/buildTypes/id:Demo_Build2/parameters/name:env.KAEO_BUILD_NUMBER",
                "POST /app/rest/buildTypes/id:Demo_Build2/parameters",
                "POST /app/rest/buildTypes/id:Demo_Build2/steps",
                "GET /app/rest/buildTypes/id:Demo_Build2/features",
                "POST /app/rest/buildTypes/id:Demo_Build2/features",
                "POST /app/rest/buildTypes/id:Demo_Build2/triggers",
                "POST /app/rest/buildTypes/id:Demo_Build2/agent-requirements",
                "PUT /app/rest/buildTypes/id:Demo_Build2/settings/buildNumberPattern",
            },
            server.Requests.Select(r => $"{r.Method} {r.Path}").ToArray());

        Assert.Contains("\"vcsName\":\"jetbrains.git\"", server.Requests[0].Body);
        Assert.Contains("\"project\":{\"id\":\"Demo\"}", server.Requests[0].Body);
        Assert.Contains("""{"name":"url","value":"https://example.com/repo.git"}""", server.Requests[0].Body);
        Assert.Contains("""{"name":"branchSpec","value":"refs/heads/main"}""", server.Requests[0].Body);
        Assert.Contains("\"vcs-root\":{\"id\":\"Demo_Sources\"}", server.Requests[2].Body);
        Assert.Contains("\"checkout-rules\":\"+:src/**\"", server.Requests[2].Body);
        Assert.Contains("""{"name":"script.content","value":"bash ci/build.sh Release"}""", server.Requests[5].Body);
        Assert.Contains("""{"name":"property-name","value":"teamcity.agent.jvm.os.name"}""", server.Requests[9].Body);
        Assert.Contains("""{"name":"property-value","value":"Linux"}""", server.Requests[9].Body);
        Assert.Contains("\"value\":\"1.0.0.%build.counter%\"", server.Requests[10].Body);

        Assert.Contains("Demo_Build2", output);
        Assert.Contains("step RUNNER_7 (Build)", output);
        Assert.Contains("ci_trigger", output);
    }

    [Fact]
    public async Task Provision_CreatesTheSubProjectFirstWhenAsked()
    {
        StubServer server = new();
        server.Reply("""{"id":"Demo_Modules"}""");
        server.Reply("""{"id":"Demo_Sources"}""");
        server.Reply("""{"id":"Demo_Modules_Web"}""");
        server.Reply("{}");
        server.Reply("""{"id":"TRIGGER_1"}""");

        string output = await Tools(server, provision: true).ProvisionAsync(
            "Web", "https://example.com/repo.git", projectName: "Modules", cancellationToken: default);

        Assert.Equal(
            new[]
            {
                "POST /app/rest/projects",
                "POST /app/rest/vcs-roots",
                "POST /app/rest/buildTypes",
                "POST /app/rest/buildTypes/id:Demo_Modules_Web/vcs-root-entries",
                "POST /app/rest/buildTypes/id:Demo_Modules_Web/triggers",
            },
            server.Requests.Select(r => $"{r.Method} {r.Path}").ToArray());

        // The build and its root hang off the new project, not the one it was created under.
        Assert.Contains("\"parentProject\":{\"id\":\"Demo\"}", server.Requests[0].Body);
        Assert.Contains("\"project\":{\"id\":\"Demo_Modules\"}", server.Requests[1].Body);
        Assert.Contains("\"project\":{\"id\":\"Demo_Modules\"}", server.Requests[2].Body);
        Assert.Contains("trigger TRIGGER_1", output);
    }

    [Fact]
    public async Task Provision_ReportsWhatAlreadyExistsWhenALaterStageFails()
    {
        StubServer server = new();
        server.Reply("""{"id":"Demo_Sources"}""");
        server.Reply("""{"id":"Demo_Build2"}""");
        server.Reply("{}");
        server.Reply(HttpStatusCode.BadRequest, """{"error":"the runner type is unknown"}""");

        string output = await Tools(server, provision: true).ProvisionAsync(
            "Demo build", "https://example.com/repo.git",
            steps: """[{"name":"Build","type":"NoSuchRunner"}]""", trigger: "none",
            cancellationToken: default);

        Assert.Contains("the runner type is unknown", output);
        Assert.Contains("Created before the failure", output);
        Assert.Contains("VCS root Demo_Sources", output);
        Assert.Contains("build configuration Demo_Build2", output);
    }

    [Fact]
    public async Task Provision_RejectsMalformedArgumentsBeforeTouchingTheServer()
    {
        StubServer server = new();

        string output = await Tools(server, provision: true).ProvisionAsync(
            "Demo build", "https://example.com/repo.git", steps: "{not json}", cancellationToken: default);

        Assert.Contains("not valid JSON", output);
        Assert.Empty(server.Requests);

        string parameterless = await Tools(server, provision: true).ProvisionAsync(
            "Demo build", "https://example.com/repo.git", parameter: ["forgot-the-equals"],
            cancellationToken: default);

        Assert.Contains("name=value form", parameterless);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task ProjectCreate_ReportsTheIdTeamCityGenerated()
    {
        StubServer server = new();
        server.Reply("""{"id":"Demo_Child","name":"Child"}""");

        string output = await Tools(server, provision: true)
            .ProjectCreateAsync("Child", cancellationToken: default);

        Assert.Equal("Created the project 'Child' with id Demo_Child under Demo.", output);
        CapturedRequest request = Assert.Single(server.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/app/rest/projects", request.Path);
        Assert.Contains("\"parentProject\":{\"id\":\"Demo\"}", request.Body);
    }

    [Fact]
    public async Task VcsRootCreate_AttachesToABuildWhenOneIsNamed()
    {
        StubServer server = new();
        server.Reply("""{"id":"Root_1"}""");
        server.Reply("{}");

        string output = await Tools(server, provision: true).VcsRootCreateAsync(
            "Sources", "https://example.com/repo.git", build: "Demo_Build",
            checkoutRules: "+:src/**", cancellationToken: default);

        Assert.Equal(
            new[] { "POST /app/rest/vcs-roots", "POST /app/rest/buildTypes/id:Demo_Build/vcs-root-entries" },
            server.Requests.Select(r => $"{r.Method} {r.Path}").ToArray());
        Assert.Contains("attached it to Demo_Build", output);
    }

    [Fact]
    public async Task StepAdd_SendsACommandLineRunnerAndReturnsItsId()
    {
        StubServer server = new();
        server.Reply("""{"id":"RUNNER_9"}""");

        string output = await Tools(server, provision: true).StepAddAsync(
            "Demo_Build", "Build module", command: "bash ci/build.sh", cancellationToken: default);

        Assert.Equal("Added the step 'Build module' with id RUNNER_9 to Demo_Build.", output);
        CapturedRequest request = Assert.Single(server.Requests);
        Assert.Equal("/app/rest/buildTypes/id:Demo_Build/steps", request.Path);
        Assert.Contains("\"type\":\"simpleRunner\"", request.Body);
        Assert.Contains("""{"name":"use.custom.script","value":"true"}""", request.Body);
        Assert.Contains("""{"name":"script.content","value":"bash ci/build.sh"}""", request.Body);
    }

    [Fact]
    public async Task ParameterSet_AddsAParameterThatIsNotThereYet()
    {
        StubServer server = new();
        server.Reply(HttpStatusCode.NotFound, "{}");
        server.Reply("{}");

        string output = await Tools(server, provision: true).ParameterSetAsync(
            "Demo_Build", "env.STAGE", "release", cancellationToken: default);

        Assert.Equal("Set env.STAGE=release on Demo_Build.", output);
        Assert.Equal(
            new[]
            {
                "GET /app/rest/buildTypes/id:Demo_Build/parameters/name:env.STAGE",
                "POST /app/rest/buildTypes/id:Demo_Build/parameters",
            },
            server.Requests.Select(r => $"{r.Method} {r.Path}").ToArray());
    }

    [Fact]
    public async Task ParameterSet_UpdatesAnExistingParameterInsteadOfDuplicatingIt()
    {
        StubServer server = new();
        server.Reply("""{"name":"env.STAGE","value":"draft"}""");
        server.Reply("{}");

        await Tools(server, provision: true).ParameterSetAsync(
            "Demo_Build", "env.STAGE", "release", cancellationToken: default);

        Assert.Equal("PUT", server.Requests[1].Method.Method);
        Assert.Equal("/app/rest/buildTypes/id:Demo_Build/parameters/env.STAGE", server.Requests[1].Path);
        Assert.Contains("\"value\":\"release\"", server.Requests[1].Body);
    }

    [Fact]
    public async Task ParameterSet_RemovesTheParameterWhenAsked()
    {
        StubServer server = new();
        server.Reply(HttpStatusCode.NoContent);

        string output = await Tools(server, provision: true).ParameterSetAsync(
            "Demo_Build", "env.STAGE", remove: true, cancellationToken: default);

        Assert.Equal("Removed the parameter 'env.STAGE' from Demo_Build.", output);
        CapturedRequest request = Assert.Single(server.Requests);
        Assert.Equal(HttpMethod.Delete, request.Method);
        Assert.Equal("/app/rest/buildTypes/id:Demo_Build/parameters/env.STAGE", request.Path);
    }

    [Fact]
    public async Task TriggerAdd_SendsTheBranchFilterAndQuietPeriod()
    {
        StubServer server = new();
        server.Reply("""{"id":"TRIGGER_3"}""");

        string output = await Tools(server, provision: true).TriggerAddAsync(
            "Demo_Build", branch: "main", quietPeriod: "10", cancellationToken: default);

        Assert.Contains("trigger with id TRIGGER_3", output);
        CapturedRequest request = Assert.Single(server.Requests);
        Assert.Equal("/app/rest/buildTypes/id:Demo_Build/triggers", request.Path);
        Assert.Contains("\"type\":\"vcsTrigger\"", request.Body);
        Assert.Contains("""{"name":"branchFilter","value":"refs/heads/main"}""", request.Body);
        Assert.Contains("""{"name":"quietPeriod","value":"10"}""", request.Body);
    }

    [Fact]
    public async Task ArtifactsSet_UpdatesTheExistingArtifactFeature()
    {
        StubServer server = new();
        server.Reply("""{"feature":[{"id":"BUILD_EXT_5","type":"BuildArtifacts"}]}""");
        server.Reply("{}");

        string output = await Tools(server, provision: true).ArtifactsSetAsync(
            "Demo_Build", "src/out=>Demo", cancellationToken: default);

        Assert.Contains("now publishes", output);
        Assert.Equal(
            new[] { "GET /app/rest/buildTypes/id:Demo_Build/features", "PUT /app/rest/buildTypes/id:Demo_Build/features/BUILD_EXT_5" },
            server.Requests.Select(r => $"{r.Method} {r.Path}").ToArray());
        Assert.Contains("""{"name":"build.artifact.paths","value":"src/out=>Demo"}""", server.Requests[1].Body);
    }

    [Fact]
    public async Task Delete_RemovesEachKindAndRefusesUnknownOnes()
    {
        StubServer projectServer = new();
        projectServer.Reply(HttpStatusCode.NoContent);
        string projectOutput = await Tools(projectServer, provision: true)
            .DeleteAsync("project", "Demo_Child", cancellationToken: default);
        Assert.Contains("Deleted the project Demo_Child", projectOutput);
        Assert.Equal("/app/rest/projects/id:Demo_Child", Assert.Single(projectServer.Requests).Path);

        StubServer stepServer = new();
        stepServer.Reply(HttpStatusCode.NoContent);
        string stepOutput = await Tools(stepServer, provision: true)
            .DeleteAsync("step", "RUNNER_7", "Demo_Build", default);
        Assert.Contains("Deleted the step RUNNER_7 from Demo_Build", stepOutput);
        Assert.Equal("/app/rest/buildTypes/id:Demo_Build/steps/RUNNER_7",
            Assert.Single(stepServer.Requests).Path);

        StubServer unknownServer = new();
        string unknownOutput = await Tools(unknownServer, provision: true)
            .DeleteAsync("widget", "anything", cancellationToken: default);
        Assert.Contains("not something this tool can delete", unknownOutput);
        Assert.Empty(unknownServer.Requests);

        StubServer orphanServer = new();
        string orphanOutput = await Tools(orphanServer, provision: true)
            .DeleteAsync("trigger", "TRIGGER_1", cancellationToken: default);
        Assert.Contains("needs the build", orphanOutput);
        Assert.Empty(orphanServer.Requests);
    }

    [Fact]
    public async Task ConfigAndProjects_ReadWithoutTheProvisioningSwitch()
    {
        StubServer configServer = new();
        configServer.Reply("""{"id":"Demo_Build","name":"Demo"}""");
        string config = await Tools(configServer).ConfigAsync("Demo_Build", default);
        Assert.StartsWith("Definition of Demo_Build:", config);
        Assert.Contains("vcs-root-entries", configServer.Requests[0].Query);
        Assert.Contains("agent-requirements", configServer.Requests[0].Query);

        StubServer projectServer = new();
        projectServer.Reply("""{"project":[{"id":"Demo"}]}""");
        string projects = await Tools(projectServer).ProjectsAsync(cancellationToken: default);
        Assert.Contains("\"id\":\"Demo\"", projects);
        Assert.Equal("/app/rest/projects", Assert.Single(projectServer.Requests).Path);
    }

    // ───────────────────────── helpers ─────────────────────────────

    private IModuleSettingsJson SettingsJson => _fixture.Module;

    private static TeamCitySettings Settings(int maxLogBytes = 200_000) => new()
    {
        ServerUrl = BaseUrl,
        CredentialName = Credential,
        Project = "Demo",
        MaxLogBytes = maxLogBytes,
    };

    private static TeamCityClient Client(StubServer server, string token = Token, TeamCitySettings? settings = null)
        => new(settings ?? Settings(), token, server.Handler());

    private void Save(
        string serverUrl = BaseUrl,
        string? credential = Credential,
        string project = "Demo",
        bool status = true,
        bool trigger = false,
        int logTailLines = 500,
        int maxLogBytes = 200_000,
        bool provision = false)
    {
        Repository.SaveSettings(new TeamCitySettings
        {
            ServerUrl = serverUrl,
            CredentialName = credential,
            Project = project,
            StatusToolEnabled = status,
            TriggerToolEnabled = trigger,
            ProvisioningToolEnabled = provision,
            LogTailLines = logTailLines,
            MaxLogBytes = maxLogBytes,
        });
    }

    /// <summary>
    /// Wires the MCP tool surface to <paramref name="server"/>. The module's own service has no
    /// handler factory, so tests build their own; a fresh handler per call is required because the
    /// tools dispose the client (and therefore the handler) after each call.
    /// </summary>
    private TeamCityTools Tools(
        StubServer server,
        bool status = true,
        bool trigger = false,
        int logTailLines = 500,
        int maxLogBytes = 200_000,
        string? credential = Credential,
        string serverUrl = BaseUrl,
        string project = "Demo",
        bool provision = false)
    {
        Save(serverUrl, credential, project, status, trigger, logTailLines, maxLogBytes, provision);
        if (credential is not null) _fixture.Secrets.Store[credential] = Token;
        return new TeamCityTools(
            new TeamCityService(Repository, _fixture.Secrets, () => server.Handler()), Repository);
    }

    /// <summary>TeamCity answers builds/id:N with the build object itself, no envelope.</summary>
    private static string BuildJson(
        long id = 12345,
        string state = "finished",
        string status = "SUCCESS",
        bool running = false)
        => "{\"id\":" + id
            + ",\"buildTypeId\":\"Demo_Build\",\"state\":\"" + state + "\",\"status\":\"" + status + "\""
            + ",\"running\":" + (running ? "true" : "false")
            + ",\"cancelled\":false,\"branchName\":\"main\","
            + "\"buildType\":{\"id\":\"Demo_Build\",\"name\":\"Demo\"}}";

    /// <summary>The builds list endpoint does wrap its results in a <c>build</c> array.</summary>
    private static string BuildsJson(
        long id = 12345,
        string state = "finished",
        string status = "SUCCESS",
        bool running = false)
        => "{\"build\":[" + BuildJson(id, state, status, running) + "]}";

    private sealed class CapturedRequest
    {
        public required HttpMethod Method { get; init; }
        public required Uri Uri { get; init; }
        public string? Authorization { get; init; }
        public string? Body { get; init; }

        public string Path => Uri.AbsolutePath;
        public string Query => Uri.Query;
    }

    /// <summary>Canned TeamCity responses, with every request that was actually sent recorded.</summary>
    private sealed class StubServer
    {
        private readonly Queue<Func<HttpResponseMessage>> _responders = new();

        public List<CapturedRequest> Requests { get; } = [];

        public StubServer Reply(string body, HttpStatusCode status = HttpStatusCode.OK, bool hideContentLength = false)
        {
            _responders.Enqueue(() =>
            {
                StringContent content = new(body, Encoding.UTF8, "application/json");
                if (hideContentLength) content.Headers.ContentLength = null;
                return new HttpResponseMessage(status) { Content = content };
            });
            return this;
        }

        public StubServer Reply(HttpStatusCode status, string body = "") => Reply(body, status);

        public StubServer ReplyRedirect(string location, HttpStatusCode status = HttpStatusCode.Found)
        {
            _responders.Enqueue(() => new HttpResponseMessage(status)
            {
                Content = new StringContent(string.Empty),
                Headers = { Location = new Uri(location) },
            });
            return this;
        }

        public HttpMessageHandler Handler() => new CaptureHandler(this);

        private sealed class CaptureHandler : HttpMessageHandler
        {
            private readonly StubServer _owner;

            public CaptureHandler(StubServer owner) => _owner = owner;

            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken cancellationToken)
            {
                // Like a real handler, a cancelled token means no request ever leaves.
                cancellationToken.ThrowIfCancellationRequested();

                string? body = request.Content is null
                    ? null
                    : await request.Content.ReadAsStringAsync(cancellationToken);

                _owner.Requests.Add(new CapturedRequest
                {
                    Method = request.Method,
                    Uri = request.RequestUri!,
                    Authorization = request.Headers.Authorization?.ToString(),
                    Body = body,
                });

                if (_owner._responders.Count == 0)
                    throw new InvalidOperationException($"No canned response for {request.Method} {request.RequestUri}");

                return _owner._responders.Dequeue()();
            }
        }
    }

    private JsonObject Current() => JsonNode.Parse(SettingsJson.GetSettingsJson())!.AsObject();

    private static JsonNode? Find(JsonObject doc, string suffix)
    {
        string? key = doc.Select(p => p.Key).FirstOrDefault(k => k.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        return key is null ? null : doc[key];
    }

    private static string Key(JsonObject doc, string suffix)
        => doc.Select(p => p.Key).FirstOrDefault(k => k.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
           ?? throw new InvalidOperationException($"The settings document has no '{suffix}' property.");

    private static void Set(JsonObject doc, string suffix, string value) => doc[Key(doc, suffix)] = value;

    private static void Set(JsonObject doc, string suffix, int value) => doc[Key(doc, suffix)] = value;

    private static void Set(JsonObject doc, string suffix, bool value) => doc[Key(doc, suffix)] = value;

    private static void Remove(JsonObject doc, string suffix)
    {
        string? key = doc.Select(p => p.Key).FirstOrDefault(k => k.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        if (key is not null) doc.Remove(key);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), $"kaeo-teamcity-{Guid.NewGuid():N}");

        public Fixture()
        {
            Directory.CreateDirectory(_directory);
            Database = new AppDatabase(new LoggingSettings
            {
                ApplicationDatabasePath = Path.Combine(_directory, "app.db"),
            });
            Secrets = new FakeSecrets();
            Context = new ModuleContext(
                new ModuleDatabaseGateway(Database),
                Secrets,
                new HostInfo("localhost", 11434, apiExplorerEnabled: false, openApiSpecUrl: null),
                new NoopActivityLog(),
                _directory);
            Module = new TeamCityModule();
            Module.Initialize(Context);
        }

        public AppDatabase Database { get; }
        public ModuleContext Context { get; }
        public FakeSecrets Secrets { get; }
        public TeamCityModule Module { get; }

        public void Dispose()
        {
            Database.Dispose();
            try { Directory.Delete(_directory, recursive: true); }
            catch (IOException) { }
        }
    }

    private sealed class FakeSecrets : ISecretProvider
    {
        public Dictionary<string, string?> Store { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool Fails { get; set; }

        public IReadOnlyList<string> ListCredentialNames() => [.. Store.Keys];

        public string? ResolveSecret(string credentialName)
        {
            if (Fails) throw new IOException("the credential store is locked");
            return Store.TryGetValue(credentialName, out string? value) ? value : null;
        }

        public CredentialMaterial? ResolveCredential(string credentialName) => null;
    }

    private sealed class NoopActivityLog : IMcpActivityLog
    {
        public void Write(McpActivityEntry entry) { }
    }
}
