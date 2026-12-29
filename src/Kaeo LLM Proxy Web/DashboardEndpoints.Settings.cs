using System.Data.Common;
using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Infrastructure;
using Kaeo.LlmProxy.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Serilog;

namespace Kaeo.LlmProxy.Web;

internal static partial class DashboardEndpoints
{
    private static void MapSettings(WebApplication app, AppSettings settings, ProxyHostController controller)
    {
        app.MapGet("/api/settings", () => Results.Json(BuildSettingsView(settings, controller)));

        app.MapPut("/api/settings", async (SettingsUpdate update) =>
        {
            string? error = ValidateSettings(settings, update);
            if (error is not null)
                return Results.BadRequest(new { error });

            // Re-initialising the logger rebuilds it and reopens its file sinks, so it is worth doing
            // only when this save actually changed something the logger reads when it is built. The
            // Windows GUI re-applies logging config on every Logging save; this matches it without
            // churning the sinks for an unrelated settings change.
            bool loggerRetune = update.Logging is { } pending && (pending.MinimumLevel is not null
                || pending.HeartbeatMinimumLevel is not null
                || pending.AppLogFileSizeLimitMb is not null
                || pending.AppLogRetainedFileCount is not null);

            lock (Sync)
            {
                ApplySettings(settings, update, controller);
                settings.Save();
                ApplyLoggingLimitsToServices(settings, controller);
                if (loggerRetune)
                    AppLogger.Initialize(settings.Logging);

                // The handler serves requests from a private clone of the settings, so republish
                // here too: heartbeat interval, compaction, keep-alive, and the other handler-side
                // knobs must take effect without a restart, exactly like the Windows GUI's save.
                controller.Handler.UpdateSettings(settings);

                // Runtime settings (auto-start, capture toggles, AllowMultipleInstances, ...) live
                // in the database, not settings.jsonc — persist them too so they survive restarts.
                // A concurrent instance may briefly hold the file: degrade gracefully (the change
                // is already applied in memory) instead of failing the whole save.
                try
                {
                    controller.Database.SaveRuntimeSettings(settings.CreateRuntimeSettings());
                }
                catch (Exception ex) when (ex is IOException or DbException)
                {
                    Log.Warning(ex, "Could not persist runtime settings to the database; changes apply for this session only");
                }
            }

            return Results.Json(BuildSettingsView(settings, controller));
        });
    }

