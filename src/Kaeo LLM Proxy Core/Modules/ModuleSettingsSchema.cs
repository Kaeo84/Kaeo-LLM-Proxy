using System.Globalization;

namespace Kaeo.LlmProxy.Core.Modules;

/// <summary>
/// The input controls the web dashboard knows how to render. This is a closed set on purpose: a
/// module can only ask for something the dashboard can actually draw, so a module cannot ship a
/// settings page that silently degrades to a raw JSON blob on a host without WinForms.
/// </summary>
/// <remarks>
/// The names map one-to-one onto renderers in <c>wwwroot/js/app.js</c>. Adding a kind here means
/// adding the matching renderer there — the module-settings conformance test walks every field of
/// every shipped module, so an unmapped kind fails the build rather than confusing an operator.
/// </remarks>
public enum ModuleSettingsKind
{
    /// <summary>Checkbox.</summary>
    Bool,

    /// <summary>Whole-number input, bounded by <see cref="ModuleSettingsField.Min"/>/<see cref="ModuleSettingsField.Max"/>.</summary>
    Int,

    /// <summary>Fractional input.</summary>
    Number,

    /// <summary>Single-line text.</summary>
    Text,

    /// <summary>Multi-line text.</summary>
    Multiline,

    /// <summary>
    /// Password input. Blank on save means "leave the stored value alone", so a settings page can
    /// be shown without ever reading the secret back.
    /// </summary>
    Secret,

    /// <summary>Dropdown over <see cref="ModuleSettingsField.Options"/>.</summary>
    Enum,

    /// <summary>Dropdown of stored credential names, offered as blank (no credential) plus each name.</summary>
    Credential,

    /// <summary>Dropdown of registered model names.</summary>
    Model,

    /// <summary>Dropdown of the addresses this host can bind to.</summary>
    ListenAddress,

    /// <summary>Editable list of strings.</summary>
    StringList,

    /// <summary>
    /// List of records, each edited through <see cref="ModuleSettingsField.ItemFields"/> and
    /// labelled by <see cref="ModuleSettingsField.ItemLabelPath"/>. This is how a module's
    /// providers, repositories, channels or rules appear outside WinForms.
    /// </summary>
    Records,

    /// <summary>Read-only text with no input; Save never submits it.</summary>
    Note,
}

/// <summary>An <see cref="ModuleSettingsKind.Enum"/> choice. <see cref="Label"/> is what the operator reads.</summary>
public sealed record ModuleSettingsOption
{
    public required string Value { get; init; }
    public required string Label { get; init; }
}

/// <summary>
/// A visibility rule: show the field or group only while the value at <see cref="Path"/> is one of
/// the accepted values. Booleans compare against <c>true</c>/<c>false</c> and everything else
/// compares as case-insensitive text, which covers every choice-driven page the shipped modules have.
/// </summary>
public sealed record ModuleSettingsCondition
{
    public required string Path { get; init; }

    /// <summary>The accepted value. Additional accepted values may be listed in <see cref="Values"/>.</summary>
    public required string Value { get; init; }

    /// <summary>
    /// Extra accepted values, for a field shared by more than one choice — a target box that means
    /// the same thing under two providers, say. Matching is any-of over <see cref="Value"/> and
    /// these, so a renderer must test the whole set rather than <see cref="Value"/> alone.
    /// </summary>
    public IReadOnlyList<string>? Values { get; init; }

    /// <summary>
    /// Further conditions that must hold as well, so a field can depend on more than one choice —
    /// a Discord channel's channel id matters only while the provider is Discord <em>and</em> the
    /// send mode is not webhook-only. Evaluated against the same document as this condition.
    /// </summary>
    public IReadOnlyList<ModuleSettingsCondition>? All { get; init; }

    /// <summary>Every value that satisfies this condition, <see cref="Value"/> first, blanks dropped.</summary>
    public IReadOnlyList<string> AcceptedValues
    {
        get
        {
            if (Values is null || Values.Count == 0) return [Value];
            List<string> accepted = [Value];
            foreach (string extra in Values)
                if (!string.IsNullOrWhiteSpace(extra) && !accepted.Contains(extra, StringComparer.OrdinalIgnoreCase))
                    accepted.Add(extra);
            return accepted;
        }
    }

