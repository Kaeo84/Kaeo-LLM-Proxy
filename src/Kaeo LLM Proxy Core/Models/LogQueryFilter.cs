namespace Kaeo.LlmProxy.Core.Models;

/// <summary>
/// Server-side filter for the dashboard's request-log queries. One definition drives both the SQL
/// page query (<c>AppDatabase.QueryPage</c>) and the in-memory incremental poll
/// (<c>DashboardEndpoints /api/logs</c>), so a filter means the same thing whether a row comes
/// from the database or from the live queue.
/// </summary>
internal sealed class LogQueryFilter
{
    /// <summary>A filter that keeps everything, so callers can avoid null checks.</summary>
    public static LogQueryFilter None { get; } = new();

    /// <summary>
    /// Free text matched case-insensitively against method, paths, model names, error text, stop
    /// reason, user agent, and client address. Null disables the term.
    /// </summary>
    public string? Search { get; init; }

    /// <summary>
    /// User ids whose requestor alias contains <see cref="Search"/>. The Requestor column is
    /// derived from the user's email at read time rather than stored, so queries match it through
    /// this pre-resolved id list instead of a column.
    /// </summary>
    public IReadOnlyList<int> RequestorUserIds { get; init; } = [];

    /// <summary>Substring matched case-insensitively against the model and original-model names.</summary>
    public string? Model { get; init; }

    /// <summary>Exact status to keep; null keeps every status.</summary>
    public RequestStatus? Status { get; init; }

    /// <summary>
    /// Canonical <see cref="ClientTag"/> label. Entries are kept when their user agent classifies
    /// to exactly this label; null keeps every client, including unrecognised ones.
    /// </summary>
    public string? Client { get; init; }

    /// <summary>Inclusive lower bound (UTC) on the request timestamp; null is unbounded.</summary>
    public DateTime? FromUtc { get; init; }

    /// <summary>Inclusive upper bound (UTC) on the request timestamp; null is unbounded.</summary>
    public DateTime? ToUtc { get; init; }

    /// <summary>True when no criterion is set, so queries can skip filter work entirely.</summary>
    public bool IsEmpty =>
        Search is null && Model is null && Status is null && Client is null && FromUtc is null && ToUtc is null;

    /// <summary>
    /// Applies the filter to one in-memory entry — the live-queue counterpart of the SQL WHERE
    /// clause in <c>AppDatabase.QueryPage</c>. The two must stay in step: a row that matches in a
    /// database page must also match when the same request arrives through the poll.
    /// </summary>
    public bool Matches(RequestLog entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (Status is not null && entry.Status != Status)
            return false;

        DateTime timestampUtc = entry.Timestamp.ToUniversalTime();
        if (FromUtc is not null && timestampUtc < FromUtc)
            return false;
        if (ToUtc is not null && timestampUtc > ToUtc)
            return false;

        if (Model is not null && !Contains(entry.Model, Model) && !Contains(entry.OriginalModel, Model))
            return false;

        // Canonicalised exactly like the SQL side: an unknown or differently-cased tag must mean
        // the same thing in both modes (unknown = no criterion, known = the canonical label).
        string? canonicalClient = ClientTag.Canonical(Client);
        if (canonicalClient is not null
            && !string.Equals(ClientTag.Classify(entry.UserAgent), canonicalClient, StringComparison.Ordinal))
        {
            return false;
        }

        if (Search is not null)
        {
            bool hit = Contains(entry.Method, Search)
                || Contains(entry.OllamaPath, Search)
                || Contains(entry.UpstreamPath, Search)
                || Contains(entry.Model, Search)
                || Contains(entry.OriginalModel, Search)
                || Contains(entry.ErrorMessage, Search)
                || Contains(entry.StopReason, Search)
                || Contains(entry.UserAgent, Search)
                || Contains(entry.ClientAddress, Search)
                || (entry.UserId is int userId && RequestorUserIds.Contains(userId));
            if (!hit)
                return false;
        }

        return true;
    }

    private static bool Contains(string? value, string term) =>
        value?.Contains(term, StringComparison.OrdinalIgnoreCase) == true;
}