    private static object BuildSettingsView(AppSettings s, ProxyHostController controller)
    {
        WebDashboardSettings wd = s.WebDashboard;
        return new
        {
            listenPort = s.ListenPort,
            listenAddress = s.ListenAddress,
            autoStartProxy = s.AutoStartProxy,
            startWithDashboardOpen = s.StartWithDashboardOpen,
            runAsAdministrator = s.RunAsAdministrator,
            maxConcurrentRequests = s.MaxConcurrentRequests,
            maxRequestBodyBytes = s.MaxRequestBodyBytes,
            maxLogEntries = s.MaxLogEntries,
            enableCors = s.EnableCors,
            teamCityVersion = s.TeamCityVersion,
            octopusVersion = s.OctopusVersion,
            collectRequestDetails = s.CollectRequestDetails,
            collectResponseDetails = s.CollectResponseDetails,
            debugMode = s.DebugMode,
            useIrTranslation = s.UseIrTranslation,
            hideHeartbeatLogs = s.HideHeartbeatLogs,
            collectNonProxiedCategories = NonProxiedCategorySet.All
                .Where(c => s.CollectNonProxiedCategories.Contains(c))
                .Select(c => c.ToString())
                .ToArray(),
            nonProxiedCategories = NonProxiedCategorySet.All.Select(c => c.ToString()).ToArray(),
            listenAddressChoices = NetworkingHelpers.LocalListenAddressChoices(),
            enableSseKeepAlive = s.EnableSseKeepAlive,
            sseKeepAliveIntervalSeconds = s.SseKeepAliveIntervalSeconds,
            heartbeatIntervalSeconds = s.HeartbeatIntervalSeconds,
            compactionFallbackContextTokens = s.CompactionFallbackContextTokens,
            maxConcurrentCompactions = s.MaxConcurrentCompactions,
            compactionTargetTokens = s.CompactionTargetTokens,
            copilotCompactionModelName = s.CopilotCompactionModelName,
            enableCopilotCompactionRouting = s.EnableCopilotCompactionRouting,
            compactionInstructionSetName = s.CompactionInstructionSetName,
            enableModelAutoDiscovery = s.EnableModelAutoDiscovery,
            modelAutoDiscoveryIntervalSeconds = s.ModelAutoDiscoveryIntervalSeconds,
            modelAutoDiscoveryOfflineMinutes = s.ModelAutoDiscoveryOfflineMinutes,
            modelDiscoveryTimeoutSeconds = s.ModelDiscoveryTimeoutSeconds,
            enablePerformanceSampling = s.EnablePerformanceSampling,
            enableApiExplorer = s.EnableApiExplorer,
            enableRegistrationApiSpec = s.EnableRegistrationApiSpec,
            enableIncludeUsage = s.EnableIncludeUsage,
            allowMultipleInstances = s.AllowMultipleInstances,
            moduleDirectory = s.ModuleDirectory,
            logging = new
            {
                logRetentionHours = s.Logging.LogRetentionHours,
                maxLogEntriesWithBodies = s.Logging.MaxLogEntriesWithBodies,
                minimumLevel = s.Logging.MinimumLevel,
                heartbeatMinimumLevel = s.Logging.HeartbeatMinimumLevel,
                appLogFileSizeLimitMb = s.Logging.AppLogFileSizeLimitMb,
                appLogRetainedFileCount = s.Logging.AppLogRetainedFileCount,
                logDirectory = s.Logging.LogDirectory,
                applicationDatabasePath = s.Logging.ApplicationDatabasePath,
            },
            logLevels = LoggingSettings.LevelNames,
            webDashboard = new
            {
                enabled = wd.Enabled,
                port = wd.Port,
                listenAddress = wd.ListenAddress,
                requireLogin = wd.RequireLogin,
                scheme = wd.Scheme,
                certificateCredentialName = wd.CertificateCredentialName,
                certificatePath = wd.CertificatePath,
                hasCertificatePassword = !string.IsNullOrEmpty(wd.CertificatePassword),
            },
            proxySecurity = new
            {
                requireApiKey = s.ProxySecurity.RequireApiKey,
                maxSelfIssuedKeyDays = s.ProxySecurity.MaxSelfIssuedKeyDays,
                unusedKeyRetentionDays = s.ProxySecurity.UnusedKeyRetentionDays,
            },
            // Read-only convenience for the model editor's instruction-set picker. Names and
            // descriptions only — the injected instruction text never leaves the app.
            instructionSets = s.InstructionSets
                .Select(i => new { name = i.Name, description = i.Description })
                .ToArray(),
        };
    }

