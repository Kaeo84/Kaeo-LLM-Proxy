using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Kaeo.LlmProxy.Module.TeamCity.Core;

/// <summary>
/// The outcome a caller sees for a build or a whole project. TeamCity's own vocabulary
/// (<c>state</c> + <c>status</c> + <c>running</c> + <c>cancelled</c>) is collapsed into this so a
/// model has one thing to reason about instead of four interacting fields.
/// </summary>
public enum TeamCityResult
{
    Unknown,
    Success,
    Failure,
    Running,
    Queued,
    Cancelled,
    Error,
    Paused,
}

/// <summary>A build as TeamCity reports it, reduced to the fields a caller actually reads.</summary>
public sealed class TeamCityBuild
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("buildTypeId")]
    public string BuildTypeId { get; set; } = string.Empty;

    [JsonPropertyName("state")]
    public string? State { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("running")]
    public bool Running { get; set; }

    [JsonPropertyName("cancelled")]
    public bool Cancelled { get; set; }

    [JsonPropertyName("personal")]
    public bool Personal { get; set; }

    [JsonPropertyName("branchName")]
    public string? BranchName { get; set; }

    [JsonPropertyName("statusText")]
    public string? StatusText { get; set; }

    [JsonPropertyName("webUrl")]
    public string? WebUrl { get; set; }

    [JsonPropertyName("queueDate")]
    public string? QueueDate { get; set; }

    [JsonPropertyName("startDate")]
    public string? StartDate { get; set; }

    [JsonPropertyName("finishDate")]
    public string? FinishDate { get; set; }

    [JsonPropertyName("buildType")]
    public TeamCityBuildTypeRef? BuildTypeRef { get; set; }

    /// <summary>The build type's display name when the response carried it, else the id.</summary>
    [JsonIgnore]
    public string BuildTypeName => string.IsNullOrWhiteSpace(BuildTypeRef?.Name) ? BuildTypeId : BuildTypeRef!.Name;

    /// <summary>The single result this build maps to.</summary>
    [JsonIgnore]
    public TeamCityResult Result => TeamCityResultMapper.Map(State, Status, Running, Cancelled);

    /// <summary>True once the build has left the queue and will not change state again.</summary>
    [JsonIgnore]
    public bool IsTerminal => Result is TeamCityResult.Success or TeamCityResult.Failure
        or TeamCityResult.Cancelled or TeamCityResult.Error;
}

/// <summary>Build type identity as embedded in a build or queue entry.</summary>
public sealed class TeamCityBuildTypeRef
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("projectName")]
    public string? ProjectName { get; set; }

    /// <summary>Last recorded status, carried on the build type itself in a buildTypes listing.</summary>
    [JsonPropertyName("status")]
    public string? Status { get; set; }

    /// <summary>True while this build type has a build in progress.</summary>
    [JsonPropertyName("building")]
    public bool Building { get; set; }

    [JsonPropertyName("statusText")]
    public string? StatusText { get; set; }
}

/// <summary>One row of <c>GET /app/rest/buildTypes</c> — the list a project's builds are named from.</summary>
public sealed class TeamCityBuildTypeList
{
    [JsonPropertyName("buildType")]
    public List<TeamCityBuildTypeRef> BuildTypes { get; set; } = [];
}

/// <summary>Envelope for a builds collection.</summary>
public sealed class TeamCityBuildList
{
    [JsonPropertyName("build")]
    public List<TeamCityBuild> Builds { get; set; } = [];
}

/// <summary>
/// Envelope for an artifact collection. The older <c>entries</c> endpoint named the array
/// <c>entry</c>; the 2026.x <c>children</c> endpoint names it <c>file</c> even for directories.
/// </summary>
public sealed class TeamCityArtifactEntryList
{
    [JsonPropertyName("entry")]
    public List<TeamCityArtifactEntry> Entries { get; set; } = [];

    [JsonPropertyName("file")]
    public List<TeamCityArtifactEntry> Files { get; set; } = [];

    /// <summary>Whichever array the endpoint used.</summary>
    [JsonIgnore]
    public IReadOnlyList<TeamCityArtifactEntry> All => Entries.Count > 0 ? Entries : Files;
}

/// <summary>Envelope for the build queue collection.</summary>
public sealed class TeamCityQueueList
{
    [JsonPropertyName("build")]
    public List<TeamCityQueuedBuild> Builds { get; set; } = [];
}

