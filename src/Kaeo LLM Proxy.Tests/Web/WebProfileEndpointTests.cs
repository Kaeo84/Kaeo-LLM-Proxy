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
/// Endpoint tests for the Profile API: a signed-in user editing their own name and email, the
/// immutability of the dashboard username and of every access grant, self-service password changes
/// (including the guarantee that the session survives one), and the Self-Service Tokens surface —
/// minting, clamping, renewing and deleting one's own time-limited keys without ever being able to
/// reveal one or touch anyone else's. Mirrors the Kestrel Bundle pattern of
/// <see cref="WebUsersEndpointTests"/>.
/// </summary>
[Collection("AppLogger")]
public sealed class WebProfileEndpointTests
{
    private const string SelfPassword = "self service password";
    private const string NewPassword = "a brand new password";

    [Fact]
    public async Task Profile_ReturnsTheCallersOwnRecord_AlongsideTheirGrants()
    {
        await using Bundle b = await CreateBundleAsync();
        int userId = await CreateUserAsync(b, "Self Person", "self.person", "self@example.com",
            roles: ["readOnly", DashboardRoles.SelfServiceTokens], allowedModels: ["alpha"], mcpAccess: true);

        using HttpClient self = await SignInAsync(b, "self.person");
        using JsonDocument profile = await GetJsonAsync(self, "/api/profile");

        Assert.Equal(userId, profile.RootElement.GetProperty("id").GetInt32());
        Assert.Equal("Self Person", profile.RootElement.GetProperty("name").GetString());
        Assert.Equal("self@example.com", profile.RootElement.GetProperty("email").GetString());
        Assert.Equal("self.person", profile.RootElement.GetProperty("dashboardUsername").GetString());
        Assert.True(profile.RootElement.GetProperty("hasDashboardPassword").GetBoolean());
        Assert.True(profile.RootElement.GetProperty("canManageOwnKeys").GetBoolean());
        Assert.Equal(120, profile.RootElement.GetProperty("maxSelfIssuedKeyDays").GetInt32());
        Assert.Equal("alpha", Assert.Single(profile.RootElement.GetProperty("allowedModels").EnumerateArray()).GetString());

        // Roles are reported as key/label/description triples so the page never needs its own copy.
        List<string?> roleKeys = [.. profile.RootElement.GetProperty("dashboardRoles").EnumerateArray()
            .Select(r => r.GetProperty("key").GetString())];
        Assert.Contains(DashboardRoles.SelfServiceTokens, roleKeys);
        Assert.DoesNotContain(DashboardRoles.Admin, roleKeys);

        // The admin-only secret fields must not be present anywhere in the payload.
        string raw = profile.RootElement.GetRawText();
        Assert.DoesNotContain("dashboardPasswordHash", raw);
        Assert.DoesNotContain("keySecret", raw);
    }

    [Fact]
    public async Task Profile_IsReachableByAnySignedInSession_ButNotAnonymously()
    {
        await using Bundle b = await CreateBundleAsync();
        await CreateUserAsync(b, "Plain Person", "plain.person", "plain@example.com", roles: ["readOnly"]);

        // A read-only account holds no dashboard capability at all, yet the Profile dialog is its own.
        using HttpClient self = await SignInAsync(b, "plain.person");
        using JsonDocument profile = await GetJsonAsync(self, "/api/profile");
        Assert.False(profile.RootElement.GetProperty("canManageOwnKeys").GetBoolean());

        Assert.Equal(HttpStatusCode.Unauthorized, (await b.Anonymous.GetAsync("/api/profile")).StatusCode);
    }

