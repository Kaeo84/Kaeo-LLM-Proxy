namespace Kaeo.LlmProxy.Core.Models;

/// <summary>
/// One (day, model, user) aggregate of token-bearing proxy requests, produced by
/// <c>AppDatabase.QueryTokenUsage</c> for the dashboard's Usage view. Days are server-local
/// calendar days (<c>date(timestamp_utc, 'localtime')</c>) unless the caller passed a viewer
/// offset, in which case they are the viewer's calendar days; <see cref="UserId"/> is null for
/// requests that carried no known API key (open proxy, or rows written before attribution
/// existed). <see cref="TotalTokens"/> falls back to prompt + completion when the upstream
/// did not report a usage total. The prompt and completion speed sums and sample counts
/// preserve correct weighting when the dashboard combines these rows into wider date, model,
/// or user aggregates; both average to zero when no row in the group reported that rate.
/// </summary>
internal sealed record TokenUsageRow(
    string Day,
    string Model,
    int? UserId,
    int Requests,
    long PromptTokens,
    long CompletionTokens,
    long TotalTokens,
    long CachedPromptTokens,
    long ReasoningTokens,
    double PromptTokensPerSecondSum,
    long PromptTokensPerSecondSamples,
    double CompletionTokensPerSecondSum,
    long CompletionTokensPerSecondSamples);
