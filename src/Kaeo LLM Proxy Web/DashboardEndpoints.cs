using System.Globalization;
using System.Security.Claims;
using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Core.Modules;
using Kaeo.LlmProxy.Infrastructure.Modules;
using Kaeo.LlmProxy.Services;
using Kaeo.LlmProxy.Services.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;

namespace Kaeo.LlmProxy.Web;

/// <summary>
/// Maps the dashboard's JSON Minimal API endpoints. All routes are under <c>/api</c> and guarded
/// by the auth middleware in <see cref="WebDashboardHost"/>. No Razor, no postbacks — every
/// response is JSON consumed by the jQuery/AJAX front end (Phase 4).
/// </summary>
internal static partial class DashboardEndpoints
{
    // Serializes admin mutations (mappings/credentials/settings) against each other. The proxy
    // reads these collections on its own path; dashboard edits are infrequent control-plane ops.
    private static readonly object Sync = new();

    public static void MapAll(WebApplication app, AppSettings settings, ProxyHostController controller)
    {
        MapAuthentication(app, settings, controller);
        // /api/auth/me sits outside the auth gate so the login page can probe it; it resolves the
        // session itself and reports the caller's roles and capabilities so the front end can hide
        // controls the caller cannot use.
        app.MapGet("/api/auth/me", (HttpContext context) =>
        {
            bool signedIn = DashboardAuth.TryAuthorize(context, settings, controller.Database, controller.Access, out _);
            string roles = context.Items[DashboardAuth.RoleItemKey] as string ?? string.Empty;
            return Results.Json(new
            {
                role = roles,
                roles = DashboardRoles.Parse(roles)
                    .Select(key => new { key, label = DashboardRoles.Find(key)?.Label ?? key })
                    .ToList(),
                capabilities = DashboardRoles.CapabilityNames(roles),
                username = context.Items[DashboardAuth.UserNameItemKey]?.ToString(),
                // The caller's own user id lets the front end decide which list rows they may open
                // (detail is Admin-or-owner); it is their own id, not anyone else's.
                userId = DashboardAuth.ResolveUserId(context),
                loginRequired = settings.WebDashboard.RequireLogin,
                // Only a resolved session is told where the API documents live; the login page has
                // no use for the topology and must not be able to read it.
                explorers = signedIn ? BuildExplorerState(settings, controller, roles) : null,
            });
        });
        // The role vocabulary the user editor renders, so the UI can never offer a role the
        // endpoints would reject. Readable by any signed-in session; it exposes no user data.
        app.MapGet("/api/auth/roles", () => Results.Json(new
        {
            roles = DashboardRoles.All
                .Select(role => new
                {
                    key = role.Key,
                    label = role.Label,
                    description = role.Description,
                    capabilities = DashboardRoles.CapabilityNames(role.Capabilities),
                })
                .ToList(),
        }));
        MapStatus(app, settings, controller);
        MapProxy(app, controller);
        MapWebDashboard(app, controller);
        MapLogs(app, controller);
        MapObservability(app, controller);
        MapHeartbeat(app, controller);
        MapUsage(app, controller);
        MapStats(app, controller);
        MapTraffic(app, controller);
        MapMcp(app, controller);
        MapSettings(app, settings, controller);
        MapMappings(app, controller);
        MapFlows(app, settings, controller);
        MapStoredPrompts(app, controller);
        MapCredentials(app, controller);
        MapModules(app, settings, controller);
        MapUsers(app, controller);
        MapProfile(app, controller);
        MapTestConsole(app, settings, controller);
    }

