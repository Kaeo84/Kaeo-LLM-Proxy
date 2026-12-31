using Kaeo.LlmProxy.Core.Models;

namespace Kaeo.LlmProxy;

internal sealed class StoredPromptDialog : Form
{
    private readonly TableLayoutPanel _tlpMain = new();
    private readonly Label _lblName = new();
    private readonly TextBox _txtName = new();
    private readonly Label _lblDescription = new();
    private readonly TextBox _txtDescription = new();
    private readonly Label _lblStoredPrompts = new();
    private readonly TextBox _txtStoredPrompts = new();
    private readonly FlowLayoutPanel _flpButtons = new();
    private readonly Button _btnOk = new();
    private readonly Button _btnCancel = new();

    // Names that already exist (excluding the set being edited), supplied by the caller so
    // duplicates are rejected inside the dialog instead of after it closes.
    private IReadOnlyCollection<string> _existingNames = [];
    private string? _originalName;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string StoredPromptName
    {
        get => _txtName.Text.Trim();
        set => _txtName.Text = value;
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string Description
    {
        get => _txtDescription.Text.Trim();
        set => _txtDescription.Text = value;
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string StoredPrompts
    {
        get => _txtStoredPrompts.Text.Trim();
        set => _txtStoredPrompts.Text = value;
    }

    public StoredPromptDialog()
    {
        SuspendLayout();

        // _tlpMain
        _tlpMain.ColumnCount = 2;
        _tlpMain.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _tlpMain.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        _tlpMain.Controls.Add(_lblName, 0, 0);
        _tlpMain.Controls.Add(_txtName, 1, 0);
        _tlpMain.Controls.Add(_lblDescription, 0, 1);
        _tlpMain.Controls.Add(_txtDescription, 1, 1);
        _tlpMain.Controls.Add(_lblStoredPrompts, 0, 2);
        _tlpMain.SetColumnSpan(_txtStoredPrompts, 2);
        _tlpMain.Controls.Add(_txtStoredPrompts, 0, 3);
        _tlpMain.SetColumnSpan(_flpButtons, 2);
        _tlpMain.Controls.Add(_flpButtons, 0, 4);
        _tlpMain.Dock = DockStyle.Fill;
        _tlpMain.Padding = new Padding(8);
        _tlpMain.RowCount = 5;
        _tlpMain.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _tlpMain.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _tlpMain.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _tlpMain.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        _tlpMain.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        // _lblName
        _lblName.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _lblName.AutoSize = true;
        _lblName.Margin = new Padding(0, 4, 8, 4);
        _lblName.Text = "Name:";

        // _txtName
        _txtName.Dock = DockStyle.Fill;
        _txtName.Margin = new Padding(0, 4, 0, 4);

        // _lblDescription
        _lblDescription.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _lblDescription.AutoSize = true;
        _lblDescription.Margin = new Padding(0, 4, 8, 4);
        _lblDescription.Text = "Description:";

        // _txtDescription
        _txtDescription.Dock = DockStyle.Fill;
        _txtDescription.Margin = new Padding(0, 4, 0, 4);

        // _lblStoredPrompts
        _lblStoredPrompts.AutoSize = true;
        _lblStoredPrompts.Margin = new Padding(0, 8, 0, 4);
        _lblStoredPrompts.Text = "StoredPrompts:";

        // _txtStoredPrompts
        _txtStoredPrompts.Dock = DockStyle.Fill;
        _txtStoredPrompts.Margin = new Padding(0, 0, 0, 8);
        _txtStoredPrompts.Multiline = true;
        _txtStoredPrompts.ScrollBars = ScrollBars.Vertical;
        _txtStoredPrompts.AcceptsReturn = true;

        // _flpButtons
        _flpButtons.AutoSize = true;
        _flpButtons.Controls.Add(_btnCancel);
        _flpButtons.Controls.Add(_btnOk);
        _flpButtons.Dock = DockStyle.Fill;
        _flpButtons.FlowDirection = FlowDirection.RightToLeft;
        _flpButtons.Margin = new Padding(0);

        // _btnOk
        _btnOk.AutoSize = true;
        _btnOk.DialogResult = DialogResult.OK;
        _btnOk.Margin = new Padding(0, 0, 0, 0);
        _btnOk.MinimumSize = new Size(80, 28);
        _btnOk.Text = "OK";
        _btnOk.Click += BtnOk_Click;

        // _btnCancel
        _btnCancel.AutoSize = true;
        _btnCancel.DialogResult = DialogResult.Cancel;
        _btnCancel.Margin = new Padding(0, 0, 8, 0);
        _btnCancel.MinimumSize = new Size(80, 28);
        _btnCancel.Text = "Cancel";

        // Form
        AcceptButton = _btnOk;
        AutoScaleDimensions = new SizeF(7F, 15F);
        AutoScaleMode = AutoScaleMode.Font;
        CancelButton = _btnCancel;
        ClientSize = new Size(600, 450);
        Controls.Add(_tlpMain);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        Text = "StoredPrompt Set";

        ResumeLayout(false);
    }

    /// <summary>
    /// Validates before the dialog closes so the user can fix the input instead of losing it.
    /// Setting DialogResult back to None keeps the modal open after the button's own OK result.
    /// </summary>
    private void BtnOk_Click(object? sender, EventArgs e)
    {
        string name = StoredPromptName;
        if (string.IsNullOrWhiteSpace(name))
        {
            MessageBox.Show(this, "Name is required.", "Validation Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            DialogResult = DialogResult.None;
            return;
        }

        if (!string.Equals(name, _originalName, StringComparison.OrdinalIgnoreCase)
            && _existingNames.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show(this, $"A stored prompt named '{name}' already exists.", "Duplicate Name",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            DialogResult = DialogResult.None;
            return;
        }

        if (string.IsNullOrWhiteSpace(StoredPrompts))
        {
            MessageBox.Show(this, "StoredPrompts text is required.", "Validation Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            DialogResult = DialogResult.None;
        }
    }

    public static StoredPrompt? ShowAddEditDialog(
        IWin32Window owner, StoredPrompt? existingSet = null, IReadOnlyCollection<string>? existingNames = null)
    {
        using StoredPromptDialog dlg = new();
        dlg._existingNames = existingNames ?? [];
        dlg._originalName = existingSet?.Name;

        if (existingSet is not null)
        {
            dlg.Text = "Edit Stored Prompt";
            dlg.StoredPromptName = existingSet.Name;
            dlg.Description = existingSet.Description ?? string.Empty;
            dlg.StoredPrompts = existingSet.Prompt;
        }
        else
        {
            dlg.Text = "Add Stored Prompt";
        }

        if (dlg.ShowDialog(owner) != DialogResult.OK)
            return null;

        return new StoredPrompt
        {
            Name = dlg.StoredPromptName,
            Description = string.IsNullOrWhiteSpace(dlg.Description) ? null : dlg.Description,
            Prompt = dlg.StoredPrompts
        };
    }
}