    private static string? ValidateSettings(AppSettings settings, SettingsUpdate u)
    {
        if (u.ListenPort is < 1 or > 65535)
            return "ListenPort must be between 1 and 65535.";
        if (u.MaxConcurrentRequests is < 1)
            return "MaxConcurrentRequests must be at least 1.";
        if (u.MaxLogEntries is < 1)
            return "MaxLogEntries must be at least 1.";
        if (u.MaxRequestBodyBytes is < 1)
            return "MaxRequestBodyBytes must be at least 1.";
        if (u.SseKeepAliveIntervalSeconds is < 1)
            return "SseKeepAliveIntervalSeconds must be at least 1.";
        if (u.HeartbeatIntervalSeconds is < 1)
            return "HeartbeatIntervalSeconds must be at least 1.";
        if (u.ModelAutoDiscoveryIntervalSeconds is { } madi
            && madi is < AppSettings.MinModelAutoDiscoveryIntervalSeconds or > AppSettings.MaxModelAutoDiscoveryIntervalSeconds)
            return $"ModelAutoDiscoveryIntervalSeconds must be between {AppSettings.MinModelAutoDiscoveryIntervalSeconds} and {AppSettings.MaxModelAutoDiscoveryIntervalSeconds}.";
        if (u.ModelAutoDiscoveryOfflineMinutes is { } madm
            && madm is < AppSettings.MinModelAutoDiscoveryOfflineMinutes or > AppSettings.MaxModelAutoDiscoveryOfflineMinutes)
            return $"ModelAutoDiscoveryOfflineMinutes must be between {AppSettings.MinModelAutoDiscoveryOfflineMinutes} and {AppSettings.MaxModelAutoDiscoveryOfflineMinutes}.";
        if (u.ModelDiscoveryTimeoutSeconds is { } mdts
            && mdts is < AppSettings.MinModelDiscoveryTimeoutSeconds or > AppSettings.MaxModelDiscoveryTimeoutSeconds)
            return $"ModelDiscoveryTimeoutSeconds must be between {AppSettings.MinModelDiscoveryTimeoutSeconds} and {AppSettings.MaxModelDiscoveryTimeoutSeconds}.";
        if (u.CompactionFallbackContextTokens is { } cfct
            && cfct is < AppSettings.MinCompactionFallbackContextTokens or > AppSettings.MaxCompactionFallbackContextTokens)
            return $"CompactionFallbackContextTokens must be between {AppSettings.MinCompactionFallbackContextTokens} and {AppSettings.MaxCompactionFallbackContextTokens}.";
        if (u.MaxConcurrentCompactions is { } mcc
            && mcc is < AppSettings.MinMaxConcurrentCompactions or > AppSettings.MaxMaxConcurrentCompactions)
            return $"MaxConcurrentCompactions must be between {AppSettings.MinMaxConcurrentCompactions} and {AppSettings.MaxMaxConcurrentCompactions}.";
        if (u.CompactionTargetTokens is { } ctt
            && ctt is < AppSettings.MinCompactionTargetTokens or > AppSettings.MaxCompactionTargetTokens)
            return $"CompactionTargetTokens must be between {AppSettings.MinCompactionTargetTokens} and {AppSettings.MaxCompactionTargetTokens}.";
        if (u.CollectNonProxiedCategories is { } categories)
        {
            foreach (string name in categories)
            {
                // Named values only, matching the stored-set parser: raw numbers and flag
                // combinations are not categories the GUI can render.
                if (!Enum.TryParse<NonProxiedCategory>(name, out NonProxiedCategory parsed) || !NonProxiedCategorySet.All.Contains(parsed))
                    return $"CollectNonProxiedCategories contains an unknown category '{name}'.";
            }
        }
        if (u.ProxySecurity is { } ps)
        {
            if (ps.MaxSelfIssuedKeyDays is < 1 or > 3650)
                return "ProxySecurity.MaxSelfIssuedKeyDays must be between 1 and 3650 days.";
            if (ps.UnusedKeyRetentionDays is < 0 or > 3650)
                return "ProxySecurity.UnusedKeyRetentionDays must be between 0 and 3650 (0 keeps keys forever).";
        }
        if (u.Logging is { } lg)
        {
            if (lg.LogRetentionHours is < 0)
                return "Logging.LogRetentionHours must be 0 or more (0 keeps history forever).";
            if (lg.MaxLogEntriesWithBodies is < 0)
                return "Logging.MaxLogEntriesWithBodies must be 0 or more.";
            if (lg.MinimumLevel is not null && !LoggingSettings.IsKnownLevel(lg.MinimumLevel))
                return "Logging.MinimumLevel must be one of " + string.Join(", ", LoggingSettings.LevelNames) + ".";
            if (lg.HeartbeatMinimumLevel is not null && !LoggingSettings.IsKnownLevel(lg.HeartbeatMinimumLevel))
                return "Logging.HeartbeatMinimumLevel must be one of " + string.Join(", ", LoggingSettings.LevelNames) + ".";
            if (lg.AppLogFileSizeLimitMb is < 1 or > 1000)
                return "Logging.AppLogFileSizeLimitMb must be between 1 and 1000.";
            if (lg.AppLogRetainedFileCount is < 1 or > 999)
                return "Logging.AppLogRetainedFileCount must be between 1 and 999.";
        }
        if (u.WebDashboard is { } wd)
        {
            if (wd.Port is < 0 or > 65535)
                return "WebDashboard.Port must be between 0 and 65535 (0 = proxy port + 1).";
            if (wd.Scheme is not null && !wd.Scheme.Equals("Http", StringComparison.OrdinalIgnoreCase)
                && !wd.Scheme.Equals("Https", StringComparison.OrdinalIgnoreCase))
                return "WebDashboard.Scheme must be 'Http' or 'Https'.";
            if (!string.IsNullOrWhiteSpace(wd.CertificateCredentialName))
            {
                string name = wd.CertificateCredentialName.Trim();
                bool exists;
                lock (settings.CredentialsSyncRoot)
                {
                    exists = settings.Credentials.Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
                }
                if (!exists)
                    return $"WebDashboard.CertificateCredentialName '{name}' does not match a stored credential.";
            }
        }
        // A relative folder would resolve against whatever the process happens to be started from,
        // so the Modules folder has to be rooted. Blank is allowed and clears the setting.
        if (u.ModuleDirectory is { } moduleDir && !string.IsNullOrWhiteSpace(moduleDir)
            && !Path.IsPathRooted(moduleDir.Trim()))
            return "ModuleDirectory must be an absolute folder path (or blank to disable folder scanning).";
        if (u.Logging is { } lgPaths)
        {
            // Same reasoning for the folder-location settings: relative paths resolve against the
            // process' working directory. Blank restores the built-in default under the data root.
            if (!string.IsNullOrWhiteSpace(lgPaths.LogDirectory) && !Path.IsPathRooted(lgPaths.LogDirectory.Trim()))
                return "Logging.LogDirectory must be an absolute folder path (or blank for the default under the data directory).";
            if (!string.IsNullOrWhiteSpace(lgPaths.ApplicationDatabasePath)
                && (!Path.IsPathRooted(lgPaths.ApplicationDatabasePath.Trim())
                    || string.IsNullOrWhiteSpace(Path.GetDirectoryName(lgPaths.ApplicationDatabasePath.Trim()))))
                return "Logging.ApplicationDatabasePath must be a full file path including a directory (or blank for the default).";
        }
        return null;
    }