/// <summary>One entry in <c>GET /app/rest/buildQueue</c>, including why it is waiting.</summary>
public sealed class TeamCityQueuedBuild
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("state")]
    public string? State { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("running")]
    public bool Running { get; set; }

    [JsonPropertyName("cancelled")]
    public bool Cancelled { get; set; }

    [JsonPropertyName("branchName")]
    public string? BranchName { get; set; }

    [JsonPropertyName("buildType")]
    public TeamCityBuildTypeRef? BuildTypeRef { get; set; }

    [JsonPropertyName("waitingReason")]
    public TeamCityWaitingReason? WaitingReason { get; set; }

    [JsonPropertyName("startDate")]
    public string? StartDate { get; set; }

    [JsonIgnore]
    public string BuildTypeId => BuildTypeRef?.Id ?? string.Empty;

    [JsonIgnore]
    public string BuildTypeName => string.IsNullOrWhiteSpace(BuildTypeRef?.Name) ? BuildTypeId : BuildTypeRef!.Name;

    [JsonIgnore]
    public TeamCityResult Result => TeamCityResultMapper.Map(State, Status, Running, Cancelled);

    /// <summary>Human-readable reason the build is sitting in the queue, if TeamCity gave one.</summary>
    [JsonIgnore]
    public string? WaitingText => WaitingReason?.Text;
}

/// <summary>TeamCity's <c>waitingReason</c> object.</summary>
public sealed class TeamCityWaitingReason
{
    [JsonPropertyName("text")]
    public string? Text { get; set; }
}

/// <summary>Server identification from <c>GET /app/rest/server</c>.</summary>
public sealed class TeamCityServerInfo
{
    [JsonPropertyName("version")]
    public string? Version { get; set; }

    [JsonPropertyName("versionMajor")]
    public string? VersionMajor { get; set; }

    [JsonPropertyName("buildNumber")]
    public string? BuildNumber { get; set; }

    [JsonPropertyName("currentNodeName")]
    public string? NodeName { get; set; }
}

/// <summary>
/// Maps TeamCity's separate <c>state</c>/<c>status</c>/<c>running</c>/<c>cancelled</c> fields onto a
/// single <see cref="TeamCityResult"/>. Kept separate from the models so the mapping is directly
/// testable without a server.
/// </summary>
public static class TeamCityResultMapper
{
    public static TeamCityResult Map(string? state, string? status, bool running, bool cancelled)
    {
        string s = (state ?? string.Empty).Trim();
        string st = (status ?? string.Empty).Trim();

        if (cancelled) return TeamCityResult.Cancelled;

        if (s.Equals("queued", StringComparison.OrdinalIgnoreCase)) return TeamCityResult.Queued;
        if (s.Equals("unknown", StringComparison.OrdinalIgnoreCase)) return TeamCityResult.Unknown;

        if (running || s.Equals("running", StringComparison.OrdinalIgnoreCase))
        {
            // A paused build is still "running" in TeamCity but is waiting on a human, so it needs
            // its own value — a caller polling for progress should not think it is advancing.
            return st.Equals("PAUSED", StringComparison.OrdinalIgnoreCase)
                ? TeamCityResult.Paused
                : TeamCityResult.Running;
        }

        if (st.Equals("SUCCESS", StringComparison.OrdinalIgnoreCase)) return TeamCityResult.Success;
        if (st.Equals("FAILURE", StringComparison.OrdinalIgnoreCase)) return TeamCityResult.Failure;
        if (st.Equals("ERROR", StringComparison.OrdinalIgnoreCase)) return TeamCityResult.Error;
        if (st.Equals("UNKNOWN", StringComparison.OrdinalIgnoreCase)) return TeamCityResult.Unknown;

        // "finished" with a status we do not recognise: report it rather than guess success.
        return TeamCityResult.Unknown;
    }
}

/// <summary>
/// One node in a build's artifact tree. TeamCity reports files and directories with the same
/// shape, so <see cref="IsDirectory"/> is what tells a caller whether to descend.
/// </summary>
public sealed class TeamCityArtifactEntry
{
    private string _path = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public string? Version { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("modificationTime")]
    public string? ModificationTime { get; set; }

    /// <summary>Download link reported by the 2026.x children endpoint; absent for directories.</summary>
    [JsonPropertyName("content")]
    public TeamCityArtifactLink? Content { get; set; }

    /// <summary>Sub-directory listing link reported by the 2026.x children endpoint; absent for files.</summary>
    [JsonPropertyName("children")]
    public TeamCityArtifactLink? Children { get; set; }