    [Fact]
    public async Task Profile_Update_ChangesNameAndEmail_AndIgnoresEverythingElse()
    {
        await using Bundle b = await CreateBundleAsync();
        int userId = await CreateUserAsync(b, "Self Person", "self.person", "self@example.com",
            roles: ["readOnly"], allowedModels: ["alpha"]);

        using HttpClient self = await SignInAsync(b, "self.person");

        // The payload deliberately carries the fields a user must not own. The write DTO has no
        // properties for them, so they cannot reach the handler at all.
        HttpResponseMessage response = await self.PutAsJsonAsync("/api/profile", new
        {
            name = "  Renamed Person  ",
            email = " new@example.com ",
            dashboardUsername = "someone.else",
            dashboardRole = "admin",
            dashboardRoles = new[] { "admin" },
            allowedModels = new[] { "alpha", "beta" },
            mcpAccess = true,
            isEnabled = false,
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        ProxyUser stored = b.Database.FindProxyUser(userId)!;
        Assert.Equal("Renamed Person", stored.Name);
        Assert.Equal("new@example.com", stored.Email);
        Assert.Equal("self.person", stored.DashboardUsername);
        Assert.Equal("readOnly", stored.DashboardRole);
        Assert.Equal(["alpha"], stored.AllowedModels);
        Assert.False(stored.McpAccess);
        Assert.True(stored.IsEnabled);
    }

    [Theory]
    [InlineData("", "a@b.com", "Name cannot be empty.")]
    [InlineData("Valid Name", "not-an-email", "Email address looks invalid.")]
    public async Task Profile_Update_RejectsInvalidValues(string name, string email, string expectedError)
    {
        await using Bundle b = await CreateBundleAsync();
        int userId = await CreateUserAsync(b, "Self Person", "self.person", "self@example.com", roles: ["readOnly"]);

        using HttpClient self = await SignInAsync(b, "self.person");
        HttpResponseMessage response = await self.PutAsJsonAsync("/api/profile", new { name, email });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(expectedError, await response.Content.ReadAsStringAsync());

        ProxyUser stored = b.Database.FindProxyUser(userId)!;
        Assert.Equal("Self Person", stored.Name);
        Assert.Equal("self@example.com", stored.Email);
    }

    [Fact]
    public async Task PasswordChange_RequiresTheCurrentPassword_AndKeepsTheSessionAlive()
    {
        await using Bundle b = await CreateBundleAsync();
        int userId = await CreateUserAsync(b, "Self Person", "self.person", "self@example.com", roles: ["readOnly"]);

        using HttpClient self = await SignInAsync(b, "self.person");

        HttpResponseMessage wrongCurrent = await self.PutAsJsonAsync("/api/profile/password", new
        {
            currentPassword = "not the password",
            newPassword = NewPassword,
            confirmPassword = NewPassword,
        });
        Assert.Equal(HttpStatusCode.BadRequest, wrongCurrent.StatusCode);
        Assert.Contains("not your current password", await wrongCurrent.Content.ReadAsStringAsync());

        HttpResponseMessage changed = await self.PutAsJsonAsync("/api/profile/password", new
        {
            currentPassword = SelfPassword,
            newPassword = NewPassword,
            confirmPassword = NewPassword,
        });
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);

        // The cookie carries the old password hash as a session-invalidation token, so without a
        // re-issued cookie this very request would have been the user's last.
        Assert.Equal(HttpStatusCode.OK, (await self.GetAsync("/api/profile")).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await b.Anonymous.PostAsJsonAsync("/api/auth/login", new { username = "self.person", password = SelfPassword })).StatusCode);
        HttpResponseMessage relogin = await b.Anonymous.PostAsJsonAsync("/api/auth/login",
            new { username = "self.person", password = NewPassword });
        Assert.Equal(HttpStatusCode.OK, relogin.StatusCode);

        // The name is untouched: a password change is not a profile write.
        Assert.Equal("Self Person", b.Database.FindProxyUser(userId)!.Name);
    }

