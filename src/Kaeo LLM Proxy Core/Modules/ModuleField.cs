namespace Kaeo.LlmProxy.Core.Modules;

/// <summary>
/// Compact factories for <see cref="ModuleSettingsField"/> and <see cref="ModuleSettingsGroup"/>,
/// so a module's schema reads as a list of labelled controls rather than a wall of object
/// initializers. Pure construction — no validation here; the module's own
/// <see cref="IModuleSettingsJson.ApplySettingsJson"/> stays the authority on what is acceptable,
/// and the dashboard's <see cref="ModuleSettingsField.Min"/>/<see cref="ModuleSettingsField.Max"/>
/// are a courtesy that stops an obvious typo before it becomes a round trip.
/// </summary>
public static class ModuleField
{
    public static ModuleSettingsGroup Group(string title, params ModuleSettingsField[] fields)
        => new() { Title = title, Fields = fields };

    public static ModuleSettingsGroup Group(string title, string? hint, params ModuleSettingsField[] fields)
        => new() { Title = title, Hint = hint, Fields = fields };

    public static ModuleSettingsField Bool(string path, string label, string? hint = null)
        => new() { Path = path, Label = label, Hint = hint, Kind = ModuleSettingsKind.Bool };

    public static ModuleSettingsField Int(string path, string label, int? min = null, int? max = null, string? hint = null)
        => new() { Path = path, Label = label, Hint = hint, Kind = ModuleSettingsKind.Int, Min = min, Max = max };

    public static ModuleSettingsField Number(string path, string label, double? min = null, double? max = null,
        double? step = null, string? hint = null)
        => new()
        {
            Path = path, Label = label, Hint = hint, Kind = ModuleSettingsKind.Number,
            Min = min, Max = max, Step = step,
        };

    public static ModuleSettingsField Text(string path, string label, string? hint = null, string? placeholder = null)
        => new() { Path = path, Label = label, Hint = hint, Kind = ModuleSettingsKind.Text, Placeholder = placeholder };

    /// <summary>Read-only text. Use for values that need a restart or a file edit to change.</summary>
    public static ModuleSettingsField ReadOnlyText(string path, string label, string? hint = null)
        => new() { Path = path, Label = label, Hint = hint, Kind = ModuleSettingsKind.Text, ReadOnly = true };

    public static ModuleSettingsField Multiline(string path, string label, string? hint = null)
        => new() { Path = path, Label = label, Hint = hint, Kind = ModuleSettingsKind.Multiline };

    /// <summary>Password box. Leaving it blank on save keeps the stored value.</summary>
    public static ModuleSettingsField Secret(string path, string label, string? hint = null)
        => new() { Path = path, Label = label, Hint = hint, Kind = ModuleSettingsKind.Secret };

    public static ModuleSettingsField Note(string label, string? hint = null)
        => new() { Label = label, Hint = hint, Kind = ModuleSettingsKind.Note };

    /// <summary>Dropdown over fixed choices. <paramref name="choices"/> is (value, label) pairs.</summary>
    public static ModuleSettingsField Enum(string path, string label, string? hint = null,
        params (string Value, string Label)[] choices)
        => new()
        {
            Path = path, Label = label, Hint = hint, Kind = ModuleSettingsKind.Enum,
            Options = choices.Select(c => new ModuleSettingsOption { Value = c.Value, Label = c.Label }).ToArray(),
        };

    /// <summary>Dropdown over fixed choices, labelled by the value itself.</summary>
    public static ModuleSettingsField Enum(string path, string label, string? hint = null,
        params string[] choices)
        => new()
        {
            Path = path, Label = label, Hint = hint, Kind = ModuleSettingsKind.Enum,
            Options = choices.Select(c => new ModuleSettingsOption { Value = c, Label = c }).ToArray(),
        };

    /// <summary>Dropdown of stored credential names, including a blank "no credential" choice.</summary>
    public static ModuleSettingsField Credential(string path, string label, string? hint = null)
        => new() { Path = path, Label = label, Hint = hint, Kind = ModuleSettingsKind.Credential };

    /// <summary>Dropdown of registered model names.</summary>
    public static ModuleSettingsField Model(string path, string label, string? hint = null)
        => new() { Path = path, Label = label, Hint = hint, Kind = ModuleSettingsKind.Model };

    public static ModuleSettingsField ListenAddress(string path, string label, string? hint = null)
        => new() { Path = path, Label = label, Hint = hint, Kind = ModuleSettingsKind.ListenAddress };

    public static ModuleSettingsField StringList(string path, string label, string? hint = null,
        string addLabel = "Add", string? placeholder = null)
        => new()
        {
            Path = path, Label = label, Hint = hint, Kind = ModuleSettingsKind.StringList,
            AddLabel = addLabel, Placeholder = placeholder,
        };

    /// <summary>
    /// A list of records edited through <paramref name="fields"/>. <paramref name="itemLabelPath"/>
    /// names each row; <paramref name="itemKeyImmutable"/> marks that name as a key that cannot be
    /// changed after the row exists.
    /// </summary>
    public static ModuleSettingsField Records(string path, string label, string itemLabelPath,
        string? hint = null, string addLabel = "Add", bool itemKeyImmutable = false,
        bool fixedList = false,
        params ModuleSettingsField[] fields)
        => new()
        {
            Path = path, Label = label, Hint = hint, Kind = ModuleSettingsKind.Records,
            ItemFields = fields, ItemLabelPath = itemLabelPath, AddLabel = addLabel,
            ItemKeyImmutable = itemKeyImmutable, FixedList = fixedList,
        };

