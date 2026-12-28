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

    /// <summary>
    /// Runs a declared action with every record the operator selected and any free text they were
    /// asked for. <paramref name="recordKeys"/> holds the keys of the ticked records — empty for a
    /// module-wide action, and more than one when the action declared
    /// <see cref="ModuleSettingsAction.AllowMultipleRecords"/>. <paramref name="parameter"/> is the
    /// text typed into the <see cref="ModuleSettingsAction.Prompt"/> box, or null when the action
    /// asked for none.
    /// </summary>
    /// <remarks>
    /// The default folds down onto the two-argument form, passing the first selected key (or the
    /// typed text when no record was selected), so a module that only ever acts on one record needs
    /// no change. Override this to see every selected key, or to read the operator's text.
    /// <para>
    /// The same rules apply as to the two-argument form: bound the duration, report expected
    /// failures through <see cref="ModuleSettingsResult.Message"/> rather than throwing, and treat
    /// every key and the text as untrusted input.
    /// </para>
    /// </remarks>
    ModuleSettingsResult RunAction(string actionId, string? parameter, IReadOnlyList<string> recordKeys) =>
        RunAction(actionId, recordKeys is { Count: > 0 } ? recordKeys[0] : parameter);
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
