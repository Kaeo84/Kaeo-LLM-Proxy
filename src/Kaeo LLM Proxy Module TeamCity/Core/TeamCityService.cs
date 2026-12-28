using Kaeo.LlmProxy.Core.Modules;

namespace Kaeo.LlmProxy.Module.TeamCity.Core;

/// <summary>Why <c>ci_wait</c> stopped polling.</summary>
public enum TeamCityWaitStatus
{
    /// <summary>The build reached a terminal state (success, failure, cancellation or error).</summary>
    Completed,

    /// <summary>The caller's wait budget ran out while the build was still queued or running.</summary>
    TimedOut,

    /// <summary>The caller went away; the build itself is untouched.</summary>
    Cancelled,
}

/// <summary>The outcome of a <c>ci_wait</c> poll loop.</summary>
public sealed class TeamCityWaitOutcome
{
    public required TeamCityWaitStatus Status { get; init; }

    /// <summary>The build as last seen. Null when nothing matched the requested build.</summary>
    public TeamCityBuild? Build { get; init; }

    /// <summary>Number of REST requests the loop made.</summary>
    public int Polls { get; init; }

    public TimeSpan Elapsed { get; init; }
}

/// <summary>
/// Resolves configuration and credentials, then performs TeamCity operations. Every public call
/// re-reads settings so a change on the settings page applies to the next call.
/// </summary>
public sealed class TeamCityService
{
    internal const int FirstPollDelaySeconds = 2;
    internal const int MaxPollDelaySeconds = 15;

    private readonly TeamCityRepository _repository;
    private readonly ISecretProvider _secrets;
    private readonly Func<HttpMessageHandler?>? _handlerFactory;

    public TeamCityService(
        TeamCityRepository repository,
        ISecretProvider secrets,
        Func<HttpMessageHandler?>? handlerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(secrets);
        _repository = repository;
        _secrets = secrets;
        _handlerFactory = handlerFactory;
    }