    /// <summary>
    /// Whether <paramref name="lookup"/> satisfies this condition and everything it is gated on.
    /// This is the single definition of the rule: the dashboard renderer and the tests both go
    /// through it, so a module's page cannot look different from what it saves.
    /// </summary>
    public bool IsSatisfiedBy(Func<string, object?> lookup)
    {
        foreach (ModuleSettingsCondition clause in Conjunction)
        {
            object? actual = lookup(clause.Path);
            string text = actual is bool flag
                ? (flag ? "true" : "false")
                : Convert.ToString(actual, CultureInfo.InvariantCulture) ?? string.Empty;
            if (!clause.AcceptedValues.Any(a => string.Equals(a, text, StringComparison.OrdinalIgnoreCase)))
                return false;
        }

        return true;
    }

    /// <summary>This condition and every clause in <see cref="All"/>, flattened depth-first.</summary>
    private IReadOnlyList<ModuleSettingsCondition> Conjunction
    {
        get
        {
            if (All is null || All.Count == 0) return [this];
            List<ModuleSettingsCondition> clauses = [this];
            foreach (ModuleSettingsCondition extra in All)
                clauses.AddRange(extra.Conjunction);
            return clauses;
        }
    }
}

/// <summary>
/// One editable value. <see cref="Path"/> addresses the property inside the JSON that
/// <see cref="IModuleSettingsJson.GetSettingsJson"/> returns, so the schema decorates the existing
/// round-trip instead of replacing it: the dashboard reads the module's JSON, renders it through
/// this description, and writes the same JSON back through
/// <see cref="IModuleSettingsJson.ApplySettingsJson"/>.
/// </summary>
public sealed record ModuleSettingsField
{
    /// <summary>
    /// Dotted camelCase path into the settings JSON (<c>"limits.maxResults"</c>). For
    /// <see cref="ModuleSettingsKind.Records"/> the path addresses the array itself; item field
    /// paths are resolved relative to one element. Null only for
    /// <see cref="ModuleSettingsKind.Note"/>, which carries no value.
    /// </summary>
    public string? Path { get; init; }

    public required string Label { get; init; }

    public ModuleSettingsKind Kind { get; init; } = ModuleSettingsKind.Text;

    /// <summary>Shown under the control. Say what a value does, and when a change takes effect.</summary>
    public string? Hint { get; init; }

    /// <summary>Rendered disabled; excluded from the save payload.</summary>
    public bool ReadOnly { get; init; }

    /// <summary>Choices for <see cref="ModuleSettingsKind.Enum"/>.</summary>
    public IReadOnlyList<ModuleSettingsOption>? Options { get; init; }

    public double? Min { get; init; }
    public double? Max { get; init; }
    public double? Step { get; init; }
    public string? Placeholder { get; init; }

    /// <summary>Fields of one element, for <see cref="ModuleSettingsKind.Records"/>.</summary>
    public IReadOnlyList<ModuleSettingsField>? ItemFields { get; init; }

    /// <summary>
    /// Item field (relative path) naming each record in the list, for
    /// <see cref="ModuleSettingsKind.Records"/> — the provider name, the repository path, and so on.
    /// </summary>
    public string? ItemLabelPath { get; init; }

    /// <summary>Label for the add button. Defaults to "Add".</summary>
    public string? AddLabel { get; init; }

    /// <summary>
    /// True when a record list is keyed by <see cref="ItemLabelPath"/> and that key cannot be
    /// changed once created, so the dashboard renders it read-only on an existing record.
    /// </summary>
    public bool ItemKeyImmutable { get; init; }

    /// <summary>
    /// True when the set of records is defined by the module rather than the operator — the search
    /// provider catalog, for instance. The dashboard then offers no add or remove buttons, only
    /// editing what is there.
    /// </summary>
    public bool FixedList { get; init; }