    private static void MapStatus(WebApplication app, AppSettings settings, ProxyHostController controller)
    {
        app.MapGet("/api/status", (HttpContext context) => Results.Json(new
        {
            version = BuildInfo.VersionText,
            // Build identity for the dashboard's Build card: the auto-incremented version, when the
            // binaries were produced, when the listener last started, and whatever labels the
            // release pipeline stamped into settings.jsonc.
            build = new
            {
                version = BuildInfo.VersionText,
                informationalVersion = BuildInfo.InformationalVersion,
                buildNumber = BuildInfo.BuildNumber,
                builtUtc = BuildInfo.BuiltUtcText,
                proxyStartedUtc = controller.ProxyStartedAtUtc?.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                teamCityVersion = settings.TeamCityVersion,
                octopusVersion = settings.OctopusVersion,
            },
            proxy = new
            {
                isRunning = controller.Server.IsRunning,
                listenAddress = controller.Server.ListenAddress,
                listenPort = controller.Server.ListenPort,
                // When the listener last bound successfully; retained across a stop so a stopped
                // proxy still reports its last start.
                startedUtc = controller.ProxyStartedAtUtc?.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                // StartProxy never throws; a failed bind surfaces here so the dashboard can show it.
                error = controller.LastStartError,
            },
            mcp = new
            {
                isRunning = controller.McpServer.IsRunning,
                status = controller.McpServer.Status,
                endpointUrl = controller.McpServer.EndpointUrl,
                // The address actually bound (empty while stopped), so the Dashboard can show the
                // effective bind instead of leaving the user to guess from the endpoint URL.
                listenAddress = controller.McpServer.ListenAddress,
                listenPort = controller.McpServer.ListenPort,
            },
            modules = controller.ModuleHost.GetRegistryEntries().Select(e => new
            {
                id = e.Id,
                name = e.Name,
                moduleId = e.ModuleId,
                version = e.Version,
                isEnabled = e.IsEnabled,
                isRunning = RunningState(controller, e.Id),
                isLoaded = controller.ModuleHost.LoadedModules.Any(l => l.Entry.Id == e.Id),
                lastError = e.LastError,
            }).ToList(),
            // Failures the front end should shout about on every tab. Computed here so the alert
            // bar and the per-tab views can never disagree about what is broken.
            alerts = BuildAlerts(controller),
            dashboard = new
            {
                authMode = settings.WebDashboard.RequireLogin ? "login" : "open",
                scheme = settings.WebDashboard.Scheme,
                isRunning = controller.WebDashboard.IsRunning,
                url = controller.WebDashboard.Url,
                status = controller.WebDashboard.Status,
                listenAddress = controller.WebDashboard.ListenAddress,
                listenPort = controller.WebDashboard.ListenPort,
                requireLogin = settings.WebDashboard.RequireLogin,
                certificateCredentialName = settings.WebDashboard.CertificateCredentialName,
                canControl = controller.WebDashboard.CanControl,
                error = controller.WebDashboard.LastError,
            },
            // Sampled by PerformanceService on the same interval as the Windows dashboard, so the
            // two views agree. Zeroes until the first sample lands.
            performance = new
            {
                cpuPercent = Math.Round(controller.PerfService.CpuPercent, 1),
                memoryMb = Math.Round(controller.PerfService.MemoryMb, 1),
                gen2Collections = controller.PerfService.Gen2Collections,
                lohMb = Math.Round(controller.PerfService.LohMb, 1),
                // File sizes rather than sampled metrics, so the storage rows still read correctly
                // when performance sampling is disabled.
                storage = controller.Database.GetStorageInfo(),
            },
            // Which database this instance is actually writing to. Each build output resolves its
            // own file, so two launches (or a portable copy) can silently diverge — surfacing the
            // path here makes that mismatch visible instead of looking like lost edits.
            databasePath = controller.Database.DatabasePath,
            databaseDegraded = controller.Database.IsDegraded,
            // Repeated here as well as on /api/auth/me because this is the payload the Dashboard
            // polls: a document toggled in the Windows app appears without a page reload.
            explorers = BuildExplorerState(
                settings,
                controller,
                context.Items[DashboardAuth.RoleItemKey] as string ?? string.Empty),
        }));
    }