    /// <summary>
    /// Loads settings, resolves the access token, and opens a client for one operation. On failure
    /// <paramref name="error"/> carries a message that names the credential but never its value.
    /// </summary>
    public bool TryPrepare(out TeamCityClient? client, out TeamCitySettings settings, out string error)
    {
        client = null;
        settings = TeamCitySettings.Default();
        error = string.Empty;

        try
        {
            settings = _repository.LoadSettings();
        }
        catch (Exception ex) when (ex is IOException or System.Data.Common.DbException)
        {
            Serilog.Log.Warning(ex, "TeamCity module could not read its settings.");
            error = "The TeamCity module's settings could not be read because the database is busy. Try again.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(settings.ServerUrl))
        {
            error = "The TeamCity module is not configured. Set the server URL, credential and default "
                + "project on the TeamCity settings page.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(settings.CredentialName))
        {
            error = "The TeamCity module has no credential selected. Choose the credential holding your "
                + "TeamCity access token on the settings page.";
            return false;
        }

        string? token;
        try
        {
            token = _secrets.ResolveSecret(settings.CredentialName);
        }
        catch (Exception ex) when (ex is IOException or System.Data.Common.DbException or InvalidOperationException)
        {
            Serilog.Log.Warning(ex, "TeamCity module could not resolve its credential.");
            error = $"The TeamCity credential '{settings.CredentialName}' could not be read from the credential store.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            error = $"The TeamCity credential '{settings.CredentialName}' is empty or no longer exists. "
                + "Store the access token under that name and try again.";
            return false;
        }

        try
        {
            client = new TeamCityClient(settings, token, _handlerFactory?.Invoke());
            return true;
        }
        catch (TeamCityException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Resolves a caller-supplied build name or id to a TeamCity build type id. When no build types
    /// have been configured the value is passed through untouched, so a known build type id works
    /// before the list has been populated.
    /// </summary>
    public string? ResolveBuildType(TeamCitySettings settings, string nameOrId, out string error)
    {
        error = string.Empty;
        string needle = (nameOrId ?? string.Empty).Trim();

        if (needle.Length == 0)
        {
            error = "A build name or build type id is required.";
            return null;
        }

        if (settings.BuildTypes.Count == 0) return needle;

        string? id = settings.BuildTypes
            .FirstOrDefault(b => b.Id.Equals(needle, StringComparison.OrdinalIgnoreCase))?.Id
            ?? settings.BuildTypes.FirstOrDefault(b => b.Name.Equals(needle, StringComparison.OrdinalIgnoreCase))?.Id;

        if (id is not null) return id;

        error = $"'{needle}' is not a build this module knows about. Known builds: "
            + string.Join(", ", settings.BuildTypes.Select(b => b.Name))
            + ". Add it on the TeamCity settings page, or pass its exact build type id.";
        return null;
    }

    /// <summary>The project to scope a call to: the caller's choice, else the configured default.</summary>
    public string ResolveProject(TeamCitySettings settings, string? project, out string error)
    {
        string candidate = string.IsNullOrWhiteSpace(project) ? settings.Project : project.Trim();
        if (candidate.Length == 0)
        {
            error = "No project was given and the TeamCity module has no default project configured.";
            return string.Empty;
        }

        error = string.Empty;
        return candidate;
    }

    // ── Operations ───────────────────────────────────────────────────────────

    public async Task<(TeamCityServerInfo Server, IReadOnlyList<TeamCityBuildTypeRef> BuildTypes)> GetStatusAsync(
        TeamCitySettings settings, TeamCityClient client, string project, CancellationToken cancellationToken)
    {
        TeamCityServerInfo server = await client.GetServerInfoAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<TeamCityBuildTypeRef> buildTypes =
            await client.GetBuildTypesAsync(project, cancellationToken).ConfigureAwait(false);
        return (server, buildTypes);
    }

    public Task<IReadOnlyList<TeamCityBuild>> GetRecentBuildsAsync(
        TeamCityClient client, string project, int count, CancellationToken cancellationToken)
        => client.GetBuildsAsync($"project:{project}", null, count, cancellationToken);

    public Task<IReadOnlyList<TeamCityBuild>> GetBuildHistoryAsync(
        TeamCityClient client, string buildTypeId, string? branch, int count, CancellationToken cancellationToken)
        => client.GetBuildsAsync($"buildType:{buildTypeId}", branch, count, cancellationToken);

    public Task<TeamCityBuild> GetBuildByIdAsync(TeamCityClient client, string id, CancellationToken cancellationToken)
        => client.GetBuildAsync(id, cancellationToken);

    public Task<IReadOnlyList<TeamCityQueuedBuild>> GetQueueAsync(
        TeamCityClient client, string project, CancellationToken cancellationToken)
        => client.GetQueueAsync(project, cancellationToken);

    public Task<TeamCityLogRead> GetLogAsync(
        TeamCityClient client, long buildId, int startLine, int endLine, string? search, int tailLines,
        CancellationToken cancellationToken)
        => client.GetLogAsync(buildId, startLine, endLine, search, tailLines, cancellationToken);

    public Task<IReadOnlyList<TeamCityArtifactEntry>> GetArtifactsAsync(
        TeamCityClient client, long buildId, string? path, int depth, int maxEntries,
        CancellationToken cancellationToken)
        => client.GetArtifactEntriesAsync(buildId, path, depth, maxEntries, cancellationToken);

    public Task<TeamCityArtifactContent> GetArtifactContentAsync(
        TeamCityClient client, long buildId, string path, CancellationToken cancellationToken)
        => client.GetArtifactContentAsync(buildId, path, cancellationToken);

    public Task<long> TriggerAsync(
        TeamCityClient client, string buildTypeId, string? comment,
        IReadOnlyDictionary<string, string>? properties, CancellationToken cancellationToken)
        => client.TriggerAsync(buildTypeId, comment, properties, cancellationToken);

    /// <summary>
    /// Polls one build until it reaches a terminal state, the budget runs out, or the caller
    /// cancels. Polls are cheap status reads; the interval backs off from 2s to 15s so a long wait
    /// does not hammer the server.
    /// </summary>
    /// <param name="maxSeconds">
    /// Requested budget, already clamped by the caller to the module's configured ceiling.
    /// </param>
    /// <param name="delayAsync">
    /// Injection point for the inter-poll delay so the loop is testable without real waiting.
    /// </param>
    /// <param name="now">
    /// Injection point for the clock, so a test can move time forward alongside the fake delay
    /// instead of spending real seconds proving the budget is honoured.
    /// </param>
    public async Task<TeamCityWaitOutcome> WaitAsync(
        TeamCityClient client,
        string? buildId,
        string? buildTypeId,
        string? branch,
        int maxSeconds,
        CancellationToken cancellationToken,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        Func<DateTimeOffset>? now = null)
    {
        Func<TimeSpan, CancellationToken, Task> delay = delayAsync is null
            ? static (span, token) => Task.Delay(span, token)
            : delayAsync;
        Func<DateTimeOffset> clock = now is null ? static () => DateTimeOffset.UtcNow : now;

        DateTimeOffset started = clock();
        TimeSpan budget = TimeSpan.FromSeconds(Math.Clamp(maxSeconds, 1, 24 * 60 * 60));
        int polls = 0;
        int delaySeconds = FirstPollDelaySeconds;
        TeamCityBuild? last = null;

        while (true)
        {
            try
            {
                last = buildId is not null
                    ? await client.GetBuildAsync(buildId, cancellationToken).ConfigureAwait(false)
                    : (await client.GetBuildsAsync($"buildType:{buildTypeId}", branch, 1, cancellationToken).ConfigureAwait(false))
                        .FirstOrDefault();
                polls++;
            }
            catch (OperationCanceledException)
            {
                return Done(TeamCityWaitStatus.Cancelled, last, polls, clock, started);
            }

            // No build matched at all: there is nothing to wait for, and saying so beats polling
            // an empty result until the budget runs out.
            if (last is null)
                return Done(TeamCityWaitStatus.Completed, null, polls, clock, started);

            if (last.IsTerminal)
                return Done(TeamCityWaitStatus.Completed, last, polls, clock, started);

            TimeSpan remaining = budget - (clock() - started);
            if (remaining <= TimeSpan.Zero)
                return Done(TeamCityWaitStatus.TimedOut, last, polls, clock, started);

            TimeSpan pause = TimeSpan.FromSeconds(Math.Min(delaySeconds, remaining.TotalSeconds));
            try
            {
                await delay(pause, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return Done(TeamCityWaitStatus.Cancelled, last, polls, clock, started);
            }

            delaySeconds = Math.Min(MaxPollDelaySeconds, delaySeconds + delaySeconds / 2);
        }
    }

    private static TeamCityWaitOutcome Done(
        TeamCityWaitStatus status, TeamCityBuild? build, int polls,
        Func<DateTimeOffset> clock, DateTimeOffset started)
        => new()
        {
            Status = status,
            Build = build,
            Polls = polls,
            Elapsed = clock() - started,
        };
}