    /// <summary>
    /// True for a folder. The older endpoint marked these <c>DIR</c>; the 2026.x children endpoint
    /// omits the type entirely and distinguishes them by offering <c>children</c> without <c>content</c>.
    /// </summary>
    [JsonIgnore]
    public bool IsDirectory => string.Equals(Type, "DIR", StringComparison.OrdinalIgnoreCase)
        || (Type is null && Children?.Href is not null && Content?.Href is null);

    /// <summary>
    /// Path relative to the artifact root. The server only reports <see cref="Name"/>, so a
    /// recursive listing fills this in; a single-directory listing leaves it equal to the name.
    /// </summary>
    [JsonIgnore]
    public string Path
    {
        get => string.IsNullOrWhiteSpace(_path) ? Name : _path;
        set => _path = value;
    }

    /// <summary>Human-readable size. A directory has no meaningful size of its own.</summary>
    [JsonIgnore]
    public string DescribedSize => IsDirectory ? "dir" : FormatBytes(Size);

    /// <summary>Renders a byte count with a binary unit suffix, for tool output.</summary>
    internal static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";

        string[] units = ["KB", "MB", "GB", "TB"];
        double value = bytes;
        int unit = -1;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return FormattableString.Invariant($"{value:0.#} {units[unit]}");
    }
}

/// <summary>A link node (<c>content</c> / <c>children</c>) on an artifact entry.</summary>
public sealed class TeamCityArtifactLink
{
    [JsonPropertyName("href")]
    public string? Href { get; set; }

    [JsonPropertyName("hrefType")]
    public string? HrefType { get; set; }
}

/// <summary>
/// One read of a build log. The module reads at most the configured byte budget of any log, so a
/// caller needs to know not just which lines it got back but how much of the log was actually seen
/// and whether more of it exists beyond that.
/// </summary>
/// <param name="Lines">The lines the caller asked for, in order.</param>
/// <param name="LinesScanned">Lines read from the stream before the read stopped.</param>
/// <param name="StoppedAtByteLimit">True when the configured byte budget cut the read short.</param>
/// <param name="OutputTruncated">True when the returned lines were themselves cut to fit the budget.</param>
public sealed record TeamCityLogRead(
    IReadOnlyList<string> Lines,
    long LinesScanned,
    bool StoppedAtByteLimit,
    bool OutputTruncated);

/// <summary>
/// The start of one artifact file. Artifact content is whatever the build chose to publish, so it
/// is capped, and a file that turns out to be binary is reported as such rather than dumped.
/// </summary>
public sealed record TeamCityArtifactContent(
    string Text,
    long BytesRead,
    bool Truncated,
    bool IsBinary);

/// <summary>
/// Parser for TeamCity's REST timestamps (<c>yyyyMMdd'T'HHmmss'+'0000</c>).
/// </summary>
/// <remarks>
/// Older servers emit the compact form with an unpunctuated offset; newer ones emit ISO 8601. Both
/// are accepted, and an unparseable value yields null instead of an exception — a timestamp is
/// never worth failing a status call over.
/// </remarks>
public static class TeamCityTimestamp
{
    // "zzz" consumes the sign itself; writing a literal '+' before it makes the match impossible.
    private static readonly string[] ExactFormats =
    [
        "yyyyMMdd'T'HHmmsszzz",
        "yyyyMMdd'T'HHmmss",
    ];

    // TeamCity's compact form writes the offset without a separator ("...T120000+0530"), which no
    // .NET offset format specifier accepts. Punctuating it lets the "zzz" format above match.
    private static readonly Regex UnpunctuatedOffset =
        new(@"^(\d{8}T\d{6})([+-])(\d{2})(\d{2})$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static DateTimeOffset? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string text = UnpunctuatedOffset.Replace(value.Trim(), "$1$2$3:$4");

        foreach (string format in ExactFormats)
        {
            if (DateTimeOffset.TryParseExact(text, format, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset exact))
            {
                return exact.ToUniversalTime();
            }
        }

        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset iso))
        {
            return iso.ToUniversalTime();
        }

        return null;
    }

    /// <summary>Renders a timestamp for a tool response, or <c>unknown</c> when absent/unparseable.</summary>
    public static string Describe(string? value)
    {
        DateTimeOffset? parsed = Parse(value);
        return parsed is null ? "unknown" : parsed.Value.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
    }
}