    /// <summary>
    /// Which API documents this instance publishes, and where. The proxy and MCP explorers listen
    /// on their own ports, so the browser rebuilds those absolute URLs from the address it used to
    /// reach the dashboard; only the registration document shares the dashboard's origin.
    /// <para>
    /// The registration entry is reported as disabled unless the caller holds
    /// <see cref="DashboardCapability.ViewRegistration"/>, so a role that could not read the
    /// document is not told it exists.
    /// </para>
    /// </summary>
    private static object BuildExplorerState(AppSettings settings, ProxyHostController controller, string roles)
    {
        McpServerSettings mcpSettings = controller.McpServer.LoadSettings();
        return new
        {
            proxy = new
            {
                enabled = settings.EnableApiExplorer,
                listenAddress = settings.ListenAddress,
                listenPort = settings.ListenPort,
                scalarPath = EndpointPaths.Scalar,
                specPath = EndpointPaths.OpenApiSpec,
            },
            mcp = new
            {
                enabled = mcpSettings.EnableApiExplorer,
                // The configured endpoint, not the live one: the service reports an empty address and
                // port 0 until it starts, which would hide the links on a server that is merely
                // stopped. The card marks a stopped server instead of dropping the link.
                listenAddress = mcpSettings.ListenAddress,
                listenPort = mcpSettings.ListenPort,
                scalarPath = McpServerHost.ScalarPath,
                specPath = McpServerHost.SpecPath,
            },
            registration = new
            {
                enabled = settings.EnableRegistrationApiSpec
                    && DashboardRoles.HasCapability(roles, DashboardCapability.ViewRegistration),
                path = RegistrationApiSpec.Path,
            },
        };
    }

    private static void MapProxy(WebApplication app, ProxyHostController controller)
    {
        app.MapPost("/api/proxy/start", () =>
        {
            controller.StartProxy();
            return Results.Json(new { isRunning = controller.Server.IsRunning, error = controller.LastStartError });
        });

        app.MapPost("/api/proxy/stop", async () =>
        {
            await controller.Server.StopAsync();
            return Results.Json(new { isRunning = controller.Server.IsRunning, error = (string?)null });
        });

        // Stop-then-start on the configured endpoint. The dashboard runs on its own port, so
        // restarting the proxy listener never interrupts the page that asked for it.
        app.MapPost("/api/proxy/restart", async () =>
        {
            await controller.RestartProxyAsync();
            return Results.Json(new { isRunning = controller.Server.IsRunning, error = controller.LastStartError });
        });
    }

    private static void MapWebDashboard(WebApplication app, ProxyHostController controller)
    {
        // The dashboard's own Stop/Restart must not tear the listener down inside the request it
        // is currently answering, so the response is returned first and the work is deferred.
        app.MapPost("/api/webdashboard/start", async () =>
        {
            await controller.WebDashboard.StartAsync(forceStart: true);
            return Results.Json(WebDashboardState(controller));
        });

        app.MapPost("/api/webdashboard/stop", () =>
        {
            controller.WebDashboard.StopAfter(TimeSpan.FromMilliseconds(300));
            return Results.Json(new
            {
                isRunning = true,
                status = "Stopping",
                message = "The web dashboard is shutting down; this page will stop responding.",
            });
        });

        app.MapPost("/api/webdashboard/restart", () =>
        {
            controller.WebDashboard.RestartAfter(TimeSpan.FromMilliseconds(300));
            return Results.Json(new
            {
                isRunning = true,
                status = "Restarting",
                message = "The web dashboard is restarting; this page will reconnect shortly.",
            });
        });
    }

    private static object WebDashboardState(ProxyHostController controller) => new
    {
        isRunning = controller.WebDashboard.IsRunning,
        status = controller.WebDashboard.Status,
        url = controller.WebDashboard.Url,
        error = controller.WebDashboard.LastError,
    };