    /// <summary>
    /// Restricts a field or group to one choice of another value, so a module with two backends or
    /// five channel providers shows only the inputs that apply. Reads the document being edited, so
    /// it follows an unsaved change the same way the WinForms page does.
    /// </summary>
    public static ModuleSettingsField When(this ModuleSettingsField field, string path, string value)
        => field with { VisibleWhen = new ModuleSettingsCondition { Path = path, Value = value } };

    public static ModuleSettingsGroup When(this ModuleSettingsGroup group, string path, string value)
        => group with { VisibleWhen = new ModuleSettingsCondition { Path = path, Value = value } };

    /// <summary>
    /// Like <see cref="When(ModuleSettingsField, string, string)"/> but shown for any of several
    /// values, for an input that applies to more than one choice.
    /// </summary>
    public static ModuleSettingsField WhenAny(this ModuleSettingsField field, string path, params string[] values)
        => field with { VisibleWhen = ConditionAny(path, values) };

    /// <summary>A condition on one value: it must be <paramref name="value"/>.</summary>
    public static ModuleSettingsCondition Condition(string path, string value)
        => new() { Path = path, Value = value };

    /// <summary>A condition on one value: it must be one of <paramref name="values"/>.</summary>
    public static ModuleSettingsCondition ConditionAny(string path, params string[] values)
        => new()
        {
            Path = path,
            Value = values.Length > 0 ? values[0] : string.Empty,
            Values = values.Length > 1 ? values[1..] : null,
        };

    /// <summary>
    /// Shown only while every condition holds, for an input that depends on more than one choice —
    /// a Discord channel id matters only while the provider is Discord and the send mode is not
    /// webhook-only.
    /// </summary>
    public static ModuleSettingsField WhenAll(this ModuleSettingsField field, ModuleSettingsCondition first, params ModuleSettingsCondition[] rest)
        => field with { VisibleWhen = Chain(first, rest) };

    public static ModuleSettingsGroup WhenAll(this ModuleSettingsGroup group, ModuleSettingsCondition first, params ModuleSettingsCondition[] rest)
        => group with { VisibleWhen = Chain(first, rest) };

    private static ModuleSettingsCondition Chain(ModuleSettingsCondition first, ModuleSettingsCondition[] rest)
    {
        if (rest.Length == 0) return first;
        ModuleSettingsCondition condition = rest[^1];
        for (int i = rest.Length - 2; i >= 0; i--)
            condition = rest[i] with { All = [condition] };
        return first with { All = [condition] };
    }

    /// <summary>A module-wide operation button.</summary>
    public static ModuleSettingsAction Action(string id, string label, string? hint = null,
        string? group = null, string? confirm = null)
        => new() { Id = id, Label = label, Hint = hint, Group = group, Confirm = confirm };

    /// <summary>An operation button bound to the selected record of a list.</summary>
    public static ModuleSettingsAction ActionFor(string id, string label, string recordListPath,
        string? hint = null, string? group = null, string? confirm = null)
        => new()
        {
            Id = id, Label = label, Hint = hint, Group = group, Confirm = confirm,
            RecordListPath = recordListPath,
        };

    /// <summary>
    /// Lets a record-bound action run against several records at once, so the dashboard offers a
    /// tickable list of the list's entries instead of one dropdown choice. The module then receives
    /// every ticked key through the three-argument
    /// <see cref="IModuleSettingsActions.RunAction(string, string?, IReadOnlyList{string})"/>.
    /// </summary>
    public static ModuleSettingsAction MultipleRecords(this ModuleSettingsAction action)
        => action with { AllowMultipleRecords = true };

    /// <summary>
    /// Renders the action's button beside every row of its record list instead of in the Operations
    /// bar, so a per-row operation (install this browser, remove this channel) sits with the row it
    /// acts on. The dashboard sends just that row's key when the button is pressed.
    /// </summary>
    public static ModuleSettingsAction InlineRecords(this ModuleSettingsAction action)
        => action with { InlineRecords = true };

    /// <summary>
    /// Asks the operator for free text before running, shown as <paramref name="prompt"/> over an
    /// input pre-filled with <paramref name="defaultValue"/> — the message a test send should post,
    /// say. The text arrives as the action's parameter.
    /// </summary>
    public static ModuleSettingsAction AskFor(this ModuleSettingsAction action, string prompt, string? defaultValue = null)
        => action with { Prompt = prompt, DefaultInput = defaultValue };
}

/// <summary>Fixed choice lists, so two modules describing the same idea spell it the same way.</summary>
public static class ModuleSettingsChoices
{
    /// <summary>Serilog levels, matching the app's own logging pickers.</summary>
    public static (string Value, string Label)[] LogLevels { get; } =
    [
        ("none", "None"),
        ("errors", "Errors only"),
        ("connectivity", "Connectivity & errors"),
        ("full", "Full (verbose)"),
    ];
}