    [Fact]
    public async Task PasswordChange_RejectsMismatchedWeakAndRepeatedPasswords()
    {
        await using Bundle b = await CreateBundleAsync();
        await CreateUserAsync(b, "Self Person", "self.person", "self@example.com", roles: ["readOnly"]);
        using HttpClient self = await SignInAsync(b, "self.person");

        HttpResponseMessage mismatch = await self.PutAsJsonAsync("/api/profile/password", new
        {
            currentPassword = SelfPassword,
            newPassword = NewPassword,
            confirmPassword = "a different new password",
        });
        Assert.Equal(HttpStatusCode.BadRequest, mismatch.StatusCode);
        Assert.Contains("do not match", await mismatch.Content.ReadAsStringAsync());

        HttpResponseMessage tooShort = await self.PutAsJsonAsync("/api/profile/password", new
        {
            currentPassword = SelfPassword,
            newPassword = "short",
            confirmPassword = "short",
        });
        Assert.Equal(HttpStatusCode.BadRequest, tooShort.StatusCode);
        Assert.Contains("between 12 and 1024", await tooShort.Content.ReadAsStringAsync());

        HttpResponseMessage sameAsCurrent = await self.PutAsJsonAsync("/api/profile/password", new
        {
            currentPassword = SelfPassword,
            newPassword = SelfPassword,
            confirmPassword = SelfPassword,
        });
        Assert.Equal(HttpStatusCode.BadRequest, sameAsCurrent.StatusCode);
        Assert.Contains("different from the current", await sameAsCurrent.Content.ReadAsStringAsync());

        // None of the rejections changed the credential.
        Assert.Equal(HttpStatusCode.OK, (await self.GetAsync("/api/profile")).StatusCode);
    }

