using Kaeo.LlmProxy.Core.Models;

namespace Kaeo.LlmProxy;

/// <summary>
/// Visual editor for one named decision flow: a name, the fast/strong model slots, and one card per
/// step (kind, label, per-kind knobs, retry limit, on-fail action) with move/duplicate/remove.
/// Mirrors the dashboard's flow editor so both surfaces edit the same <see cref="FlowDefinition"/>.
/// </summary>
internal sealed class FlowDialog : Form
{
    private static readonly (string Value, string Label)[] Kinds =
    [
        ("CodeSearch", "Code search (MCP code_search)"),
        ("Rerank", "Rerank + confidence gate"),
        ("Decide", "Decide (binary verdict)"),
        ("Generate", "Generate (stream/buffer)"),
        ("Verify", "Verify (quality audit)"),
    ];

    private static readonly (string Value, string Label)[] Presets =
    [
        ("route", "ROUTE_FAST / ROUTE_STRONG"),
        ("sufficient", "SUFFICIENT / EXPAND"),
        ("verify", "PASS / FAIL"),
    ];

    private static readonly (string Value, string Label)[] FailActions =
    [
        ("Stop", "Stop flow"),
        ("Retry", "Retry up to limit"),
        ("Escalate", "Escalate to strong"),
    ];

    private readonly TextBox _txtName = new() { Dock = DockStyle.Fill };
    private readonly ComboBox _cmbFast = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _cmbStrong = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly FlowLayoutPanel _steps = new()
    {
        Dock = DockStyle.Fill,
        AutoScroll = true,
        FlowDirection = FlowDirection.TopDown,
        WrapContents = false,
        Padding = new Padding(4),
    };

    private readonly List<FlowStep> _stepsModel;
    private readonly List<(int Id, string Name)> _modelOptions;

    public FlowRecord Result { get; private set; } = new();

    public FlowDialog(FlowRecord? existing, IReadOnlyList<ModelMapping> mappings)
    {
        Text = existing is null ? "New flow" : $"Edit flow — {existing.Name}";
        Width = 720;
        Height = 640;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;
        FormBorderStyle = FormBorderStyle.Sizable;

        _stepsModel = existing?.Definition.Steps is { Count: > 0 }
            ? [.. existing.Definition.Steps.Select(s => Clone(s))]
            : [];
        _modelOptions = [.. mappings.Select(m => (m.Id, m.ProxyName))];

        TableLayoutPanel root = new()
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 4,
            Padding = new Padding(8),
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        for (int i = 0; i < 4; i++)
            root.RowStyles.Add(new RowStyle(i == 3 ? SizeType.Percent : SizeType.AutoSize, i == 3 ? 100F : 0F));

        root.Controls.Add(new Label { Text = "Flow name", AutoSize = true, Margin = new Padding(0, 6, 8, 6) }, 0, 0);
        root.Controls.Add(_txtName, 1, 0);
        _txtName.Text = existing?.Name ?? string.Empty;

        root.Controls.Add(new Label { Text = "Fast model", AutoSize = true, Margin = new Padding(0, 6, 8, 6) }, 0, 1);
        root.Controls.Add(_cmbFast, 1, 1);
        root.Controls.Add(new Label { Text = "Strong model", AutoSize = true, Margin = new Padding(8, 6, 8, 6) }, 2, 1);
        root.Controls.Add(_cmbStrong, 3, 1);
        PopulateModelCombo(_cmbFast, existing?.Definition.FastModelId);
        PopulateModelCombo(_cmbStrong, existing?.Definition.StrongModelId);

        root.Controls.Add(_steps, 0, 3);
        root.SetColumnSpan(_steps, 4);

        FlowLayoutPanel buttons = new()
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(8),
            AutoSize = true,
        };
        Button ok = new() { Text = "OK", DialogResult = DialogResult.OK, AutoSize = true };
        ok.Click += (_, _) => Result = new FlowRecord
        {
            Name = _txtName.Text.Trim(),
            Definition = BuildDefinition(),
        };
        Button cancel = new() { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
        Button add = new() { Text = "+ Add step", AutoSize = true };
        add.Click += (_, _) => { _stepsModel.Add(new FlowStep { Kind = FlowStepKind.CodeSearch, Enabled = true, TopK = 30 }); Render(); };
        buttons.Controls.Add(ok);
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(add);
        AcceptButton = ok;
        CancelButton = cancel;

        Controls.Add(root);
        Controls.Add(buttons);

        Render();
    }

    private static FlowStep Clone(FlowStep s) => new()
    {
        Id = s.Id,
        Kind = s.Kind,
        Enabled = s.Enabled,
        Label = s.Label,
        TopK = s.TopK,
        Threshold = s.Threshold,
        Preset = s.Preset,
        SystemPrompt = s.SystemPrompt,
        ModelSlot = s.ModelSlot,
        MaxRetries = s.MaxRetries,
        OnFail = s.OnFail,
    };