    private static void ApplySettings(AppSettings s, SettingsUpdate u, ProxyHostController controller)
    {
        if (u.ListenPort is { } lp) s.ListenPort = lp;
        if (u.ListenAddress is { } la) s.ListenAddress = la;
        if (u.AutoStartProxy is { } asp) s.AutoStartProxy = asp;
        if (u.StartWithDashboardOpen is { } swdo) s.StartWithDashboardOpen = swdo;
        if (u.RunAsAdministrator is { } raa) s.RunAsAdministrator = raa;
        if (u.MaxConcurrentRequests is { } mcr) s.MaxConcurrentRequests = mcr;
        if (u.MaxRequestBodyBytes is { } mrb) s.MaxRequestBodyBytes = mrb;
        if (u.MaxLogEntries is { } mle)
        {
            s.MaxLogEntries = mle;
            // Mirror the Windows GUI: resize every in-memory log queue immediately rather than
            // waiting for a restart to honor the new cap.
            controller.Stats.UpdateMaxEntries(mle);
            controller.McpStats.UpdateMaxEntries(mle);
            controller.NonProxiedStats.UpdateMaxEntries(mle);
            controller.WebStats.UpdateMaxEntries(mle);
        }
        if (u.EnableCors is { } cors) s.EnableCors = cors;
        // No validation: any value is acceptable, including blank (which Normalize turns into null).
        if (u.TeamCityVersion is { } tc) s.TeamCityVersion = string.IsNullOrWhiteSpace(tc) ? null : tc.Trim();
        if (u.OctopusVersion is { } op) s.OctopusVersion = string.IsNullOrWhiteSpace(op) ? null : op.Trim();
        if (u.CollectRequestDetails is { } crd) s.CollectRequestDetails = crd;
        if (u.CollectResponseDetails is { } csd) s.CollectResponseDetails = csd;
        if (u.DebugMode is { } dm) s.DebugMode = dm;
        if (u.UseIrTranslation is { } uir) s.UseIrTranslation = uir;
        if (u.HideHeartbeatLogs is { } hhl) s.HideHeartbeatLogs = hhl;
        if (u.CollectNonProxiedCategories is { } categories)
            s.CollectNonProxiedCategories = [.. categories.Select(c => Enum.Parse<NonProxiedCategory>(c))];
        if (u.EnableSseKeepAlive is { } sse) s.EnableSseKeepAlive = sse;
        if (u.SseKeepAliveIntervalSeconds is { } ssei) s.SseKeepAliveIntervalSeconds = ssei;
        if (u.HeartbeatIntervalSeconds is { } hbi) s.HeartbeatIntervalSeconds = hbi;
        if (u.CompactionFallbackContextTokens is { } cfct) s.CompactionFallbackContextTokens = cfct;
        if (u.MaxConcurrentCompactions is { } mcc) s.MaxConcurrentCompactions = mcc;
        if (u.CompactionTargetTokens is { } ctt) s.CompactionTargetTokens = ctt;
        if (u.CopilotCompactionModelName is { } ccmn) s.CopilotCompactionModelName = string.IsNullOrWhiteSpace(ccmn) ? null : ccmn.Trim();
        if (u.EnableCopilotCompactionRouting is { } eccr) s.EnableCopilotCompactionRouting = eccr;
        if (u.CompactionInstructionSetName is { } cinsn) s.CompactionInstructionSetName = string.IsNullOrWhiteSpace(cinsn) ? null : cinsn.Trim();
        if (u.EnableModelAutoDiscovery is { } emad) s.EnableModelAutoDiscovery = emad;
        if (u.ModelAutoDiscoveryIntervalSeconds is { } madi) s.ModelAutoDiscoveryIntervalSeconds = madi;
        if (u.ModelAutoDiscoveryOfflineMinutes is { } madm) s.ModelAutoDiscoveryOfflineMinutes = madm;
        if (u.ModelDiscoveryTimeoutSeconds is { } mdts) s.ModelDiscoveryTimeoutSeconds = mdts;
        if (u.EnablePerformanceSampling is { } eps)
        {
            s.EnablePerformanceSampling = eps;
            controller.PerfService.SetEnabled(eps);
        }
        if (u.EnableApiExplorer is { } eae) s.EnableApiExplorer = eae;
        if (u.EnableRegistrationApiSpec is { } eras) s.EnableRegistrationApiSpec = eras;
        if (u.EnableIncludeUsage is { } eiu) s.EnableIncludeUsage = eiu;
        if (u.AllowMultipleInstances is { } ami) s.AllowMultipleInstances = ami;
        if (u.ModuleDirectory is { } md) s.ModuleDirectory = string.IsNullOrWhiteSpace(md) ? null : md.Trim();

        if (u.WebDashboard is { } wd)
        {
            WebDashboardSettings target = s.WebDashboard;
            if (wd.Enabled is { } en) target.Enabled = en;
            if (wd.Port is { } p) target.Port = p;
            if (wd.ListenAddress is { } wla) target.ListenAddress = wla;
            if (wd.RequireLogin is { } rl) target.RequireLogin = rl;
            if (wd.Scheme is { } sch) target.Scheme = sch;
            if (wd.CertificateCredentialName is { } ccn) target.CertificateCredentialName = string.IsNullOrWhiteSpace(ccn) ? null : ccn.Trim();
            if (wd.CertificatePath is { } cp) target.CertificatePath = cp;
            if (wd.CertificatePassword is { } cpw) target.CertificatePassword = cpw;
        }

        if (u.ProxySecurity is { } ps)
        {
            if (ps.RequireApiKey is { } prak)
                s.ProxySecurity.RequireApiKey = prak;
            if (ps.MaxSelfIssuedKeyDays is { } maxDays)
                s.ProxySecurity.MaxSelfIssuedKeyDays = maxDays;
            if (ps.UnusedKeyRetentionDays is { } retention)
                s.ProxySecurity.UnusedKeyRetentionDays = retention;
        }

        if (u.Logging is { } lg)
        {
            if (lg.LogRetentionHours is { } lrh) s.Logging.LogRetentionHours = lrh;
            if (lg.MaxLogEntriesWithBodies is { } mleb) s.Logging.MaxLogEntriesWithBodies = mleb;
            if (!string.IsNullOrWhiteSpace(lg.MinimumLevel)) s.Logging.MinimumLevel = lg.MinimumLevel.Trim();
            if (!string.IsNullOrWhiteSpace(lg.HeartbeatMinimumLevel)) s.Logging.HeartbeatMinimumLevel = lg.HeartbeatMinimumLevel.Trim();
            if (lg.AppLogFileSizeLimitMb is { } als) s.Logging.AppLogFileSizeLimitMb = als;
            if (lg.AppLogRetainedFileCount is { } arc) s.Logging.AppLogRetainedFileCount = arc;
            // Both paths are consumed at startup (logger sink / database open), so the new value
            // only takes effect after a restart. Blank restores the default under the data root.
            if (lg.LogDirectory is { } ld)
                s.Logging.LogDirectory = string.IsNullOrWhiteSpace(ld) ? DataLayout.LogDirectory : ld.Trim();
            if (lg.ApplicationDatabasePath is { } adbp)
                s.Logging.ApplicationDatabasePath = string.IsNullOrWhiteSpace(adbp) ? string.Empty : adbp.Trim();
        }
    }