    [Fact]
    public async Task OwnKeys_RequireTheSelfServiceTokensRole()
    {
        await using Bundle b = await CreateBundleAsync();
        await CreateUserAsync(b, "Plain Person", "plain.person", "plain@example.com", roles: ["readOnly"]);
        using HttpClient self = await SignInAsync(b, "plain.person");

        Assert.Equal(HttpStatusCode.Forbidden,
            (await self.PostAsJsonAsync("/api/profile/keys", new { label = "laptop" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await self.GetAsync("/api/profile/keys")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await self.PostAsJsonAsync("/api/profile/keys/1/renew", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await self.DeleteAsync("/api/profile/keys/1")).StatusCode);
    }

    [Fact]
    public async Task OwnKeys_MintForTheCallerOnly_AndNeverExposeTheStoredSecret()
    {
        await using Bundle b = await CreateBundleAsync();
        int userId = await CreateUserAsync(b, "Self Person", "self.person", "self@example.com",
            roles: [DashboardRoles.SelfServiceTokens]);
        using HttpClient self = await SignInAsync(b, "self.person");

        HttpResponseMessage created = await self.PostAsJsonAsync("/api/profile/keys", new { label = " laptop " });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        string plainText;
        using (JsonDocument doc = JsonDocument.Parse(await created.Content.ReadAsStringAsync()))
        {
            plainText = doc.RootElement.GetProperty("plainText").GetString()!;
            Assert.StartsWith("kaeo-", plainText);
            JsonElement key = doc.RootElement.GetProperty("key");
            Assert.Equal(userId, key.GetProperty("userId").GetInt32());
            Assert.Equal("laptop", key.GetProperty("label").GetString());
            Assert.False(key.GetProperty("isExpired").GetBoolean());
            Assert.Equal(120, key.GetProperty("daysRemaining").GetInt32());
            // The plaintext arrives exactly once; the metadata view carries no secret material.
            Assert.DoesNotContain("keySecret", key.GetRawText());
            Assert.DoesNotContain("keyHash", key.GetRawText());
        }

        // The minted key authenticates against the proxy.
        Assert.NotNull(b.Controller.Access.Authenticate(plainText));

        using JsonDocument list = await GetJsonAsync(self, "/api/profile/keys");
        JsonElement row = Assert.Single(list.RootElement.EnumerateArray());
        Assert.Equal("laptop", row.GetProperty("label").GetString());
        Assert.DoesNotContain(plainText, row.GetRawText());
    }

    [Fact]
    public async Task OwnKeys_AreClampedToTheConfiguredMaximum()
    {
        await using Bundle b = await CreateBundleAsync();
        HttpResponseMessage put = await b.Client.PutAsJsonAsync("/api/settings",
            new { proxySecurity = new { maxSelfIssuedKeyDays = 7 } });
        put.EnsureSuccessStatusCode();

        await CreateUserAsync(b, "Self Person", "self.person", "self@example.com",
            roles: [DashboardRoles.SelfServiceTokens]);
        using HttpClient self = await SignInAsync(b, "self.person");

        using JsonDocument profile = await GetJsonAsync(self, "/api/profile");
        Assert.Equal(7, profile.RootElement.GetProperty("maxSelfIssuedKeyDays").GetInt32());

        // Asking for more than the ceiling is clamped rather than refused, so the GUI never has to
        // guess the limit; asking for nothing lands on the ceiling too.
        foreach (int? requested in new int?[] { 3650, null })
        {
            HttpResponseMessage created = await self.PostAsJsonAsync("/api/profile/keys",
                new { label = "clamped", days = requested });
            created.EnsureSuccessStatusCode();
            using JsonDocument doc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
            JsonElement key = doc.RootElement.GetProperty("key");
            Assert.Equal(7, key.GetProperty("daysRemaining").GetInt32());
            DateTime expires = key.GetProperty("expiresUtc").GetDateTime();
            Assert.InRange(expires, DateTime.UtcNow.AddDays(6), DateTime.UtcNow.AddDays(8));
        }
    }

    [Fact]
    public async Task OwnKeys_RenewIssuesNewMaterial_AndRevokesTheOldKey()
    {
        await using Bundle b = await CreateBundleAsync();
        await CreateUserAsync(b, "Self Person", "self.person", "self@example.com",
            roles: [DashboardRoles.SelfServiceTokens]);
        using HttpClient self = await SignInAsync(b, "self.person");

        HttpResponseMessage created = await self.PostAsJsonAsync("/api/profile/keys", new { label = "laptop" });
        created.EnsureSuccessStatusCode();
        using JsonDocument createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        int keyId = createdDoc.RootElement.GetProperty("key").GetProperty("id").GetInt32();
        string original = createdDoc.RootElement.GetProperty("plainText").GetString()!;

        HttpResponseMessage renewed = await self.PostAsJsonAsync($"/api/profile/keys/{keyId}/renew", new { });
        Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);
        using JsonDocument renewedDoc = JsonDocument.Parse(await renewed.Content.ReadAsStringAsync());
        string replacement = renewedDoc.RootElement.GetProperty("plainText").GetString()!;

        Assert.NotEqual(original, replacement);
        Assert.Equal(keyId, renewedDoc.RootElement.GetProperty("key").GetProperty("id").GetInt32());
        Assert.True(b.Controller.Access.Authenticate(replacement) is not null);
        b.Controller.Access.InvalidateCache();
        Assert.Null(b.Controller.Access.Authenticate(original));

        // Renewal is in place: the user still holds exactly one key, and it is not expired.
        using JsonDocument list = await GetJsonAsync(self, "/api/profile/keys");
        JsonElement row = Assert.Single(list.RootElement.EnumerateArray());
        Assert.Equal(keyId, row.GetProperty("id").GetInt32());
        Assert.False(row.GetProperty("isExpired").GetBoolean());
    }

    [Fact]
    public async Task OwnKeys_CannotTouchAnotherUsersKey()
    {
        await using Bundle b = await CreateBundleAsync();
        int otherId = await CreateUserAsync(b, "Other Person", "other.person", "other@example.com", roles: ["readOnly"]);
        await CreateUserAsync(b, "Self Person", "self.person", "self@example.com",
            roles: [DashboardRoles.SelfServiceTokens]);

        // An administrator mints a key for the other user; the self-service user must not reach it.
        HttpResponseMessage adminKey = await b.Client.PostAsJsonAsync($"/api/users/{otherId}/keys", new { label = "theirs" });
        adminKey.EnsureSuccessStatusCode();
        using JsonDocument adminDoc = JsonDocument.Parse(await adminKey.Content.ReadAsStringAsync());
        int foreignKeyId = adminDoc.RootElement.GetProperty("key").GetProperty("id").GetInt32();

        using HttpClient self = await SignInAsync(b, "self.person");

        Assert.Equal(HttpStatusCode.NotFound,
            (await self.PostAsJsonAsync($"/api/profile/keys/{foreignKeyId}/renew", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await self.DeleteAsync($"/api/profile/keys/{foreignKeyId}")).StatusCode);

        // The other user's key is untouched and still authenticates.
        string plaintext = adminDoc.RootElement.GetProperty("plainText").GetString()!;
        b.Controller.Access.InvalidateCache();
        Assert.NotNull(b.Controller.Access.Authenticate(plaintext));

        using JsonDocument list = await GetJsonAsync(self, "/api/profile/keys");
        Assert.Empty(list.RootElement.EnumerateArray());
    }

    [Fact]
    public async Task OwnKeys_DeleteRemovesOnlyTheCallersOwnKey()
    {
        await using Bundle b = await CreateBundleAsync();
        await CreateUserAsync(b, "Self Person", "self.person", "self@example.com",
            roles: [DashboardRoles.SelfServiceTokens]);
        using HttpClient self = await SignInAsync(b, "self.person");

        HttpResponseMessage created = await self.PostAsJsonAsync("/api/profile/keys", new { label = "laptop" });
        created.EnsureSuccessStatusCode();
        using JsonDocument doc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        int keyId = doc.RootElement.GetProperty("key").GetProperty("id").GetInt32();
        string plainText = doc.RootElement.GetProperty("plainText").GetString()!;

        HttpResponseMessage deleted = await self.DeleteAsync($"/api/profile/keys/{keyId}");
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        b.Controller.Access.InvalidateCache();
        Assert.Null(b.Controller.Access.Authenticate(plainText));
        Assert.Equal(HttpStatusCode.NotFound, (await self.DeleteAsync($"/api/profile/keys/{keyId}")).StatusCode);
    }

    [Fact]
    public async Task Profile_HasNoRevealRoute_RevealStaysAnAdminAction()
    {
        await using Bundle b = await CreateBundleAsync();
        await CreateUserAsync(b, "Self Person", "self.person", "self@example.com",
            roles: [DashboardRoles.SelfServiceTokens]);
        using HttpClient self = await SignInAsync(b, "self.person");

        HttpResponseMessage created = await self.PostAsJsonAsync("/api/profile/keys", new { label = "laptop" });
        created.EnsureSuccessStatusCode();
        using JsonDocument doc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        int keyId = doc.RootElement.GetProperty("key").GetProperty("id").GetInt32();

        // There is no self-service reveal at all: the route does not exist, so it cannot be
        // reached by guessing a path.
        Assert.Equal(HttpStatusCode.NotFound, (await self.GetAsync($"/api/profile/keys/{keyId}/reveal"))
            .StatusCode);

        // The admin reveal lives under /api/keys and stays behind ManageUsers.
        Assert.Equal(HttpStatusCode.Forbidden, (await self.GetAsync($"/api/keys/{keyId}/reveal")).StatusCode);
        using JsonDocument adminReveal = await GetJsonAsync(b.Client, $"/api/keys/{keyId}/reveal");
        Assert.Equal(doc.RootElement.GetProperty("plainText").GetString(),
            adminReveal.RootElement.GetProperty("plainText").GetString());
    }

    [Fact]
    public async Task AdminKeys_HonourAnExplicitLifetime_AndRegenerateKeepsIt()
    {
        await using Bundle b = await CreateBundleAsync();
        int userId = await CreateUserAsync(b, "Service", "service", "service@example.com", roles: ["readOnly"]);

        HttpResponseMessage noExpiry = await b.Client.PostAsJsonAsync($"/api/users/{userId}/keys", new { label = "forever" });
        noExpiry.EnsureSuccessStatusCode();
        using (JsonDocument doc = JsonDocument.Parse(await noExpiry.Content.ReadAsStringAsync()))
            Assert.False(doc.RootElement.GetProperty("key").TryGetProperty("expiresUtc", out JsonElement e)
                && e.ValueKind != JsonValueKind.Null);

        HttpResponseMessage limited = await b.Client.PostAsJsonAsync($"/api/users/{userId}/keys",
            new { label = "quarter", days = 90 });
        limited.EnsureSuccessStatusCode();
        int keyId;
        DateTime expires;
        using (JsonDocument doc = JsonDocument.Parse(await limited.Content.ReadAsStringAsync()))
        {
            JsonElement key = doc.RootElement.GetProperty("key");
            keyId = key.GetProperty("id").GetInt32();
            expires = key.GetProperty("expiresUtc").GetDateTime();
            Assert.False(key.GetProperty("isExpired").GetBoolean());
        }

        // Administrators are not bound by the self-service ceiling (still the 120-day default here).
        Assert.InRange(expires, DateTime.UtcNow.AddDays(89), DateTime.UtcNow.AddDays(91));

        HttpResponseMessage regenerated = await b.Client.PostAsJsonAsync($"/api/keys/{keyId}/regenerate", new { });
        regenerated.EnsureSuccessStatusCode();
        using JsonDocument regenDoc = JsonDocument.Parse(await regenerated.Content.ReadAsStringAsync());
        Assert.Equal(expires.ToUniversalTime().ToString("O"),
            regenDoc.RootElement.GetProperty("key").GetProperty("expiresUtc").GetDateTime().ToString("O"));
    }

    [Fact]
    public async Task Settings_KeyLifetimeAndRetention_RoundTripAndAreValidated()
    {
        await using Bundle b = await CreateBundleAsync();

        using (JsonDocument before = await GetJsonAsync(b.Client, "/api/settings"))
        {
            JsonElement beforeSecurity = before.RootElement.GetProperty("proxySecurity");
            Assert.Equal(120, beforeSecurity.GetProperty("maxSelfIssuedKeyDays").GetInt32());
            Assert.Equal(30, beforeSecurity.GetProperty("unusedKeyRetentionDays").GetInt32());
        }

        HttpResponseMessage put = await b.Client.PutAsJsonAsync("/api/settings",
            new { proxySecurity = new { maxSelfIssuedKeyDays = 45, unusedKeyRetentionDays = 0 } });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        using JsonDocument after = await GetJsonAsync(b.Client, "/api/settings");
        JsonElement afterSecurity = after.RootElement.GetProperty("proxySecurity");
        Assert.Equal(45, afterSecurity.GetProperty("maxSelfIssuedKeyDays").GetInt32());
        Assert.Equal(0, afterSecurity.GetProperty("unusedKeyRetentionDays").GetInt32());
        Assert.Equal(45, b.Controller.Settings.ProxySecurity.MaxSelfIssuedKeyDays);
        Assert.Equal(0, b.Controller.Settings.ProxySecurity.UnusedKeyRetentionDays);

        HttpResponseMessage tooLong = await b.Client.PutAsJsonAsync("/api/settings",
            new { proxySecurity = new { maxSelfIssuedKeyDays = 0 } });
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Contains("MaxSelfIssuedKeyDays", await tooLong.Content.ReadAsStringAsync());

        HttpResponseMessage negative = await b.Client.PutAsJsonAsync("/api/settings",
            new { proxySecurity = new { unusedKeyRetentionDays = -1 } });
        Assert.Equal(HttpStatusCode.BadRequest, negative.StatusCode);
        Assert.Contains("UnusedKeyRetentionDays", await negative.Content.ReadAsStringAsync());
    }

    // ── Harness ───────────────────────────────────────────────────────────

    private static async Task<int> CreateUserAsync(
        Bundle b, string name, string username, string email, string[] roles,
        string[]? allowedModels = null, bool mcpAccess = false)
    {
        HttpResponseMessage response = await b.Client.PostAsJsonAsync("/api/users", new
        {
            name,
            email,
            dashboardLoginEnabled = true,
            dashboardUsername = username,
            dashboardPassword = SelfPassword,
            dashboardRoles = roles,
            allowedModels = allowedModels ?? Array.Empty<string>(),
            mcpAccess,
        });
        response.EnsureSuccessStatusCode();
        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("id").GetInt32();
    }

    private static async Task<HttpClient> SignInAsync(Bundle b, string username)
    {
        HttpClient client = DashboardTestSession.CreateClient(b.Host.Url!, useCookies: true);
        HttpResponseMessage login = await client.PostAsJsonAsync("/api/auth/login",
            new { username, password = SelfPassword });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        return client;
    }

    private static async Task<JsonDocument> GetJsonAsync(HttpClient client, string path)
    {
        HttpResponseMessage response = await client.GetAsync(path);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private static async Task<Bundle> CreateBundleAsync()
    {
        // One directory per bundle: the API-key protection key file lives beside the database, so
        // isolating the database keeps this bundle's recoverable keys away from every other test.
        string dbDirectory = Path.Combine(Path.GetTempPath(), $"kaeo-profile-{Guid.NewGuid():N}");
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
            Settings = settings,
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
        public required AppSettings Settings { get; init; }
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