    private sealed record ModelOption(int? Id, string Name)
    {
        public override string ToString() => Name;
    }

    private void PopulateModelCombo(ComboBox combo, int? selectedId)
    {
        combo.Items.Clear();
        combo.Items.Add(new ModelOption(null, "—"));
        foreach ((int id, string name) in _modelOptions)
            combo.Items.Add(new ModelOption(id, name));
        combo.SelectedIndex = 0;
        for (int i = 1; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ModelOption option && option.Id == selectedId)
            {
                combo.SelectedIndex = i;
                break;
            }
        }
    }

    private int? SelectedModelId(ComboBox combo) =>
        combo.SelectedItem is ModelOption option ? option.Id : null;

    private FlowDefinition BuildDefinition() => new()
    {
        FastModelId = SelectedModelId(_cmbFast),
        StrongModelId = SelectedModelId(_cmbStrong),
        Steps = [.. _stepsModel],
    };

    private void Render()
    {
        _steps.SuspendLayout();
        _steps.Controls.Clear();
        for (int i = 0; i < _stepsModel.Count; i++)
            _steps.Controls.Add(StepCard(i));
        _steps.ResumeLayout();
    }

    private Control StepCard(int index)
    {
        FlowStep step = _stepsModel[index];

        GroupBox card = new()
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 0, 0, 6),
            Text = $"Step {index + 1}",
        };
        TableLayoutPanel grid = new()
        {
            AutoSize = true,
            ColumnCount = 4,
            Dock = DockStyle.Top,
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        CheckBox enabled = new() { Checked = step.Enabled, AutoSize = true, Text = "On" };
        enabled.CheckedChanged += (_, _) => step.Enabled = enabled.Checked;
        grid.Controls.Add(enabled, 0, 0);

        ComboBox kind = new() { DropDownStyle = ComboBoxStyle.DropDownList, AutoSize = true };
        foreach ((string value, string kindLabel) in Kinds)
            kind.Items.Add(kindLabel);
        kind.SelectedIndex = Math.Max(0, Array.FindIndex(Kinds, k => k.Value == KindName(step.Kind)));
        kind.SelectedIndexChanged += (_, _) =>
        {
            step.Kind = ParseKind(Kinds[kind.SelectedIndex].Value);
            Render();
        };
        grid.Controls.Add(kind, 1, 0);

        TextBox label = new() { Text = step.Label, Width = 160 };
        label.TextChanged += (_, _) => step.Label = label.Text;
        grid.Controls.Add(label, 2, 0);

        FlowLayoutPanel actions = new() { AutoSize = true, FlowDirection = FlowDirection.LeftToRight };
        Button up = new() { Text = "↑", AutoSize = true };
        up.Click += (_, _) => { if (index > 0) { (_stepsModel[index], _stepsModel[index - 1]) = (_stepsModel[index - 1], _stepsModel[index]); Render(); } };
        Button down = new() { Text = "↓", AutoSize = true };
        down.Click += (_, _) => { if (index < _stepsModel.Count - 1) { (_stepsModel[index], _stepsModel[index + 1]) = (_stepsModel[index + 1], _stepsModel[index]); Render(); } };
        Button dup = new() { Text = "⧉", AutoSize = true };
        dup.Click += (_, _) => { _stepsModel.Insert(index + 1, Clone(step)); Render(); };
        Button remove = new() { Text = "✕", AutoSize = true };
        remove.Click += (_, _) => { _stepsModel.RemoveAt(index); Render(); };
        actions.Controls.AddRange([up, down, dup, remove]);
        grid.Controls.Add(actions, 3, 0);

        int row = 1;
        if (step.Kind == FlowStepKind.CodeSearch)
        {
            NumericUpDown topK = new() { Minimum = 1, Maximum = 100, Value = Math.Clamp(step.TopK, 1, 100), Width = 70 };
            topK.ValueChanged += (_, _) => step.TopK = (int)topK.Value;
            grid.Controls.Add(new Label { Text = "Top K", AutoSize = true, Margin = new Padding(0, 4, 4, 0) }, 0, row);
            grid.Controls.Add(topK, 1, row);
            row++;
        }
        else if (step.Kind == FlowStepKind.Rerank)
        {
            NumericUpDown threshold = new() { Minimum = 0, Maximum = 1, DecimalPlaces = 2, Increment = 0.05M, Value = Math.Clamp((decimal)step.Threshold, 0, 1), Width = 70 };
            threshold.ValueChanged += (_, _) => step.Threshold = (double)threshold.Value;
            grid.Controls.Add(new Label { Text = "Threshold", AutoSize = true, Margin = new Padding(0, 4, 4, 0) }, 0, row);
            grid.Controls.Add(threshold, 1, row);
            row++;
        }
        else if (step.Kind is FlowStepKind.Decide or FlowStepKind.Verify)
        {
            ComboBox preset = new() { DropDownStyle = ComboBoxStyle.DropDownList, AutoSize = true };
            foreach ((string value, string label2) in Presets)
                preset.Items.Add(label2);
            preset.SelectedIndex = Math.Max(0, Array.FindIndex(Presets, p => p.Value == (step.Preset ?? "route")));
            preset.SelectedIndexChanged += (_, _) => step.Preset = Presets[preset.SelectedIndex].Value;
            grid.Controls.Add(new Label { Text = "Preset", AutoSize = true, Margin = new Padding(0, 4, 4, 0) }, 0, row);
            grid.Controls.Add(preset, 1, row);
            row++;
        }
        else if (step.Kind == FlowStepKind.Generate)
        {
            ComboBox slot = new() { DropDownStyle = ComboBoxStyle.DropDownList, AutoSize = true };
            slot.Items.AddRange(["fast", "strong"]);
            slot.SelectedIndex = step.ModelSlot == "strong" ? 1 : 0;
            slot.SelectedIndexChanged += (_, _) => step.ModelSlot = slot.SelectedIndex == 1 ? "strong" : "fast";
            grid.Controls.Add(new Label { Text = "Model slot", AutoSize = true, Margin = new Padding(0, 4, 4, 0) }, 0, row);
            grid.Controls.Add(slot, 1, row);
            row++;
        }

        NumericUpDown retries = new() { Minimum = 0, Maximum = 10, Value = Math.Clamp(step.MaxRetries, 0, 10), Width = 60 };
        retries.ValueChanged += (_, _) => step.MaxRetries = (int)retries.Value;
        grid.Controls.Add(new Label { Text = "Retry limit", AutoSize = true, Margin = new Padding(0, 4, 4, 0) }, 0, row);
        grid.Controls.Add(retries, 1, row);

        ComboBox onFail = new() { DropDownStyle = ComboBoxStyle.DropDownList, AutoSize = true };
        foreach ((string value, string label2) in FailActions)
            onFail.Items.Add(label2);
        onFail.SelectedIndex = Math.Max(0, Array.FindIndex(FailActions, a => a.Value == FailName(step.OnFail)));
        onFail.SelectedIndexChanged += (_, _) => step.OnFail = ParseFail(FailActions[onFail.SelectedIndex].Value);
        grid.Controls.Add(new Label { Text = "On fail", AutoSize = true, Margin = new Padding(8, 4, 4, 0) }, 2, row);
        grid.Controls.Add(onFail, 3, row);

        if (step.MaxRetries > 0)
        {
            row++;
            TextBox retryInstructions = new() { Text = string.Join(", ", step.RetryInstructions), Width = 220 };
            retryInstructions.TextChanged += (_, _) => step.RetryInstructions =
                retryInstructions.Text.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
            grid.Controls.Add(new Label { Text = "Retry instructions (names, one per retry)", AutoSize = true, Margin = new Padding(0, 4, 4, 0) }, 0, row);
            grid.Controls.Add(retryInstructions, 1, row);

            TextBox retrySlots = new() { Text = string.Join(", ", step.RetryModelSlots), Width = 140 };
            retrySlots.TextChanged += (_, _) => step.RetryModelSlots =
                retrySlots.Text.Split(',').Select(s => s.Trim().ToLowerInvariant()).Where(s => s is "fast" or "strong").ToList();
            grid.Controls.Add(new Label { Text = "Retry model slots", AutoSize = true, Margin = new Padding(8, 4, 4, 0) }, 2, row);
            grid.Controls.Add(retrySlots, 3, row);
        }

        card.Controls.Add(grid);
        return card;
    }

    private static string KindName(FlowStepKind kind) => kind switch
    {
        FlowStepKind.CodeSearch => "CodeSearch",
        FlowStepKind.Rerank => "Rerank",
        FlowStepKind.Decide => "Decide",
        FlowStepKind.Generate => "Generate",
        FlowStepKind.Verify => "Verify",
        _ => "CodeSearch",
    };

    private static FlowStepKind ParseKind(string value) => value switch
    {
        "Rerank" => FlowStepKind.Rerank,
        "Decide" => FlowStepKind.Decide,
        "Generate" => FlowStepKind.Generate,
        "Verify" => FlowStepKind.Verify,
        _ => FlowStepKind.CodeSearch,
    };

    private static string FailName(FlowStepFailAction action) => action switch
    {
        FlowStepFailAction.Retry => "Retry",
        FlowStepFailAction.Escalate => "Escalate",
        _ => "Stop",
    };

    private static FlowStepFailAction ParseFail(string value) => value switch
    {
        "Retry" => FlowStepFailAction.Retry,
        "Escalate" => FlowStepFailAction.Escalate,
        _ => FlowStepFailAction.Stop,
    };
}