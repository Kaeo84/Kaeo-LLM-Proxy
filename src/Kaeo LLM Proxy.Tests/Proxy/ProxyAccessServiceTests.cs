using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Infrastructure;
using Kaeo.LlmProxy.Services;
using Xunit;

namespace Kaeo.LlmProxy.Tests;

/// <summary>
/// Unit tests for proxy access security: user/key persistence in AppDatabase, key generation
/// and hashing, authentication (valid / unknown / disabled-user / deleted-key), and the per-key
/// model allow-list semantics.
/// </summary>
[Collection("AppLogger")]
public sealed class ProxyAccessServiceTests : IDisposable
{
    private readonly string _dbPath;
    private readonly AppDatabase _database;
    private readonly ProxyAccessService _access;

    public ProxyAccessServiceTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"kaeo-access-{Guid.NewGuid():N}.db");
        LoggingSettings logging = new() { ApplicationDatabasePath = _dbPath };
        _database = new AppDatabase(logging);
        _access = new ProxyAccessService(_database);
    }

    public void Dispose()
    {
        _database.Dispose();
        foreach (string path in new[] { _dbPath, _dbPath + "-shm", _dbPath + "-wal" })
        {
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private ProxyUser CreateUser(string name = "Alice", string email = "alice@example.com", bool enabled = true, string role = "readOnly")
    {
        ProxyUser user = new() { Name = name, Email = email, CreatedUtc = DateTime.UtcNow, IsEnabled = enabled, DashboardRole = role };
        _database.InsertProxyUser(user);
        return user;
    }

    private (ProxyApiKey Key, string PlainText) CreateKey(int userId)
    {
        (string plainText, string hash, string prefix) = ProxyAccessService.GenerateKey();
        ProxyApiKey key = new()
        {
            UserId = userId,
            Label = "test",
            KeyHash = hash,
            KeyPrefix = prefix,
            CreatedUtc = DateTime.UtcNow,
        };
        _database.InsertProxyApiKey(key);
        _access.InvalidateCache();
        return (key, plainText);
    }

    private ProxyApiKey? FindKey(int id) => _database.LoadProxyApiKeys().FirstOrDefault(k => k.Id == id);

    // Mints a key with a back-dated creation time and/or an explicit lifetime, which is what the
    // self-service tokens feature writes and what the authenticator and sweeper have to honour.
    private (ProxyApiKey Key, string PlainText) CreateKeyCreatedOn(
        int userId, DateTime createdUtc, DateTime? expiresUtc = null)
    {
        (string plainText, string hash, string prefix) = ProxyAccessService.GenerateKey();
        ProxyApiKey key = new()
        {
            UserId = userId,
            Label = "scoped",
            KeyHash = hash,
            KeyPrefix = prefix,
            CreatedUtc = createdUtc,
            ExpiresUtc = expiresUtc,
        };
        _database.InsertProxyApiKey(key);
        _access.InvalidateCache();
        return (key, plainText);
    }

    private (ProxyApiKey Key, string PlainText) CreateKeyWithExpiry(int userId, DateTime? expiresUtc) =>
        CreateKeyCreatedOn(userId, DateTime.UtcNow, expiresUtc);

    // Model and MCP grants live on the user now; every key that user holds inherits them.
    private ProxyUser GrantToUser(ProxyUser user, List<string>? allowedModels = null, bool mcpAccess = false)
    {
        user.AllowedModels = allowedModels ?? [];
        user.McpAccess = mcpAccess;
        _database.UpdateProxyUser(user);
        _access.InvalidateCache();
        return user;
    }

    [Fact]
    public void GenerateKey_HasKaeoPrefix_AndHashMatches()
    {
        (string plainText, string hash, string prefix) = ProxyAccessService.GenerateKey();

        Assert.StartsWith("kaeo-", plainText);
        Assert.Equal(5 + 48, plainText.Length);
        Assert.Matches("^kaeo-[0-9a-f]{48}$", plainText);
        Assert.Equal(ProxyAccessService.HashKey(plainText), hash);
        Assert.Equal(64, hash.Length);
        Assert.Equal(plainText[..13], prefix);
    }

    [Fact]
    public void GenerateKey_ProducesUniqueKeys()
    {
        var keys = Enumerable.Range(0, 32).Select(_ => ProxyAccessService.GenerateKey().PlainText).ToList();
        Assert.Equal(keys.Count, keys.Distinct().Count());
    }

    [Fact]
    public void UserCrud_RoundTrips_AndDeleteCascadesKeys()
    {
        ProxyUser user = CreateUser();
        Assert.True(user.Id > 0);
        (ProxyApiKey key, _) = CreateKey(user.Id);

        ProxyUser loaded = Assert.Single(_database.LoadProxyUsers());
        Assert.Equal("Alice", loaded.Name);
        Assert.Equal("alice@example.com", loaded.Email);
        Assert.True(loaded.IsEnabled);

        loaded.Name = "Alicia";
        loaded.IsEnabled = false;
        _database.UpdateProxyUser(loaded);
        ProxyUser updated = _database.FindProxyUser(user.Id)!;
        Assert.Equal("Alicia", updated.Name);
        Assert.False(updated.IsEnabled);

        _database.DeleteProxyUser(user.Id);
        Assert.Empty(_database.LoadProxyUsers());
        Assert.Empty(_database.LoadProxyApiKeys());
        Assert.Null(_database.FindProxyApiKeyByHash(key.KeyHash));
    }

    [Fact]
    public void ApiKey_LegacyGrantColumns_StillRoundTrip()
    {
        // The per-key grant columns are legacy: reads still work and the startup migration folds
        // them into the owning user, but nothing new writes them.
        ProxyUser user = CreateUser();
        (ProxyApiKey key, _) = CreateKey(user.Id);

        _database.UpdateProxyApiKeyAccess(key.Id, "renamed", ["gamma"], mcpAccess: true);
        ProxyApiKey updated = _database.FindProxyApiKeyByHash(key.KeyHash)!;
        Assert.Equal("renamed", updated.Label);
        Assert.Equal(["gamma"], updated.AllowedModels);
        Assert.True(updated.McpAccess);

        _database.UpdateProxyApiKeyAccess(key.Id, "renamed", []);
        ProxyApiKey cleared = _database.FindProxyApiKeyByHash(key.KeyHash)!;
        Assert.Empty(cleared.AllowedModels);
        Assert.False(cleared.McpAccess);
    }

    [Fact]
    public void ProxyUser_AllowedModels_RoundTripThroughJsonColumn()
    {
        ProxyUser user = GrantToUser(CreateUser(), ["alpha", "Beta"], mcpAccess: true);

        ProxyUser loaded = _database.FindProxyUser(user.Id)!;
        Assert.Equal(["alpha", "Beta"], loaded.AllowedModels);
        Assert.True(loaded.McpAccess);
    }

    [Fact]
    public void Authenticate_ValidKey_ReturnsPrincipal_AndRecordsLastUsed()
    {
        ProxyUser user = CreateUser();
        (ProxyApiKey key, string plainText) = CreateKey(user.Id);
        Assert.Null(key.LastUsedUtc);

        ProxyAccessPrincipal? principal = _access.Authenticate(plainText);

        Assert.NotNull(principal);
        Assert.Equal(user.Id, principal.User.Id);
        Assert.Equal(key.Id, principal.Key.Id);
        Assert.NotNull(_database.FindProxyApiKeyByHash(key.KeyHash)!.LastUsedUtc);
    }

    [Fact]
    public void Authenticate_UnknownOrEmptyKey_ReturnsNull()
    {
        CreateUser();
        Assert.Null(_access.Authenticate(null));
        Assert.Null(_access.Authenticate(""));
        Assert.Null(_access.Authenticate("kaeo-" + new string('0', 48)));
    }

    [Fact]
    public void Authenticate_DisabledUser_ReturnsNull()
    {
        ProxyUser user = CreateUser(enabled: false);
        (_, string plainText) = CreateKey(user.Id);

        Assert.Null(_access.Authenticate(plainText));
    }

    [Fact]
    public void Authenticate_DisablingUser_TakesEffectAfterCacheInvalidation()
    {
        ProxyUser user = CreateUser();
        (_, string plainText) = CreateKey(user.Id);
        Assert.NotNull(_access.Authenticate(plainText));

        user.IsEnabled = false;
        _database.UpdateProxyUser(user);
        _access.InvalidateCache();

        Assert.Null(_access.Authenticate(plainText));
    }

    [Fact]
    public void Authenticate_DeletedKey_ReturnsNull()
    {
        ProxyUser user = CreateUser();
        (ProxyApiKey key, string plainText) = CreateKey(user.Id);
        Assert.NotNull(_access.Authenticate(plainText));

        _database.DeleteProxyApiKey(key.Id);
        _access.InvalidateCache();

        Assert.Null(_access.Authenticate(plainText));
    }

    [Fact]
    public void IsModelAllowed_EmptyAllowList_DeniesReadOnlyKeys()
    {
        ProxyUser user = CreateUser();
        (ProxyApiKey key, _) = CreateKey(user.Id);
        ProxyAccessPrincipal principal = new(user, key);

        Assert.True(ProxyAccessService.IsModelAllowed(null, "anything"));
        Assert.False(ProxyAccessService.IsModelAllowed(principal, "anything"));
        Assert.False(ProxyAccessService.IsModelAllowed(principal, ""));
    }

    [Fact]
    public void IsModelAllowed_RestrictedKey_MatchesCaseInsensitively()
    {
        ProxyUser user = GrantToUser(CreateUser(), ["Alpha"]);
        (ProxyApiKey key, _) = CreateKey(user.Id);
        ProxyAccessPrincipal principal = new(user, key);

        Assert.True(ProxyAccessService.IsModelAllowed(principal, "alpha"));
        Assert.True(ProxyAccessService.IsModelAllowed(principal, "ALPHA"));
        Assert.False(ProxyAccessService.IsModelAllowed(principal, "beta"));
        Assert.False(ProxyAccessService.IsModelAllowed(principal, ""));
        Assert.False(ProxyAccessService.IsModelAllowed(principal, null));
    }

    [Fact]
    public void IsModelAllowedForUser_UsesTheUsersOwnGrants()
    {
        ProxyUser user = GrantToUser(CreateUser(), ["Alpha"]);

        Assert.True(ProxyAccessService.IsModelAllowedForUser(user, "alpha"));
        Assert.False(ProxyAccessService.IsModelAllowedForUser(user, "beta"));
        Assert.False(ProxyAccessService.IsModelAllowedForUser(user, null));

        ProxyUser admin = CreateUser(name: "Boss", email: "boss@example.com", role: "admin");
        Assert.True(ProxyAccessService.IsModelAllowedForUser(admin, "anything"));
    }

    [Fact]
    public void IsModelAllowed_AdminKey_BypassesGrants()
    {
        ProxyUser user = CreateUser(role: "admin");
        (ProxyApiKey key, _) = CreateKey(user.Id);
        ProxyAccessPrincipal principal = new(user, key);

        Assert.True(ProxyAccessService.IsModelAllowed(principal, "anything"));
    }

    [Fact]
    public void IsMcpAllowed_RequiresGrantUnlessAdminOrAnonymous()
    {
        ProxyUser denied = CreateUser();
        (ProxyApiKey deniedKey, _) = CreateKey(denied.Id);
        ProxyUser granted = GrantToUser(CreateUser(name: "Bob", email: "bob@example.com"), mcpAccess: true);
        (ProxyApiKey grantedKey, _) = CreateKey(granted.Id);

        Assert.True(ProxyAccessService.IsMcpAllowed(null));
        Assert.False(ProxyAccessService.IsMcpAllowed(new ProxyAccessPrincipal(denied, deniedKey)));
        Assert.True(ProxyAccessService.IsMcpAllowed(new ProxyAccessPrincipal(granted, grantedKey)));

        ProxyUser admin = CreateUser(name: "Boss", email: "boss@example.com", role: "admin");
        (ProxyApiKey adminKey, _) = CreateKey(admin.Id);
        Assert.True(ProxyAccessService.IsMcpAllowed(new ProxyAccessPrincipal(admin, adminKey)));
    }

    [Fact]
    public void IsMcpModuleAllowed_EmptyGrantMeansEveryModule()
    {
        ProxyUser user = CreateUser();
        (ProxyApiKey key, _) = CreateKey(user.Id);
        ProxyAccessPrincipal principal = new(user, key);

        Assert.True(ProxyAccessService.IsMcpModuleAllowed(null, "web-search"));
        Assert.True(ProxyAccessService.IsMcpModuleAllowed(principal, "web-search"));
        Assert.True(ProxyAccessService.IsMcpModuleAllowed(principal, null));
        Assert.Null(ProxyAccessService.AllowedMcpModules(principal));
    }

    [Fact]
    public void IsMcpModuleAllowed_NarrowedGrant_MatchesCaseInsensitively_AndFailsClosed()
    {
        ProxyUser user = CreateUser();
        user.AllowedMcpModules = ["Web-Search", "ssh"];
        _database.UpdateProxyUser(user);
        (ProxyApiKey key, _) = CreateKey(user.Id);
        ProxyAccessPrincipal principal = new(user, key);

        Assert.True(ProxyAccessService.IsMcpModuleAllowed(principal, "web-search"));
        Assert.True(ProxyAccessService.IsMcpModuleAllowed(principal, "SSH"));
        Assert.False(ProxyAccessService.IsMcpModuleAllowed(principal, "code-vector"));

        // A target whose module cannot be identified is outside a narrowed grant.
        Assert.False(ProxyAccessService.IsMcpModuleAllowed(principal, null));
        Assert.False(ProxyAccessService.IsMcpModuleAllowed(principal, "  "));

        Assert.Equal(["Web-Search", "ssh"], ProxyAccessService.AllowedMcpModules(principal));
    }

    [Fact]
    public void IsMcpModuleAllowed_AdminAndAnonymous_BypassTheNarrowedGrant()
    {
        ProxyUser admin = CreateUser(name: "Boss", email: "boss@example.com", role: "admin");
        admin.AllowedMcpModules = ["web-search"];
        _database.UpdateProxyUser(admin);
        (ProxyApiKey adminKey, _) = CreateKey(admin.Id);

        Assert.True(ProxyAccessService.IsMcpModuleAllowed(new ProxyAccessPrincipal(admin, adminKey), "code-vector"));
        Assert.True(ProxyAccessService.IsMcpModuleAllowed(null, "code-vector"));
        Assert.Null(ProxyAccessService.AllowedMcpModules(new ProxyAccessPrincipal(admin, adminKey)));
    }

    [Fact]
    public void ApiKey_ExpiresUtc_RoundTrips_AndClearingItRestoresAnUnlimitedKey()
    {
        ProxyUser user = CreateUser();
        DateTime expiry = new(2030, 5, 4, 6, 7, 8, DateTimeKind.Utc);
        (ProxyApiKey key, _) = CreateKeyWithExpiry(user.Id, expiry);

        Assert.Equal(expiry, _database.FindProxyApiKeyByHash(key.KeyHash)!.ExpiresUtc);
        Assert.True(_database.FindProxyApiKeyByHash(key.KeyHash)!.IsExpired(expiry));

        (string hash, string prefix, _) = ProxyAccessService.GenerateKey();
        _database.UpdateProxyApiKeyMaterial(key.Id, hash, prefix, null, DateTime.UtcNow, null);
        ProxyApiKey unlimited = _database.FindProxyApiKeyByHash(hash)!;
        Assert.Null(unlimited.ExpiresUtc);
        Assert.False(unlimited.IsExpired(DateTime.UtcNow));
    }

    [Fact]
    public void IsExpired_OnlyWhenTheInstantHasPassed()
    {
        ProxyApiKey key = new() { UserId = 1, KeyHash = "h" };
        Assert.False(key.IsExpired(DateTime.UtcNow));

        key.ExpiresUtc = DateTime.UtcNow.AddMinutes(5);
        Assert.False(key.IsExpired(DateTime.UtcNow));

        key.ExpiresUtc = DateTime.UtcNow.AddMinutes(-5);
        Assert.True(key.IsExpired(DateTime.UtcNow));
    }

    [Fact]
    public void Authenticate_ExpiredKey_ReturnsNull_ButTheRowSurvivesForRenewal()
    {
        ProxyUser user = CreateUser();
        (ProxyApiKey key, string plainText) = CreateKeyWithExpiry(user.Id, DateTime.UtcNow.AddMinutes(-1));

        Assert.Null(_access.Authenticate(plainText));

        // Expired keys are inert, not deleted: the Profile dialog needs them to offer a renewal.
        Assert.NotNull(FindKey(key.Id));
    }

    [Fact]
    public void Authenticate_KeyExpiringInTheFuture_IsAccepted_AndAnUnlimitedKeyAlwaysIs()
    {
        ProxyUser user = CreateUser();
        (ProxyApiKey limited, string limitedText) = CreateKeyWithExpiry(user.Id, DateTime.UtcNow.AddDays(30));
        (ProxyApiKey unlimited, string unlimitedText) = CreateKey(user.Id);

        Assert.NotNull(_access.Authenticate(limitedText));
        Assert.NotNull(_access.Authenticate(unlimitedText));
        Assert.Equal(limited.Id, _access.Authenticate(limitedText)!.Key.Id);
    }

    [Fact]
    public void Authenticate_KeyThatExpiresWhileCached_IsRejected_AndTheRejectionSticks()
    {
        ProxyUser user = CreateUser();
        (ProxyApiKey key, string plainText) = CreateKeyWithExpiry(user.Id, DateTime.UtcNow.AddSeconds(1));
        Assert.NotNull(_access.Authenticate(plainText));

        // Wait out the expiry but stay well inside the 5 second cache window, so the second call
        // is served from the cache and has to notice the expiry there rather than re-reading.
        Thread.Sleep(1600);

        Assert.Null(_access.Authenticate(plainText));
        Assert.Null(_access.Authenticate(plainText));
        Assert.NotNull(FindKey(key.Id));
    }

    [Fact]
    public void PruneUnusedProxyApiKeys_CollectsQuietKeys_AndMeasuresNeverUsedKeysFromCreation()
    {
        ProxyUser user = CreateUser();
        (ProxyApiKey staleAndNeverUsed, _) = CreateKeyCreatedOn(user.Id, DateTime.UtcNow.AddDays(-45));
        (ProxyApiKey wentQuiet, _) = CreateKey(user.Id);
        (ProxyApiKey justMinted, _) = CreateKey(user.Id);
        (ProxyApiKey stillActive, _) = CreateKey(user.Id);

        _database.UpdateProxyApiKeyLastUsed(wentQuiet.Id, DateTime.UtcNow.AddDays(-45));
        _database.UpdateProxyApiKeyLastUsed(stillActive.Id, DateTime.UtcNow.AddDays(-2));
        // justMinted is never used but was created now, so the creation-time fallback keeps it.

        int deleted = _database.PruneUnusedProxyApiKeys(DateTime.UtcNow.AddDays(-30));

        Assert.Equal(2, deleted);
        Assert.Null(FindKey(staleAndNeverUsed.Id));
        Assert.Null(FindKey(wentQuiet.Id));
        Assert.NotNull(FindKey(justMinted.Id));
        Assert.NotNull(FindKey(stillActive.Id));
    }

    [Fact]
    public void PruneUnusedProxyApiKeys_WithNoKeysPastTheCutoff_RemovesNothing()
    {
        ProxyUser user = CreateUser();
        (ProxyApiKey key, _) = CreateKey(user.Id);

        Assert.Equal(0, _database.PruneUnusedProxyApiKeys(DateTime.UtcNow.AddDays(-30)));
        Assert.NotNull(FindKey(key.Id));
    }

    [Fact]
    public void UpdateKeyRetention_AcceptsChangesAtRuntime_AndZeroDisablesTheSweep()
    {
        ProxyUser user = CreateUser();
        (ProxyApiKey key, _) = CreateKey(user.Id);
        _database.UpdateProxyApiKeyLastUsed(key.Id, DateTime.UtcNow.AddDays(-400));

        // The sweep is timer-driven (first run five minutes in), so what is observable here is that
        // retuning repeatedly, disabling, and disposing never throw and never touch the data.
        _access.UpdateKeyRetention(30);
        _access.UpdateKeyRetention(120);
        _access.UpdateKeyRetention(0);
        _access.UpdateKeyRetention(-5);
        _access.Dispose();
        _access.Dispose();

        Assert.NotNull(FindKey(key.Id));
    }
}