    private static void MapLogs(WebApplication app, ProxyHostController controller)
    {
        // Two modes sharing an insertion-sequence cursor (RequestLog has no numeric id, and its
        // Timestamp is stamped when the request STARTED, so it cannot page a log that is appended
        // when the request FINISHED):
        //  - `after` omitted: a database page - the newest `limit` entries matching the filters
        //    (the full retention window, not just the in-memory queue), newest first, with the
        //    current sequence as the cursor for the polls that follow. With `before` (a row's
        //    PageCursor) the page continues into older history instead, which is how the web GUI's
        //    infinite scroll walks the log without OFFSET paging.
        //  - `after` supplied: incremental poll of the in-memory window - entries added after that
        //    sequence, in arrival order.
        // The filter parameters (search/model/status/client/from/to) are evaluated server-side in
        // BOTH modes - see LogQueryFilter - so scrolling into history and live polling agree on
        // what a filter means, and the client never has to hold the whole log to search it.
        // Admin and BrowseLogs sessions see every user's traffic in the list; every other role is
        // limited to requests attributed to the signed-in user (via API key), matching what Read
        // Only has always shown. Detail stays Admin-or-owner regardless (see /api/logs/detail).
        app.MapGet("/api/logs", (HttpContext context, string? source, long? after, int? limit, string? before, string? search, string? model, string? status, string? client, string? from, string? to) =>
        {
            bool fullVisibility = DashboardAuth.IsAdmin(context)
                || DashboardAuth.Can(context, DashboardCapability.BrowseLogs);
            int? callerId = int.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out int parsedId)
                ? parsedId
                : null;
            if (!fullVisibility && callerId is null)
                return Results.Json(new { error = "Sign in with a dashboard username and password." }, statusCode: StatusCodes.Status401Unauthorized);
            int? filterUserId = fullVisibility ? null : callerId;

            int take = Math.Clamp(limit ?? 100, 1, 1000);
            StatisticsService stats = StatsForSource(controller, source);
            Dictionary<int, string> aliases = BuildRequestorAliases(controller.Database.LoadProxyUsers());
            LogQueryFilter filter = BuildLogFilter(search, model, status, client, from, to, aliases);

            if (after is null)
            {
                // Read the cursor BEFORE querying the database, so an entry that lands while the
                // query runs is still newer than the cursor and gets polled in. The one gap this
                // leaves is an entry that is in memory but not yet flushed by the persistence
                // channel when the cursor is read; that window is the channel's flush latency and
                // the row still appears on the next full reload.
                long highWater = stats.CurrentLogSequence;
                try
                {
                    IReadOnlyList<RequestLog> recent = controller.Database.QueryPage(take, LogSourceFor(source), filterUserId, filter, before);
                    foreach (RequestLog entry in recent)
                        AttachDerivedFields(entry, aliases);
                    return Results.Json(new { entries = recent, nextAfter = highWater });
                }
                catch (Exception ex) when (ex is IOException or SqliteException)
                {
                    Serilog.Log.Warning(ex, "Log query failed");
                    return Results.Json(new { error = "Log data is temporarily unavailable." }, statusCode: StatusCodes.Status503ServiceUnavailable);
                }
            }

            long cursor = after.Value;
            List<RequestLog> entries = stats.GetRecentLogs()
                .Where(e => e.LogSequence > cursor && (filterUserId is null || e.UserId == filterUserId) && filter.Matches(e))
                .OrderBy(e => e.LogSequence)
                .Take(take)
                .ToList();

            foreach (RequestLog entry in entries)
                AttachDerivedFields(entry, aliases);

            long next = entries.Count > 0 ? entries[^1].LogSequence : cursor;
            return Results.Json(new { entries, nextAfter = next });
        });

        // Full bodies/headers for the detail view, loaded on demand from the store. Read Only
        // callers get 404 for entries that are not theirs (no existence leak).
        app.MapGet("/api/logs/detail", (HttpContext context, string? source, string? timestamp) =>
        {
            if (!DateTime.TryParse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime parsed))
                return Results.Json(new { error = "timestamp must be an ISO 8601 date/time." }, statusCode: StatusCodes.Status400BadRequest);

            bool fullVisibility = DashboardAuth.IsAdmin(context);
            int? callerId = int.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out int parsedId)
                ? parsedId
                : null;
            if (!fullVisibility && callerId is null)
                return Results.Json(new { error = "Sign in with a dashboard username and password." }, statusCode: StatusCodes.Status401Unauthorized);

