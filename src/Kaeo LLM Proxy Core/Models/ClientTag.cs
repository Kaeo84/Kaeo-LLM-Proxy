namespace Kaeo.LlmProxy.Core.Models;

/// <summary>
/// Classifies a request's <c>User-Agent</c> into a short client label, so traffic can be attributed
/// to the tool that produced it — the Visual Studio extension, Copilot, a browser, a script — without
/// reading the full header string.
/// </summary>
/// <remarks>
/// Derived on read rather than persisted: the label is a pure function of the stored
/// <see cref="RequestLog.UserAgent"/>, so adding a rule applies retroactively to every row already in
/// the database instead of only to traffic logged after the upgrade. The same reason
/// <see cref="RequestLog.Requestor"/> is not a column.
/// <para>
/// The Visual Studio extension sends <c>User-Agent: Kaeo-VSExt/&lt;version&gt;</c> (plus an
/// <c>X-Kaeo-Client: vsext</c> header), which is what makes extension traffic separable from Copilot
/// traffic — both talk to the same proxy and would otherwise be indistinguishable.
/// </para>
/// </remarks>
internal static class ClientTag
{
    /// <summary>The label reported for the Visual Studio extension.</summary>
    public const string VisualStudioExtension = "VS extension";

    /// <summary>The label reported for GitHub Copilot's chat clients.</summary>
    public const string Copilot = "Copilot";

    /// <summary>Every label <see cref="Classify"/> can return, in classification precedence order.</summary>
    public static IReadOnlyList<string> KnownTags { get; } =
        [VisualStudioExtension, Copilot, "Ollama", "OpenAI SDK", "Python", "curl", "Browser"];

    /// <summary>
    /// Returns the canonical label matching <paramref name="tag"/> case-insensitively, or null when
    /// it names no known client. Lets a caller-supplied value (a query parameter, a saved filter)
    /// be validated before it is compared against <see cref="Classify"/> output or used to build a
    /// database predicate.
    /// </summary>
    public static string? Canonical(string? tag) =>
        KnownTags.FirstOrDefault(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Returns a SQL predicate over <c>user_agent</c> that selects exactly the rows
    /// <see cref="Classify"/> would label <paramref name="tag"/>, or null when the tag is unknown
    /// (callers must then skip the criterion rather than build a fragment from arbitrary text).
    /// </summary>
    /// <remarks>
    /// The NOT LIKE chain mirrors <see cref="Classify"/>'s precedence: a user agent matching an
    /// earlier rule belongs to that client, not to a later one whose token it also contains. SQLite's
    /// LIKE is case-insensitive for ASCII, which covers the ASCII tokens matched here, and a NULL
    /// user_agent fails every LIKE — correctly excluded, since <see cref="Classify"/> returns null
    /// for it. The fragments are built from the constants below only, never from caller text.
    /// </remarks>
    public static string? SqlCondition(string? tag)
    {
        const string notVsExt = "user_agent NOT LIKE '%kaeo-vsext%' AND user_agent NOT LIKE '%kaeo vsext%'";
        const string notCopilot = "user_agent NOT LIKE '%copilot%' AND user_agent NOT LIKE '%github%'";
        const string notOllama = "user_agent NOT LIKE '%ollama%'";
        const string notOpenAi = "user_agent NOT LIKE '%openai%'";
        const string notPython = "user_agent NOT LIKE '%python%'";
        const string notCurl = "user_agent NOT LIKE '%curl%'";

        return Canonical(tag) switch
        {
            VisualStudioExtension => "(user_agent LIKE '%kaeo-vsext%' OR user_agent LIKE '%kaeo vsext%')",
            Copilot => $"({notVsExt} AND (user_agent LIKE '%copilot%' OR user_agent LIKE '%github%'))",
            "Ollama" => $"({notVsExt} AND {notCopilot} AND user_agent LIKE '%ollama%')",
            "OpenAI SDK" => $"({notVsExt} AND {notCopilot} AND {notOllama} AND user_agent LIKE '%openai%')",
            "Python" => $"({notVsExt} AND {notCopilot} AND {notOllama} AND {notOpenAi} AND user_agent LIKE '%python%')",
            "curl" => $"({notVsExt} AND {notCopilot} AND {notOllama} AND {notOpenAi} AND {notPython} AND user_agent LIKE '%curl%')",
            "Browser" => $"({notVsExt} AND {notCopilot} AND {notOllama} AND {notOpenAi} AND {notPython} AND {notCurl} AND user_agent LIKE '%mozilla%')",
            _ => null,
        };
    }

    /// <summary>
    /// Returns a short label for <paramref name="userAgent"/>, or null when the header is absent or
    /// names no client this build recognises.
    /// </summary>
    public static string? Classify(string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent))
            return null;

        // The extension's own token is checked first: it is the one client we control, and its
        // string must never be captured by a broader rule if it ever mentions Copilot.
        if (userAgent.Contains("kaeo-vsext", StringComparison.OrdinalIgnoreCase)
            || userAgent.Contains("kaeo vsext", StringComparison.OrdinalIgnoreCase))
        {
            return VisualStudioExtension;
        }

        if (userAgent.Contains("copilot", StringComparison.OrdinalIgnoreCase)
            || userAgent.Contains("github", StringComparison.OrdinalIgnoreCase))
        {
            return Copilot;
        }

        if (userAgent.Contains("ollama", StringComparison.OrdinalIgnoreCase))
            return "Ollama";
        if (userAgent.Contains("openai", StringComparison.OrdinalIgnoreCase))
            return "OpenAI SDK";
        if (userAgent.Contains("python", StringComparison.OrdinalIgnoreCase))
            return "Python";
        if (userAgent.Contains("curl", StringComparison.OrdinalIgnoreCase))
            return "curl";
        if (userAgent.Contains("mozilla", StringComparison.OrdinalIgnoreCase))
            return "Browser";

        return null;
    }
}