    /// <summary>
    /// Pushes the (post-<see cref="AppSettings.Normalize"/>) logging limits into the four in-memory
    /// statistics services, mirroring the Windows GUI's Logging save path so a change is honored
    /// immediately rather than after a restart. Called after Save() so the services receive the
    /// same clamped values that were persisted.
    /// </summary>
    private static void ApplyLoggingLimitsToServices(AppSettings s, ProxyHostController controller)
    {
        controller.Stats.UpdateRetentionHours(s.Logging.LogRetentionHours);
        controller.McpStats.UpdateRetentionHours(s.Logging.LogRetentionHours);
        controller.NonProxiedStats.UpdateRetentionHours(s.Logging.LogRetentionHours);
        controller.WebStats.UpdateRetentionHours(s.Logging.LogRetentionHours);

        controller.Stats.UpdateMaxEntriesWithBodies(s.Logging.MaxLogEntriesWithBodies);
        controller.McpStats.UpdateMaxEntriesWithBodies(s.Logging.MaxLogEntriesWithBodies);
        controller.NonProxiedStats.UpdateMaxEntriesWithBodies(s.Logging.MaxLogEntriesWithBodies);
        controller.WebStats.UpdateMaxEntriesWithBodies(s.Logging.MaxLogEntriesWithBodies);

        // The unused-key sweep reads its window from here too, so changing the retention period
        // takes effect without a restart (0 disables the timer entirely).
        controller.Access.UpdateKeyRetention(s.ProxySecurity.UnusedKeyRetentionDays);
    }
}