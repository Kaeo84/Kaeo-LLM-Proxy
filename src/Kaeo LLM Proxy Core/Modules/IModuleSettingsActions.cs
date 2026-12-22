namespace Kaeo.LlmProxy.Core.Modules;

/// <summary>
/// Optional contract for modules whose settings page offers operations as well as inputs — test a
/// connection, fetch the upstream model list, sync a repository, start an indexing engine.
/// </summary>
/// <remarks>
/// Paired with <see cref="IModuleSettingsSchema"/>: the schema declares which buttons to show and
/// this runs them. A module may implement this without a schema, but the dashboard only surfaces
/// actions it has been told how to draw, so implement both together.
/// <para>
/// Implementations must be safe to invoke from a web request: bound their own duration, never throw
/// for an expected failure (report it through <see cref="ModuleSettingsResult.Message"/> instead),
/// and treat <paramref name="recordKey"/> as untrusted input.
/// </para>
/// </remarks>
public interface IModuleSettingsActions
{
    /// <summary>
    /// Runs a declared action. <paramref name="recordKey"/> is the key of the selected record for
    /// an action bound to a record list (its <see cref="ModuleSettingsField.ItemLabelPath"/>
    /// value), and null for a module-wide action.
    /// </summary>
    ModuleSettingsResult RunAction(string actionId, string? recordKey);
}

/// <summary>
/// Outcome of <see cref="IModuleSettingsActions.RunAction"/>. Failures are data, not exceptions, so
/// the dashboard can show them the same way it shows a validation error.
/// </summary>
public sealed class ModuleSettingsResult
{
    public required bool Ok { get; init; }

    /// <summary>One-line outcome shown to the operator.</summary>
    public required string Message { get; init; }

    /// <summary>
    /// True when the action changed stored settings, so the dashboard reloads the form afterwards.
    /// </summary>
    public bool SettingsChanged { get; init; }

    /// <summary>
    /// Dotted path of the field these values should be offered for, when the action produced
    /// choices — "Fetch models" filling a model dropdown, for instance.
    /// </summary>
    public string? SuggestionPath { get; init; }

    /// <summary>Choices to offer at <see cref="SuggestionPath"/>.</summary>
    public IReadOnlyList<string>? Suggestions { get; init; }

    public static ModuleSettingsResult Success(string message, bool settingsChanged = false)
        => new() { Ok = true, Message = message, SettingsChanged = settingsChanged };

    public static ModuleSettingsResult Failure(string message)
        => new() { Ok = false, Message = message };

    public static ModuleSettingsResult WithSuggestions(string message, string path, IEnumerable<string> values)
        => new()
        {
            Ok = true,
            Message = message,
            SuggestionPath = path,
            Suggestions = values.ToArray(),
        };
}
