using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Infrastructure;

namespace Kaeo.LlmProxy;

/// <summary>
/// Windows-side home for the named decision flows: a list plus add/duplicate/remove, mirroring the
/// dashboard's Flows tab. The editor itself lives in <see cref="FlowDialog"/>. Saving goes through
/// <see cref="AppDatabase.SaveFlows"/> and refreshes the in-memory copy the mapping dialog reads.
/// </summary>
internal sealed class FlowsControl : UserControl
{
    private readonly AppDatabase _database;
    private readonly AppSettings _settings;
    private readonly ListView _list = new()
    {
        View = View.Details,
        FullRowSelect = true,
        HideSelection = false,
        Dock = DockStyle.Fill,
    };
    private readonly Button _btnAdd = new() { Text = "Add flow", AutoSize = true };
    private readonly Button _btnDuplicate = new() { Text = "Duplicate", AutoSize = true, Enabled = false };
    private readonly Button _btnRemove = new() { Text = "Remove", AutoSize = true, Enabled = false };

    public FlowsControl(AppDatabase database, AppSettings settings)
    {
        _database = database;
        _settings = settings;

        _list.Columns.Add("Name", 220);
        _list.Columns.Add("Steps", 60);
        _list.Columns.Add("Fast model", 180);
        _list.Columns.Add("Strong model", 180);

        FlowLayoutPanel toolbar = new()
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            Padding = new Padding(4),
        };
        toolbar.Controls.Add(_btnAdd);
        toolbar.Controls.Add(_btnDuplicate);
        toolbar.Controls.Add(_btnRemove);

        Controls.Add(_list);
        Controls.Add(toolbar);

        _btnAdd.Click += (_, _) => Edit(null);
        _btnDuplicate.Click += (_, _) => DuplicateSelected();
        _btnRemove.Click += (_, _) => RemoveSelected();
        _list.DoubleClick += (_, _) => Edit(Selected());
        _list.SelectedIndexChanged += (_, _) =>
        {
            bool has = Selected() is not null;
            _btnDuplicate.Enabled = has;
            _btnRemove.Enabled = has;
        };

        RefreshFlows();
    }

    private FlowRecord? Selected() =>
        _list.SelectedItems.Count > 0 ? _list.SelectedItems[0].Tag as FlowRecord : null;

    public void RefreshFlows()
    {
        List<FlowRecord> flows = [.. _database.LoadFlows()];
        _settings.Flows = flows;

        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (FlowRecord flow in flows)
        {
            FlowDefinition definition = flow.Definition;
            ListViewItem item = new(new[]
            {
                flow.Name,
                definition.Steps.Count.ToString(),
                ModelName(definition.FastModelId),
                ModelName(definition.StrongModelId),
            }) { Tag = flow };
            _list.Items.Add(item);
        }
        _list.EndUpdate();
    }

    private string ModelName(int? id) =>
        id is null ? "—" : _settings.ModelMappings.FirstOrDefault(m => m.Id == id)?.ProxyName ?? id.ToString()!;

    private void Edit(FlowRecord? existing)
    {
        using FlowDialog dialog = new(existing, _settings.ModelMappings);
        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;

        List<FlowRecord> flows = [.. _settings.Flows];
        FlowRecord record = dialog.Result;
        if (existing is null)
        {
            record.Id = flows.Count == 0 ? 1 : flows.Max(f => f.Id) + 1;
            record.Name = UniqueName(flows, record.Name);
            flows.Add(record);
        }
        else
        {
            record.Id = existing.Id;
            int index = flows.FindIndex(f => f.Id == existing.Id);
            if (index >= 0)
                flows[index] = record;
        }
        _database.SaveFlows(flows);
        RefreshFlows();
    }

    private void DuplicateSelected()
    {
        FlowRecord? source = Selected();
        if (source is null)
            return;
        List<FlowRecord> flows = [.. _settings.Flows];
        FlowRecord copy = source.Duplicate();
        copy.Id = flows.Count == 0 ? 1 : flows.Max(f => f.Id) + 1;
        copy.Name = UniqueName(flows, copy.Name);
        flows.Add(copy);
        _database.SaveFlows(flows);
        RefreshFlows();
    }

    private void RemoveSelected()
    {
        FlowRecord? source = Selected();
        if (source is null)
            return;
        if (MessageBox.Show(this,
                $"Delete flow \"{source.Name}\"? Mappings pointing at it fall back to plain passthrough.",
                "Remove flow", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;

        List<FlowRecord> flows = [.. _settings.Flows];
        flows.RemoveAll(f => f.Id == source.Id);
        foreach (ModelMapping mapping in _settings.ModelMappings)
        {
            if (mapping.FlowId == source.Id)
                mapping.FlowId = null;
        }
        _database.SaveFlows(flows);
        _database.SaveModelMappings(_settings.ModelMappings);
        RefreshFlows();
    }

    private static string UniqueName(List<FlowRecord> flows, string name)
    {
        string candidate = string.IsNullOrWhiteSpace(name) ? "flow" : name.Trim();
        int suffix = 2;
        while (flows.Any(f => string.Equals(f.Name, candidate, StringComparison.OrdinalIgnoreCase)))
            candidate = $"{name.Trim()} {suffix++}";
        return candidate;
    }
}