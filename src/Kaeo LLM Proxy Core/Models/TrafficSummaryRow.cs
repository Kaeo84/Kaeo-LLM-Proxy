namespace Kaeo.LlmProxy.Core.Models;

/// <summary>
/// One source's persisted-request totals over a fixed window, aggregated in SQL by
/// <c>AppDatabase.QueryTrafficSummary</c> for the dashboard's Traffic table. Unlike the
/// in-memory <c>StatisticsService</c> totals — which are seeded from the most recent rows only
/// and therefore shrink after a restart — these come straight from the database, so the table
/// always covers the full window it claims to. <see cref="AverageDurationMs"/>,
/// <see cref="AveragePromptTokensPerSecond"/>, and
/// <see cref="AverageCompletionTokensPerSecond"/> are zero when the window holds no rows.
/// </summary>
internal sealed record TrafficSummaryRow(
    LogSource Source,
    int Requests,
    int Errors,
    long PromptTokens,
    long CompletionTokens,
    long TotalTokens,
    double AverageDurationMs,
    double AveragePromptTokensPerSecond,
    double AverageCompletionTokensPerSecond);