            try
            {
                RequestLog? full = controller.Database.LoadFullLogEntry(parsed.ToLocalTime(), LogSourceFor(source));
                if (full is null || (!fullVisibility && full.UserId != callerId))
                    return Results.Json(new { error = "Log entry not found." }, statusCode: StatusCodes.Status404NotFound);
                AttachDerivedFields(full, BuildRequestorAliases(controller.Database.LoadProxyUsers()));
                return Results.Json(full);
            }
            catch (Exception ex) when (ex is IOException or SqliteException)
            {
                Serilog.Log.Warning(ex, "Log detail query failed");
                return Results.Json(new { error = "Log data is temporarily unavailable." }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });
    }

    private static LogSource LogSourceFor(string? source) => source?.ToLowerInvariant() switch
    {
        "mcp" => LogSource.Mcp,
        "nonproxied" or "non-proxied" => LogSource.NonProxied,
        "web" => LogSource.Web,
        _ => LogSource.Proxy,
    };

    /// <summary>
    /// Translates the /api/logs filter parameters into a <see cref="LogQueryFilter"/>. Unknown
    /// status or client values are ignored rather than rejected, so a stale bookmarked URL still
    /// loads. The search term is additionally resolved against the requestor aliases: the Requestor
    /// column is derived from user emails at read time, so the database matches it through the
    /// pre-resolved user-id list instead of a column.
    /// </summary>
    private static LogQueryFilter BuildLogFilter(
        string? search,
        string? model,
        string? status,
        string? client,
        string? from,
        string? to,
        IReadOnlyDictionary<int, string> aliases)
    {
        string? term = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        return new LogQueryFilter
        {
            Search = term,
            RequestorUserIds = term is null
                ? []
                : [.. aliases.Where(kv => kv.Value.Contains(term, StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Key)],
            Model = string.IsNullOrWhiteSpace(model) ? null : model.Trim(),
            Status = status?.Trim().ToLowerInvariant() switch
            {
                "success" => RequestStatus.Success,
                "error" => RequestStatus.Error,
                "cancelled" => RequestStatus.Cancelled,
                _ => null,
            },
            // Canonicalised against the known tag list: an unrecognised value becomes null (no
            // client criterion) instead of flowing into a SQL fragment or an equality check.
            Client = ClientTag.Canonical(client),
            FromUtc = ParseFilterDateTime(from),
            ToUtc = ParseFilterDateTime(to),
        };
    }

    private static DateTime? ParseFilterDateTime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (!DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime parsed))
            return null;

        // datetime-local inputs carry no zone; the dashboard displays server-local time, so an
        // unspecified kind is read as local.
        if (parsed.Kind == DateTimeKind.Unspecified)
            parsed = DateTime.SpecifyKind(parsed, DateTimeKind.Local);
        return parsed.ToUniversalTime();
    }

    /// <summary>User id → the local part of their email address (the reference shown in the
    /// Requests view). Users without an email are omitted, so their entries show blank.</summary>
    private static Dictionary<int, string> BuildRequestorAliases(IEnumerable<ProxyUser> users)
    {
        Dictionary<int, string> aliases = [];
        foreach (ProxyUser user in users)
        {
            string? alias = EmailLocalPart(user.Email);
            if (alias is not null)
                aliases[user.Id] = alias;
        }
        return aliases;
    }

    private static string? EmailLocalPart(string? email)
    {
        string value = email?.Trim() ?? string.Empty;
        int at = value.IndexOf('@');
        string local = at >= 0 ? value[..at] : value;
        return local.Length == 0 ? null : local;
    }

    private static void AttachDerivedFields(RequestLog entry, IReadOnlyDictionary<int, string> aliases)
    {
        entry.Requestor = entry.UserId is int userId && aliases.TryGetValue(userId, out string? alias)
            ? alias
            : null;
        entry.ClientTag = ClientTag.Classify(entry.UserAgent);
    }

    private static void MapStats(WebApplication app, ProxyHostController controller)
    {
        app.MapGet("/api/stats", () => Results.Json(new
        {
            proxy = SourceStats(controller.Stats),
            mcp = SourceStats(controller.McpStats),
            nonProxied = SourceStats(controller.NonProxiedStats),
            web = SourceStats(controller.WebStats),
            // Live completion counts for the Recent Traffic card. Seeded entries predate the
            // window, so these measure activity since startup, not history.
            recent = new
            {
                proxy = RecentCounts(controller.Stats),
                mcp = RecentCounts(controller.McpStats),
                nonProxied = RecentCounts(controller.NonProxiedStats),
                web = RecentCounts(controller.WebStats),
            },
        }));
    }

    private static object RecentCounts(StatisticsService stats)
    {
        (int last30Seconds, int lastMinute, int last5Minutes) = stats.GetRecentRequestCounts();
        return new { last30Seconds, lastMinute, last5Minutes };
    }

    /// <summary>Window the Traffic table covers: the last 12 hours of persisted requests.</summary>
    private const int TrafficWindowHours = 12;

    /// <summary>
    /// Database-backed traffic totals for the dashboard's Traffic table. Unlike /api/stats —
    /// whose in-memory counters are seeded from only the most recent rows and so under-report
    /// after a restart — this aggregates every persisted row inside the window, per source.
    /// </summary>
    private static void MapTraffic(WebApplication app, ProxyHostController controller)
    {
        app.MapGet("/api/traffic", () =>
        {
            DateTime fromUtc = DateTime.UtcNow.AddHours(-TrafficWindowHours);
            IReadOnlyList<TrafficSummaryRow> rows = controller.Database.QueryTrafficSummary(fromUtc);
            return Results.Json(new
            {
                windowHours = TrafficWindowHours,
                fromUtc,
                sources = rows.Select(r => new
                {
                    source = r.Source switch
                    {
                        LogSource.Mcp => "mcp",
                        LogSource.NonProxied => "nonProxied",
                        LogSource.Web => "web",
                        _ => "proxy",
                    },
                    requests = r.Requests,
                    errors = r.Errors,
                    promptTokens = r.PromptTokens,
                    completionTokens = r.CompletionTokens,
                    totalTokens = r.TotalTokens,
                    averageDurationMs = Math.Round(r.AverageDurationMs, 1),
                    averagePromptTokensPerSecond = Math.Round(r.AveragePromptTokensPerSecond, 1),
                    averageCompletionTokensPerSecond = Math.Round(r.AverageCompletionTokensPerSecond, 1),
                }).ToList(),
            });
        });
    }

    private static void MapMcp(WebApplication app, ProxyHostController controller)
    {
        app.MapGet("/api/mcp", () =>
        {
            McpServerService mcp = controller.McpServer;
            McpServerSettings s = mcp.LoadSettings();
            return Results.Json(new
            {
                isRunning = mcp.IsRunning,
                status = mcp.Status,
                listenAddress = mcp.ListenAddress,
                listenPort = mcp.ListenPort,
                endpointUrl = mcp.EndpointUrl,
                settings = new
                {
                    enabled = s.Enabled,
                    listenAddress = s.ListenAddress,
                    listenPort = s.ListenPort,
                    enableApiExplorer = s.EnableApiExplorer,
                    collectRequestDetails = s.CollectRequestDetails,
                    collectResponseDetails = s.CollectResponseDetails,
                },
                toolModules = controller.ModuleHost.LoadedModules
                    .Where(l => l.Module is IMcpToolModule)
                    .Select(l => new { id = l.Entry.Id, name = l.Entry.Name })
                    .ToList(),
            });
        });

        // The dashboard and the MCP server live in the same process, so these drive the exact
        // instance the proxy exposes. Start forces the listener up even when the persisted Enabled
        // flag is off — an explicit Start click is a stronger signal than the saved default.
        app.MapPost("/api/mcp/start", async () =>
        {
            await controller.McpServer.StartAsync(forceStart: true);
            return Results.Json(McpState(controller));
        });

        app.MapPost("/api/mcp/stop", async () =>
        {
            await controller.McpServer.StopAsync();
            return Results.Json(McpState(controller));
        });

        app.MapPost("/api/mcp/restart", async () =>
        {
            await controller.McpServer.RestartAsync();
            return Results.Json(McpState(controller));
        });

        // Persisted MCP settings (enable, listen endpoint, API explorer, body capture). The run
        // state is preserved across the change: a running server restarts to pick up the new
        // settings, a stopped server only starts when it is enabled. This deliberately does not
        // call ApplySettingsAsync, which would stop a server that was force-started while its
        // persisted Enabled flag is off.
        app.MapPut("/api/mcp/settings", async (HttpContext context, McpSettingsUpdate update) =>
        {
            if (update.ListenPort is { } port && (port < McpServerSettings.MinPort || port > McpServerSettings.MaxPort))
            {
                return Results.Json(new { error = $"Listen port must be between {McpServerSettings.MinPort} and {McpServerSettings.MaxPort}." }, statusCode: 400);
            }

            McpServerService mcp = controller.McpServer;
            bool wasRunning = mcp.IsRunning;
            McpServerSettings s;
            lock (Sync)
            {
                s = mcp.LoadSettings();
                if (update.Enabled is { } enabled) s.Enabled = enabled;
                if (update.ListenAddress is { } address)
                {
                    string trimmed = address.Trim();
                    if (trimmed.Length == 0)
                        return Results.Json(new { error = "Listen address cannot be empty." }, statusCode: 400);
                    s.ListenAddress = trimmed;
                }
                if (update.ListenPort is { } validPort) s.ListenPort = validPort;
                if (update.EnableApiExplorer is { } explorer) s.EnableApiExplorer = explorer;
                if (update.CollectRequestDetails is { } requestDetails) s.CollectRequestDetails = requestDetails;
                if (update.CollectResponseDetails is { } responseDetails) s.CollectResponseDetails = responseDetails;
                mcp.SaveSettings(s);
            }

            if (wasRunning)
                await mcp.RestartAsync();
            else if (s.Enabled)
                await mcp.StartAsync();

            return Results.Json(McpState(controller));
        });
    }

    /// <summary>
    /// Collects the conditions that deserve the dashboard's top-of-page alert bar: a proxy listener
    /// that failed to bind, an MCP server whose start failed, and any enabled module that is
    /// installed but refused to load. Deliberate stops stay silent — the MCP server reports
    /// "Stopped"/"Disabled" in those cases, and a stopped proxy has no start error.
    /// </summary>
    private static List<object> BuildAlerts(ProxyHostController controller)
    {
        List<object> alerts = new();

        if (!string.IsNullOrWhiteSpace(controller.LastStartError))
        {
            alerts.Add(new
            {
                id = "proxy",
                kind = "proxy",
                severity = "error",
                title = "Proxy listener failed to start",
                detail = controller.LastStartError,
            });
        }

        string mcpStatus = controller.McpServer.Status ?? string.Empty;
        if (!controller.McpServer.IsRunning && mcpStatus.StartsWith("Failed", StringComparison.OrdinalIgnoreCase))
        {
            alerts.Add(new
            {
                id = "mcp",
                kind = "mcp",
                severity = "error",
                title = "MCP server is not running",
                detail = mcpStatus,
            });
        }

        // LastError is cleared whenever a module loads successfully, so anything still carrying one
        // is a module the operator enabled that the proxy could not start. The stored text is the
        // operator-facing headline from ModuleLoadDiagnostics followed by the raw exception; the bar
        // shows the first line inline and folds the rest, so the whole text goes into the detail.
        foreach (ModuleRegistryEntry entry in controller.ModuleHost.GetRegistryEntries())
        {
            if (!entry.IsEnabled || string.IsNullOrWhiteSpace(entry.LastError))
                continue;

            string text = entry.LastError.Trim();
            string label = string.IsNullOrWhiteSpace(entry.Name)
                ? (string.IsNullOrWhiteSpace(entry.ModuleId) ? "unknown" : entry.ModuleId)
                : entry.Name;

            alerts.Add(new
            {
                id = "module-" + entry.Id,
                kind = "module",
                severity = "error",
                title = $"Module {label} failed to load" +
                    (string.IsNullOrWhiteSpace(entry.Version) ? string.Empty : $" (v{entry.Version})"),
                detail = text,
            });
        }

        return alerts;
    }

    private static object McpState(ProxyHostController controller) => new
    {
        isRunning = controller.McpServer.IsRunning,
        status = controller.McpServer.Status,
        endpointUrl = controller.McpServer.EndpointUrl,
        listenAddress = controller.McpServer.ListenAddress,
        listenPort = controller.McpServer.ListenPort,
    };

    private static object SourceStats(StatisticsService stats) => new
    {
        totalRequests = stats.TotalRequests,
        totalErrors = stats.TotalErrors,
        totalPromptTokens = stats.TotalPromptTokens,
        totalCompletionTokens = stats.TotalCompletionTokens,
        requestsPerSecond = stats.RequestsPerSecond,
    };

    private static StatisticsService StatsForSource(ProxyHostController controller, string? source)
        => source?.ToLowerInvariant() switch
        {
            "mcp" => controller.McpStats,
            "nonproxied" or "non-proxied" => controller.NonProxiedStats,
            "web" => controller.WebStats,
            _ => controller.Stats,
        };

    private static bool RunningState(ProxyHostController controller, int id)
        => controller.ModuleHost.LoadedModules.FirstOrDefault(l => l.Entry.Id == id)?.Module is IRunnableModule r && r.IsRunning;
}