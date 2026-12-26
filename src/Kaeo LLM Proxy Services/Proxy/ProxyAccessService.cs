using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Core.Security;
using Kaeo.LlmProxy.Infrastructure;
using Microsoft.Data.Sqlite;
using Serilog;

namespace Kaeo.LlmProxy.Services;

/// <summary>
/// The authenticated identity behind one proxy request: the owning user plus the specific key
/// that authenticated. Carried per-request (AsyncLocal) so model-access checks and discovery
/// filtering see the right principal even under concurrent requests.
/// </summary>
internal sealed record ProxyAccessPrincipal(ProxyUser User, ProxyApiKey Key);

/// <summary>
/// Authenticates proxy API keys and answers per-key model-access questions. Requests are
/// matched against a SHA-256 hash; the plaintext additionally sits in the row under reversible
/// encryption so an administrator can reveal or regenerate the key. Lookups are cached briefly
/// so a busy client does not hit SQLite on every request, and the cache is invalidated whenever
/// the dashboard changes users or keys.
/// </summary>
internal sealed class ProxyAccessService(AppDatabase database, ApiKeyProtector? keyProtector = null)
{
    /// <summary>Prefix every generated key carries so leaked keys are recognizable in logs/scans.</summary>
    internal const string KeyPrefixMarker = "kaeo-";

    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LastUsedWriteInterval = TimeSpan.FromSeconds(60);

    // How often the unused-key sweep runs once enabled. The window it enforces is a setting, so
    // six hours is only the granularity of enforcement, not the retention period itself.
    private static readonly TimeSpan PruneInterval = TimeSpan.FromHours(6);

    private readonly AppDatabase _database = database;

    // Started by UpdateKeyRetention when a non-zero retention window is configured; null while
    // pruning is disabled.
    private System.Threading.Timer? _pruneTimer;
    private int _unusedRetentionDays;

    // Reversible envelope for stored keys. Defaults to a key file beside the application
    // database so reveal/regenerate work with no extra configuration.
    private readonly ApiKeyProtector _keyProtector = keyProtector ?? ApiKeyProtector.ForDatabase(database.DatabasePath);

    // Hash → (principal or null for "unknown key", load time). Negative results are cached too so
    // a client spraying invalid keys cannot turn every request into a database lookup.
    private readonly ConcurrentDictionary<string, (ProxyAccessPrincipal? Principal, DateTime LoadedUtc)> _cache = new(StringComparer.Ordinal);

    // Key id → last time LastUsedUtc was persisted, to throttle the write to once a minute.
    private readonly ConcurrentDictionary<int, DateTime> _lastUsedWrites = new();

    /// <summary>
    /// Generates a fresh API key: "kaeo-" + 48 lowercase hex characters (24 random bytes).
    /// The plaintext is returned to the caller exactly once; only the hash is persisted.
    /// </summary>
    internal static (string PlainText, string Hash, string Prefix) GenerateKey()
    {
        string plainText = KeyPrefixMarker + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        return (plainText, HashKey(plainText), plainText[..13]);
    }

