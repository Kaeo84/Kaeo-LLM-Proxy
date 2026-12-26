using System.Security.Claims;
using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Core.Modules;
using Kaeo.LlmProxy.Infrastructure.Modules;
using Kaeo.LlmProxy.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;

namespace Kaeo.LlmProxy.Web;

/// <summary>
/// Profile API: the self-service surface a signed-in user has over <em>their own</em> record.
/// Everything here resolves the user from the session cookie and never from the request, and the
/// write payloads carry no username, no roles, and no access grants — those belong to an
/// administrator on the Users tab. Holders of the Self-Service Tokens role may additionally mint,
/// renew, and delete their own time-limited API keys; there is deliberately no reveal route, since
/// showing a stored key stays a User Admin action.
/// </summary>
internal static partial class DashboardEndpoints
{
    private static void MapProfile(WebApplication app, ProxyHostController controller)
    {
        app.MapGet("/api/profile", (HttpContext context) =>
        {
            try
            {
                ProxyUser? user = ResolveSelf(context, controller);
                return user is null ? SignedOut() : Results.Json(ProfileView(user, controller, context));
            }
            catch (Exception ex) when (ex is IOException or System.Data.Common.DbException)
            {
                return DatabaseUnavailable(ex);
            }
        });

        // Only name and email are editable. The dashboard username is the immutable identity an
        // administrator issued, so it is not part of the payload at all.
        app.MapPut("/api/profile", (ProfileWrite write, HttpContext context) =>
        {
            if (write.Name is not null && string.IsNullOrWhiteSpace(write.Name))
                return Results.BadRequest(new { error = "Name cannot be empty." });
            if (write.Name is { Length: > 200 })
                return Results.BadRequest(new { error = "Name must be 200 characters or fewer." });
            if (!string.IsNullOrWhiteSpace(write.Email) && !write.Email.Contains('@'))
                return Results.BadRequest(new { error = "Email address looks invalid." });
            if (write.Email is { Length: > 320 })
                return Results.BadRequest(new { error = "Email address must be 320 characters or fewer." });

            try
            {
                lock (Sync)
                {
                    ProxyUser? user = ResolveSelf(context, controller);
                    if (user is null)
                        return SignedOut();

                    if (write.Name is not null) user.Name = write.Name.Trim();
                    if (write.Email is not null) user.Email = write.Email.Trim();

                    controller.Database.UpdateProxyUser(user);
                    controller.Access.InvalidateCache();

                    return Results.Json(ProfileView(user, controller, context));
                }
            }
            catch (Exception ex) when (ex is IOException or System.Data.Common.DbException)
            {
                return DatabaseUnavailable(ex);
            }
        });

        // Changing your own password requires proving the current one. The auth cookie carries the
        // password hash as a session-invalidation token, so the cookie is re-issued with the new
        // hash — otherwise saving would immediately sign the caller out of the session they just
        // used to save.
        app.MapPut("/api/profile/password", async (PasswordChangeWrite write, HttpContext context) =>
        {
            if (string.IsNullOrEmpty(write.CurrentPassword))
                return Results.BadRequest(new { error = "Enter your current password." });
            if (string.IsNullOrEmpty(write.NewPassword))
                return Results.BadRequest(new { error = "Enter a new password." });
            if (write.NewPassword != write.ConfirmPassword)
                return Results.BadRequest(new { error = "The new passwords do not match." });
            if (write.NewPassword.Length is < 12 or > 1024)
                return Results.BadRequest(new { error = "Dashboard passwords must be between 12 and 1024 characters." });

            try
            {
                ProxyUser? user = ResolveSelf(context, controller);
                if (user is null)
                    return SignedOut();

                if (!DashboardPasswords.Verify(user, write.CurrentPassword))
                    return Results.BadRequest(new { error = "That is not your current password." });

                if (DashboardPasswords.Verify(user, write.NewPassword))
                    return Results.BadRequest(new { error = "The new password must be different from the current one." });

                lock (Sync)
                {
                    user.DashboardPasswordHash = DashboardPasswords.Hash(user, write.NewPassword);
                    controller.Database.UpdateProxyUser(user);
                    controller.Access.InvalidateCache();
                }

                List<Claim> claims =
                [
                    new Claim(ClaimTypes.NameIdentifier, user.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    new Claim(ClaimTypes.Name, user.DashboardUsername),
                    new Claim(DashboardAuth.PasswordHashClaim, user.DashboardPasswordHash),
                ];
                await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
                    new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme)),
                    new AuthenticationProperties { IsPersistent = false });

                Serilog.Log.Information("Dashboard user {User} changed their own password", user.DashboardUsername);

                return Results.Json(new { ok = true });
            }
            catch (Exception ex) when (ex is IOException or System.Data.Common.DbException)
            {
                return DatabaseUnavailable(ex);
            }
        });

        // ── Self-service API keys (Self-Service Tokens role) ──
        app.MapGet("/api/profile/keys", (HttpContext context) =>
        {
            try
            {
                ProxyUser? user = ResolveSelf(context, controller);
                if (user is null)
                    return SignedOut();

                DateTime now = DateTime.UtcNow;
                return Results.Json(controller.Database.LoadProxyApiKeys()
                    .Where(k => k.UserId == user.Id)
                    .Select(k => OwnKeyView(k, now))
                    .ToList());
            }
            catch (Exception ex) when (ex is IOException or System.Data.Common.DbException)
            {
                return DatabaseUnavailable(ex);
            }
        });

        // Mints a key for the caller. The lifetime is clamped to the configured maximum, so the
        // requested number is an upper bound the caller cannot exceed rather than a value honoured
        // verbatim. The plaintext is returned exactly once.
        app.MapPost("/api/profile/keys", (OwnKeyWrite write, HttpContext context) =>
        {
            try
            {
                lock (Sync)
                {
                    ProxyUser? user = ResolveSelf(context, controller);
                    if (user is null)
                        return SignedOut();

                    int maxDays = Math.Max(controller.Settings.ProxySecurity.MaxSelfIssuedKeyDays, 1);
                    int days = write.Days is { } requested && requested > 0 ? Math.Min(requested, maxDays) : maxDays;

                    (string plainText, string hash, string prefix, string? secret) = controller.Access.GenerateKeyMaterial();
                    DateTime createdUtc = DateTime.UtcNow;
                    ProxyApiKey key = new()
                    {
                        UserId = user.Id,
                        Label = write.Label?.Trim() ?? string.Empty,
                        KeyHash = hash,
                        KeyPrefix = prefix,
                        KeySecret = secret,
                        CreatedUtc = createdUtc,
                        ExpiresUtc = createdUtc.AddDays(days),
                    };

                    controller.Database.InsertProxyApiKey(key);
                    controller.Access.InvalidateCache();

                    Serilog.Log.Information(
                        "Dashboard user {User} minted API key {KeyId} ({KeyPrefix}) valid {Days} day(s) until {Expires:u}",
                        user.DashboardUsername, key.Id, key.KeyPrefix, days, key.ExpiresUtc);

                    return Results.Json(new { key = OwnKeyView(key, createdUtc), plainText });
                }
            }
            catch (Exception ex) when (ex is IOException or System.Data.Common.DbException)
            {
                return DatabaseUnavailable(ex);
            }
        });

        // Renewal issues brand-new key material rather than extending the existing secret, so a
        // leaked key cannot be kept alive indefinitely by clicking Renew.
        app.MapPost("/api/profile/keys/{id:int}/renew", (int id, HttpContext context) =>
        {
            try
            {
                lock (Sync)
                {
                    ProxyUser? user = ResolveSelf(context, controller);
                    if (user is null)
                        return SignedOut();

                    ProxyApiKey? key = controller.Database.LoadProxyApiKeys()
                        .FirstOrDefault(k => k.Id == id && k.UserId == user.Id);
                    if (key is null)
                        return Results.NotFound(new { error = $"Key {id} not found." });

                    int maxDays = Math.Max(controller.Settings.ProxySecurity.MaxSelfIssuedKeyDays, 1);
                    (string plainText, string hash, string prefix, string? secret) = controller.Access.GenerateKeyMaterial();
                    DateTime createdUtc = DateTime.UtcNow;
                    DateTime expiresUtc = createdUtc.AddDays(maxDays);

                    controller.Database.UpdateProxyApiKeyMaterial(id, hash, prefix, secret, createdUtc, expiresUtc);
                    controller.Access.InvalidateCache();

                    key.KeyHash = hash;
                    key.KeyPrefix = prefix;
                    key.KeySecret = secret;
                    key.CreatedUtc = createdUtc;
                    key.LastUsedUtc = null;
                    key.ExpiresUtc = expiresUtc;

                    Serilog.Log.Information(
                        "Dashboard user {User} renewed API key {KeyId}; it now expires {Expires:u}",
                        user.DashboardUsername, key.Id, expiresUtc);

                    return Results.Json(new { key = OwnKeyView(key, createdUtc), plainText });
                }
            }
            catch (Exception ex) when (ex is IOException or System.Data.Common.DbException)
            {
                return DatabaseUnavailable(ex);
            }
        });

        app.MapDelete("/api/profile/keys/{id:int}", (int id, HttpContext context) =>
        {
            try
            {
                lock (Sync)
                {
                    ProxyUser? user = ResolveSelf(context, controller);
                    if (user is null)
                        return SignedOut();

                    ProxyApiKey? key = controller.Database.LoadProxyApiKeys()
                        .FirstOrDefault(k => k.Id == id && k.UserId == user.Id);
                    if (key is null)
                        return Results.NotFound(new { error = $"Key {id} not found." });

                    controller.Database.DeleteProxyApiKey(id);
                    controller.Access.InvalidateCache();

                    Serilog.Log.Information(
                        "Dashboard user {User} deleted their API key {KeyId} ({KeyPrefix})",
                        user.DashboardUsername, key.Id, key.KeyPrefix);
                }

                return Results.Ok();
            }
            catch (Exception ex) when (ex is IOException or System.Data.Common.DbException)
            {
                return DatabaseUnavailable(ex);
            }
        });
    }

    /// <summary>
    /// The signed-in caller's user record, or null when the session has no resolvable user (login
    /// disabled, or the account was deleted since the cookie was issued).
    /// </summary>
    private static ProxyUser? ResolveSelf(HttpContext context, ProxyHostController controller) =>
        DashboardAuth.ResolveUserId(context) is { } id ? controller.Database.FindProxyUser(id) : null;

    private static IResult SignedOut() =>
        Results.Json(new { error = "You are not signed in to the dashboard." },
            statusCode: StatusCodes.Status401Unauthorized);

    private static object ProfileView(ProxyUser user, ProxyHostController controller, HttpContext context)
    {
        // Only the modules the caller can actually reach are named, and only by key and display
        // name — the module inventory's paths and signature state stay on the admin surfaces.
        List<McpModuleOption> modules = [];
        if (user.McpAccess)
        {
            HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
            foreach (ModuleRegistryEntry entry in controller.ModuleHost.GetRegistryEntries())
            {
                string? key = ModuleHost.ModuleKeyFor(entry);
                if (string.IsNullOrWhiteSpace(key) || !seen.Add(key))
                    continue;
                if (user.AllowedMcpModules.Count > 0
                    && !user.AllowedMcpModules.Contains(key, StringComparer.OrdinalIgnoreCase))
                    continue;
                modules.Add(new McpModuleOption(key, entry.Name ?? key, entry.IsEnabled));
            }
        }

        return new
        {
            id = user.Id,
            name = user.Name,
            email = user.Email,
            createdUtc = user.CreatedUtc,
            dashboardUsername = user.DashboardUsername,
            dashboardLoginEnabled = user.DashboardLoginEnabled,
            hasDashboardPassword = !string.IsNullOrEmpty(user.DashboardPasswordHash),
            dashboardRoles = DashboardRoles.Parse(user.DashboardRole)
                .Select(key => new { key, label = DashboardRoles.Find(key)?.Label ?? key, description = DashboardRoles.Find(key)?.Description ?? string.Empty })
                .ToList(),
            allowedModels = user.AllowedModels,
            mcpAccess = user.McpAccess,
            allowedMcpModules = user.AllowedMcpModules,
            mcpModules = modules,
            canManageOwnKeys = DashboardAuth.Can(context, DashboardCapability.ManageOwnKeys),
            maxSelfIssuedKeyDays = Math.Max(controller.Settings.ProxySecurity.MaxSelfIssuedKeyDays, 1),
        };
    }

    /// <summary>
    /// Key metadata for the Profile dialog. Same non-secret fields as the admin view plus the expiry,
    /// and never the plaintext or the hash.
    /// </summary>
    private static object OwnKeyView(ProxyApiKey key, DateTime nowUtc) => new
    {
        id = key.Id,
        userId = key.UserId,
        label = key.Label,
        keyPrefix = key.KeyPrefix,
        createdUtc = key.CreatedUtc,
        lastUsedUtc = key.LastUsedUtc,
        expiresUtc = key.ExpiresUtc,
        isExpired = key.IsExpired(nowUtc),
        daysRemaining = key.ExpiresUtc is { } expires
            ? Math.Max((int)Math.Ceiling((expires - nowUtc).TotalDays), 0)
            : (int?)null,
    };
}