    /// <summary>
    /// Shows this field only while another value matches, mirroring the desktop's habit of hiding a
    /// backend's settings until that backend is selected. Evaluated against the document being
    /// edited, so it reacts to unsaved changes exactly as the WinForms page does.
    /// </summary>
    public ModuleSettingsCondition? VisibleWhen { get; init; }
}

/// <summary>A titled block of fields, mirroring the desktop's group boxes.</summary>
public sealed record ModuleSettingsGroup
{
    public required string Title { get; init; }
    public string? Hint { get; init; }
    public required IReadOnlyList<ModuleSettingsField> Fields { get; init; }

    /// <summary>
    /// Hides the whole group until another value matches. This is how a module with two backends
    /// shows only the relevant one instead of a wall of irrelevant inputs.
    /// </summary>
    public ModuleSettingsCondition? VisibleWhen { get; init; }
}

/// <summary>
/// A button that runs something rather than editing a value — test a connection, fetch a model
/// list, sync a repository, start an engine. Declared here so a module's operations appear in the
/// same place with the same affordances on every host, instead of being absent off Windows.
/// </summary>
public sealed record ModuleSettingsAction
{
    /// <summary>Stable identifier passed back to <see cref="IModuleSettingsActions"/>.</summary>
    public required string Id { get; init; }

    public required string Label { get; init; }

    public string? Hint { get; init; }

    /// <summary>
    /// Path of the record list this action operates on. Set means the action needs a selected
    /// record and the dashboard sends that record's key; unset means it applies to the module.
    /// </summary>
    public string? RecordListPath { get; init; }

    /// <summary>
    /// True when the action takes several records at once. The dashboard then offers a tickable list
    /// of the <see cref="RecordListPath"/> entries instead of a one-at-a-time dropdown, and the
    /// module receives every ticked key through
    /// <see cref="IModuleSettingsActions.RunAction(string, string?, IReadOnlyList{string})"/>.
    /// Meaningless without <see cref="RecordListPath"/>.
    /// </summary>
    public bool AllowMultipleRecords { get; init; }

    /// <summary>
    /// Caption for a free-text box the operator fills in before the action runs — the text a test
    /// send should post, say. Unset means the action needs no input. Whatever is typed arrives as
    /// the <c>parameter</c> of <see cref="IModuleSettingsActions.RunAction(string, string?, IReadOnlyList{string})"/>.
    /// </summary>
    public string? Prompt { get; init; }

    /// <summary>
    /// Starting value for the <see cref="Prompt"/> box, so a module can pre-fill a sensible probe
    /// while still letting the operator change it. Ignored when <see cref="Prompt"/> is unset.
    /// </summary>
    public string? DefaultInput { get; init; }

    /// <summary>
    /// True when the button belongs beside each row of <see cref="RecordListPath"/> rather than in
    /// the Operations bar — a per-row operation like installing or removing one browser. The
    /// dashboard then sends that single row's key when the button is pressed. Meaningless without
    /// <see cref="RecordListPath"/>.
    /// </summary>
    public bool InlineRecords { get; init; }

    /// <summary>Ask for confirmation first. Shown verbatim, so make it say what will happen.</summary>
    public string? Confirm { get; init; }

    /// <summary>Group the button into, so operations sit with the settings they act on.</summary>
    public string? Group { get; init; }
}

/// <summary>
/// A module's settings page, described declaratively. Returned by
/// <see cref="IModuleSettingsSchema.GetSettingsSchema"/> and rendered by the dashboard.
/// </summary>
/// <remarks>
/// The description is data, not markup: modules stay free of any dashboard dependency, and every
/// module's page is drawn by the same renderer, so the controls, wording and save behaviour are
/// identical across modules and match the app's own Settings tab.
/// </remarks>
public sealed record ModuleSettingsSchema
{
    public required IReadOnlyList<ModuleSettingsGroup> Groups { get; init; }

    /// <summary>Optional banner above the form — anything the operator must know before editing.</summary>
    public string? Notice { get; init; }

    /// <summary>Operations this module offers alongside its settings. May be empty.</summary>
    public IReadOnlyList<ModuleSettingsAction> Actions { get; init; } = Array.Empty<ModuleSettingsAction>();
}