    /// <summary>Lowercase hex SHA-256 of the full plaintext key.</summary>
    internal static string HashKey(string plainText) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(plainText)));

    /// <summary>
    /// Generates fresh key material: the plaintext handed to the caller, the hash requests are
    /// authenticated against, the display prefix, and the reversibly-protected copy that lets an
    /// administrator reveal the key later (null when the protection key file is unavailable).
    /// </summary>
    internal (string PlainText, string Hash, string Prefix, string? Secret) GenerateKeyMaterial()
    {
        (string plainText, string hash, string prefix) = GenerateKey();
        return (plainText, hash, prefix, ProtectKey(plainText));
    }

    /// <summary>Encrypts a plaintext key for storage; null when protection is unavailable.</summary>
    internal string? ProtectKey(string plainText)
    {
        if (_keyProtector.TryEncrypt(plainText, out string? envelope))
            return envelope;

        Log.Warning(
            "Could not protect a new API key for storage ({KeyFile} is unavailable); the key will not be revealable",
            _keyProtector.KeyFilePath);
        return null;
    }

    /// <summary>
    /// Recovers a stored key's plaintext, or null when the key predates stored secrets, the
    /// protection key file is missing, or the envelope cannot be decrypted. Callers should offer
    /// regeneration in that case.
    /// </summary>
    internal string? RevealKey(ProxyApiKey key)
    {
        if (string.IsNullOrEmpty(key.KeySecret))
            return null;

        if (_keyProtector.TryDecrypt(key.KeySecret, out string? plainText))
            return plainText;

        Log.Warning(
            "Could not decrypt stored API key {KeyId}; the protection key file may have been replaced",
            key.Id);
        return null;
    }

    /// <summary>
    /// Resolves a presented plaintext key to its principal, or null when the key is unknown or
    /// its user is disabled. A database failure logs a warning and returns null (fail closed
    /// when key enforcement is on; anonymous when it is off).
    /// </summary>
    public ProxyAccessPrincipal? Authenticate(string? plainTextKey)
    {
        if (string.IsNullOrWhiteSpace(plainTextKey))
            return null;

        string hash = HashKey(plainTextKey);
        DateTime now = DateTime.UtcNow;

        if (_cache.TryGetValue(hash, out var cached) && now - cached.LoadedUtc < CacheTtl)
        {
            // A cached principal is not exempt from its expiry: replace the entry with a negative
            // result so the rejection sticks rather than flipping back on the next request.
            if (cached.Principal is { } hit && hit.Key.IsExpired(now))
            {
                _cache[hash] = (null, now);
                return null;
            }

            if (cached.Principal is not null)
                TouchLastUsed(cached.Principal.Key, now);
            return cached.Principal;
        }

        ProxyAccessPrincipal? principal = null;
        try
        {
            ProxyApiKey? key = _database.FindProxyApiKeyByHash(hash);
            if (key is not null)
            {
                ProxyUser? user = _database.FindProxyUser(key.UserId);
                if (user is { IsEnabled: true })
                {
                    if (key.IsExpired(now))
                    {
                        Log.Debug(
                            "API key {KeyId} ({KeyPrefix}) was presented after it expired on {Expires:u}",
                            key.Id, key.KeyPrefix, key.ExpiresUtc);
                    }
                    else
                    {
                        principal = new ProxyAccessPrincipal(user, key);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SqliteException)
        {
            Log.Warning(ex, "Proxy API key lookup failed; treating the request as unauthenticated");
            return null;
        }

        _cache[hash] = (principal, now);
        if (principal is not null)
            TouchLastUsed(principal.Key, now);

        return principal;
    }

    /// <summary>
    /// Whether the principal may call <paramref name="modelName"/>. Open-proxy requests and Admin
    /// users may call every model; other users need an explicit model grant on their user record,
    /// which every key they hold inherits.
    /// </summary>
    internal static bool IsModelAllowed(ProxyAccessPrincipal? principal, string? modelName)
    {
        if (principal is null || IsAdmin(principal))
            return true;

        return !string.IsNullOrWhiteSpace(modelName)
            && principal.User.AllowedModels.Contains(modelName, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The same check for a caller identified by a user record rather than an API key — the
    /// dashboard's Test Console, where the session names a user but no key is involved. A null
    /// user means there is no per-user record to restrict against (dashboard login disabled, which
    /// already grants Admin, or the user row could not be read), so it is treated as unrestricted.
    /// </summary>
    internal static bool IsModelAllowedForUser(ProxyUser? user, string? modelName)
    {
        if (user is null || DashboardRoles.HasRole(user.DashboardRole, DashboardRoles.Admin))
            return true;

        return !string.IsNullOrWhiteSpace(modelName)
            && user.AllowedModels.Contains(modelName, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Whether the principal may use the MCP server. Open-proxy requests and Admin users bypass the user grant.</summary>
    internal static bool IsMcpAllowed(ProxyAccessPrincipal? principal) =>
        principal is null || IsAdmin(principal) || principal.User.McpAccess;

    /// <summary>
    /// Whether the principal may use the MCP module identified by <paramref name="moduleKey"/>
    /// (the module's registry id, or its name when it reports no id). Open-proxy requests, Admin
    /// users, and users with no narrowing list may use every module; a non-empty list is an
    /// allow-list, and an unidentifiable module fails closed.
    /// </summary>
    internal static bool IsMcpModuleAllowed(ProxyAccessPrincipal? principal, string? moduleKey)
    {
        if (principal is null || IsAdmin(principal))
            return true;

        List<string> allowed = principal.User.AllowedMcpModules;
        if (allowed.Count == 0)
            return true;

        return !string.IsNullOrWhiteSpace(moduleKey)
            && allowed.Contains(moduleKey, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The module keys an MCP session for this principal is limited to, or null when every module
    /// is allowed. Used when the session is built so a narrowed user's tool list is filtered too.
    /// </summary>
    internal static IReadOnlyCollection<string>? AllowedMcpModules(ProxyAccessPrincipal? principal)
    {
        if (principal is null || IsAdmin(principal))
            return null;

        List<string> allowed = principal.User.AllowedMcpModules;
        return allowed.Count == 0 ? null : allowed;
    }

    private static bool IsAdmin(ProxyAccessPrincipal principal) =>
        DashboardRoles.HasRole(principal.User.DashboardRole, DashboardRoles.Admin);

    /// <summary>Drops all cached authentications so dashboard edits take effect immediately.</summary>
    public void InvalidateCache()
    {
        _cache.Clear();
        _lastUsedWrites.Clear();
    }

    /// <summary>
    /// Sets how many days an API key may go without authenticating a request before it is collected.
    /// Zero disables the sweep entirely. Called at startup and again whenever the setting is saved,
    /// so a change takes effect without a restart. The first sweep runs a few minutes after
    /// enabling so a freshly started process does not do database work during startup.
    /// </summary>
    internal void UpdateKeyRetention(int unusedRetentionDays)
    {
        _unusedRetentionDays = Math.Max(unusedRetentionDays, 0);

        if (_unusedRetentionDays == 0)
        {
            _pruneTimer?.Dispose();
            _pruneTimer = null;
            return;
        }

        _pruneTimer ??= new System.Threading.Timer(
            _ => PruneUnusedKeys(), null, TimeSpan.FromMinutes(5), PruneInterval);
    }

    /// <summary>
    /// Deletes keys nobody has used inside the retention window. The removal is logged at
    /// Information so the system log answers the "why did my API key disappear" question without
    /// anyone having to enable debug logging.
    /// </summary>
    private void PruneUnusedKeys()
    {
        int days = _unusedRetentionDays;
        if (days <= 0)
            return;

        try
        {
            DateTime cutoff = DateTime.UtcNow.AddDays(-days);
            int deleted = _database.PruneUnusedProxyApiKeys(cutoff);
            if (deleted == 0)
                return;

            InvalidateCache();
            Log.Information(
                "Pruned {Count} API key(s) unused for more than {Days} days (cutoff {Cutoff:u}). "
                + "Owners can mint a replacement from their Profile dialog or ask an administrator.",
                deleted, days, cutoff);
        }
        catch (Exception ex) when (ex is IOException or SqliteException or ObjectDisposedException)
        {
            Log.Warning(ex, "API key retention cleanup failed");
        }
    }

    /// <summary>Stops the retention sweep.</summary>
    public void Dispose()
    {
        _pruneTimer?.Dispose();
        _pruneTimer = null;
    }

    private void TouchLastUsed(ProxyApiKey key, DateTime now)
    {
        if (_lastUsedWrites.TryGetValue(key.Id, out DateTime lastWrite) && now - lastWrite < LastUsedWriteInterval)
            return;

        _lastUsedWrites[key.Id] = now;
        try
        {
            _database.UpdateProxyApiKeyLastUsed(key.Id, now);
            key.LastUsedUtc = now;
        }
        catch (Exception ex) when (ex is IOException or SqliteException)
        {
            Log.Warning(ex, "Could not record API key last-used time for key {KeyId}", key.Id);
        }
    }
}