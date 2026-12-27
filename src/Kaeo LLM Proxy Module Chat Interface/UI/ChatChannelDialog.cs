using Kaeo.LlmProxy.Core.Modules;
using System.Text.Json;

namespace Kaeo.LlmProxy.Module.ChatInterface;

/// <summary>
/// Modal dialog for adding or editing a chat channel: name, provider, target, credential
/// from the host's central store, webhook URL, provider-specific fields (shown per provider),
/// poll interval, and enabled flag. A Test button sends a test message through the provider.
/// </summary>
internal sealed class ChatChannelDialog : Form
{
    private const string NoCredentialItem = "(none)";

    private static readonly (string Display, string Type)[] Providers =
    [
        ("Discord", "discord"),
        ("MS Teams", "teams"),
        ("Slack", "slack"),
        ("Google Chat", "googlechat"),
        ("Zoom", "zoom"),
    ];

    /// <summary>Discord's transports. Only Discord has a choice; the others always use their one way.</summary>
    private static readonly (string Display, string Mode)[] SendModes =
    [
        ("Webhook if set, else bot API", "auto"),
        ("Incoming webhook only", "webhook"),
        ("Bot API", "bot"),
    ];

    private readonly ISecretProvider _secrets;
    private readonly ChatProviderFactory _factory;

    private readonly TableLayoutPanel _tlpMain = new();
    private readonly Label _lblName = new();
    private readonly TextBox _txtName = new();
    private readonly Label _lblProvider = new();
    private readonly ComboBox _cmbProvider = new();
    private readonly Label _lblSendMode = new();
    private readonly ComboBox _cmbSendMode = new();
    private readonly Label _lblTarget = new();
    private readonly TextBox _txtTarget = new();
    private readonly Label _lblCredential = new();
    private readonly ComboBox _cmbCredential = new();
    private readonly Label _lblWebhook = new();
    private readonly TableLayoutPanel _pnlWebhook = new();
    private readonly TextBox _txtWebhook = new();
    private readonly CheckBox _chkShowWebhook = new();
    private readonly Label _lblTenantId = new();
    private readonly TextBox _txtTenantId = new();
    private readonly Label _lblClientId = new();
    private readonly TextBox _txtClientId = new();
    private readonly Label _lblChatId = new();
    private readonly TextBox _txtChatId = new();
    private readonly Label _lblAccountId = new();
    private readonly TextBox _txtAccountId = new();
    private readonly Label _lblGoogleNote = new();
    private readonly Label _lblPollInterval = new();
    private readonly NumericUpDown _nudPollInterval = new();
    private readonly Label _lblAllowedRepliers = new();
    private readonly TextBox _txtAllowedRepliers = new();
    private readonly CheckBox _chkEnabled = new();
    private readonly Label _lblHint = new();
    private readonly FlowLayoutPanel _flpButtons = new();
    private readonly Button _btnTest = new();
    private readonly Button _btnOk = new();
    private readonly Button _btnCancel = new();

    /// <summary>
    /// Builds the dialog offering the credential names in <paramref name="credentialNames"/>
    /// (from the host's central credential store) for authentication.
    /// </summary>
    public ChatChannelDialog(ISecretProvider secrets, IReadOnlyList<string> credentialNames)
    {
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        ArgumentNullException.ThrowIfNull(credentialNames);
        _factory = new ChatProviderFactory(secrets);

        SuspendLayout();

        _tlpMain.ColumnCount = 2;
        _tlpMain.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _tlpMain.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        _tlpMain.Dock = DockStyle.Fill;
        _tlpMain.Padding = new Padding(8);
        _tlpMain.RowCount = 16;
        for (int i = 0; i < 16; i++)
            _tlpMain.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        AddRow(0, _lblName, "Name:", _txtName);
        AddRow(1, _lblProvider, "Provider:", _cmbProvider);
        AddRow(2, _lblSendMode, "Send via:", _cmbSendMode);
        AddRow(3, _lblTarget, "Target:", _txtTarget);
        AddRow(4, _lblCredential, "Credential:", _cmbCredential);
        // A webhook URL carries the channel's secret in its path or query, so it is masked on
        // screen like every other credential in the app and revealed only deliberately.
        _pnlWebhook.ColumnCount = 2;
        _pnlWebhook.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        _pnlWebhook.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _pnlWebhook.RowCount = 1;
        _pnlWebhook.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        _txtWebhook.Dock = DockStyle.Fill;
        _txtWebhook.UseSystemPasswordChar = true;
        _chkShowWebhook.AutoSize = true;
        _chkShowWebhook.Anchor = AnchorStyles.Left;
        _chkShowWebhook.Margin = new Padding(8, 0, 0, 0);
        _chkShowWebhook.Text = "Show";
        _chkShowWebhook.CheckedChanged += (_, _) => _txtWebhook.UseSystemPasswordChar = !_chkShowWebhook.Checked;
        _pnlWebhook.Controls.Add(_txtWebhook, 0, 0);
        _pnlWebhook.Controls.Add(_chkShowWebhook, 1, 0);
        AddRow(5, _lblWebhook, "Webhook URL:", _pnlWebhook);
        AddRow(6, _lblTenantId, "Tenant id:", _txtTenantId);
        AddRow(7, _lblClientId, "Client id:", _txtClientId);
        AddRow(8, _lblChatId, "Chat id:", _txtChatId);
        AddRow(9, _lblAccountId, "Account id:", _txtAccountId);

        _lblGoogleNote.AutoSize = true;
        _lblGoogleNote.ForeColor = SystemColors.GrayText;
        _lblGoogleNote.Margin = new Padding(0, 0, 0, 4);
        _lblGoogleNote.MaximumSize = new Size(420, 0);
        _lblGoogleNote.Text = "For receiving, the credential's Secret must hold the full " +
            "service-account JSON key (client_email, private_key, token_uri).";
        _tlpMain.SetColumnSpan(_lblGoogleNote, 2);
        _tlpMain.Controls.Add(_lblGoogleNote, 0, 10);

        AddRow(11, _lblPollInterval, "Poll interval (s):", _nudPollInterval);
        AddRow(12, _lblAllowedRepliers, "Allowed repliers:", _txtAllowedRepliers);

        _chkEnabled.AutoSize = true;
        _chkEnabled.Checked = true;
        _chkEnabled.Margin = new Padding(0, 4, 0, 4);
        _chkEnabled.Text = "Enabled";
        _tlpMain.SetColumnSpan(_chkEnabled, 2);
        _tlpMain.Controls.Add(_chkEnabled, 0, 13);

        _lblHint.AutoSize = true;
        _lblHint.ForeColor = SystemColors.GrayText;
        _lblHint.Margin = new Padding(0, 4, 0, 4);
        _lblHint.MaximumSize = new Size(420, 0);
        _tlpMain.SetColumnSpan(_lblHint, 2);
        _tlpMain.Controls.Add(_lblHint, 0, 14);

        _txtName.PlaceholderText = "e.g. team-alerts";
        _txtTarget.PlaceholderText = "Channel / chat id, or spaces/AAAA for Google Chat";
        _txtWebhook.PlaceholderText = "https://... (incoming webhook; contains a secret token)";
        _txtTenantId.PlaceholderText = "Entra tenant id (receive only)";
        _txtClientId.PlaceholderText = "App registration client id (receive only)";
        _txtChatId.PlaceholderText = "Graph chat id, e.g. 19:...@thread.v2 (receive only)";
        _txtAccountId.PlaceholderText = "Zoom account id (Server-to-Server OAuth app)";
        _txtAllowedRepliers.PlaceholderText = "Comma-separated names; blank lets anyone reply";

        _cmbProvider.DropDownStyle = ComboBoxStyle.DropDownList;
        foreach ((string display, _) in Providers)
            _cmbProvider.Items.Add(display);
        _cmbProvider.SelectedIndex = 0;
        _cmbProvider.SelectedIndexChanged += (_, _) => UpdateProviderFields();

        _cmbSendMode.DropDownStyle = ComboBoxStyle.DropDownList;
        foreach ((string display, _) in SendModes)
            _cmbSendMode.Items.Add(display);
        _cmbSendMode.SelectedIndex = 0;
        _cmbSendMode.SelectedIndexChanged += (_, _) => UpdateProviderFields();

        _cmbCredential.DropDownStyle = ComboBoxStyle.DropDownList;
        _cmbCredential.Items.Add(NoCredentialItem);
        foreach (string credentialName in credentialNames)
            _cmbCredential.Items.Add(credentialName);
        _cmbCredential.SelectedIndex = 0;

        _nudPollInterval.Minimum = 5;
        _nudPollInterval.Maximum = 300;
        _nudPollInterval.Value = 15;

        _flpButtons.AutoSize = true;
        _flpButtons.Dock = DockStyle.Fill;
        _flpButtons.FlowDirection = FlowDirection.RightToLeft;
        _flpButtons.Margin = new Padding(0, 8, 0, 0);
        _flpButtons.Controls.Add(_btnCancel);
        _flpButtons.Controls.Add(_btnOk);
        _flpButtons.Controls.Add(_btnTest);
        _tlpMain.SetColumnSpan(_flpButtons, 2);
        _tlpMain.Controls.Add(_flpButtons, 0, 15);

        _btnOk.AutoSize = true;
        _btnOk.MinimumSize = new Size(80, 28);
        _btnOk.Text = "OK";
        _btnOk.Click += BtnOk_Click;

        _btnCancel.AutoSize = true;
        _btnCancel.DialogResult = DialogResult.Cancel;
        _btnCancel.Margin = new Padding(0, 0, 8, 0);
        _btnCancel.MinimumSize = new Size(80, 28);
        _btnCancel.Text = "Cancel";

        _btnTest.AutoSize = true;
        _btnTest.Margin = new Padding(0, 0, 8, 0);
        _btnTest.MinimumSize = new Size(110, 28);
        _btnTest.Text = "Send Test Message";
        _btnTest.Click += BtnTest_Click;

        AcceptButton = _btnOk;
        AutoScaleDimensions = new SizeF(7F, 15F);
        AutoScaleMode = AutoScaleMode.Font;
        CancelButton = _btnCancel;
        ClientSize = new Size(540, 480);
        Controls.Add(_tlpMain);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        Text = "Chat Channel";

        UpdateProviderFields();
        ResumeLayout(false);
    }

    private void AddRow(int row, Label label, string caption, Control input)
    {
        label.Anchor = AnchorStyles.Left;
        label.AutoSize = true;
        label.Margin = new Padding(0, 4, 8, 4);
        label.Text = caption;

        input.Dock = DockStyle.Fill;
        input.Margin = new Padding(0, 4, 0, 4);

        _tlpMain.Controls.Add(label, 0, row);
        _tlpMain.Controls.Add(input, 1, row);
    }

    private string SelectedProviderType => Providers[Math.Max(_cmbProvider.SelectedIndex, 0)].Type;

    private string SelectedSendMode =>
        SelectedProviderType == "discord" ? SendModes[Math.Max(_cmbSendMode.SelectedIndex, 0)].Mode : "auto";

    private string? SelectedCredentialName =>
        _cmbCredential.SelectedItem is string item && item != NoCredentialItem ? item : null;

    /// <summary>Shows/hides the provider-specific rows and updates the hint for the selection.</summary>
    private void UpdateProviderFields()
    {
        string type = SelectedProviderType;
        string mode = SelectedSendMode;
        bool teams = type == "teams";
        bool zoom = type == "zoom";
        bool google = type == "googlechat";
        bool discord = type == "discord";
        bool botApi = discord ? mode is "auto" or "bot" : !teams && !google;
        bool webhook = teams || google || (discord && mode is "auto" or "webhook");

        SetRowVisible(_lblSendMode, _cmbSendMode, discord);
        SetRowVisible(_lblTenantId, _txtTenantId, teams);
        SetRowVisible(_lblClientId, _txtClientId, teams);
        SetRowVisible(_lblChatId, _txtChatId, teams);
        SetRowVisible(_lblAccountId, _txtAccountId, zoom);
        _lblGoogleNote.Visible = google;
        SetRowVisible(_lblWebhook, _pnlWebhook, webhook);
        SetRowVisible(_lblCredential, _cmbCredential, !discord || mode is "auto" or "bot");
        SetRowVisible(_lblTarget, _txtTarget, !discord || mode is "auto" or "bot");
        _lblTarget.Text = discord ? "Channel id:" : "Target:";
        _lblCredential.Text = discord ? "Bot token:" : "Credential:";

        _lblHint.Text = type switch
        {
            "discord" => mode switch
            {
                "webhook" => "The webhook URL carries its own secret, so no credential is needed. " +
                    "A webhook can only send — to read replies back, use the bot API.",
                "bot" => "Select a credential whose Secret is a bot token and set Channel id to the " +
                    "channel's id. The bot needs Send Messages and Read Message History there.",
                _ => "Sends through the webhook URL when one is set, otherwise through the bot API. " +
                    "Receiving replies always needs the credential and channel id.",
            },
            "teams" => "Webhook URL (Workflows incoming webhook) is used to send. For receiving, " +
                "fill tenant/client/chat ids and select a credential holding the client secret.",
            "slack" => "Credential Secret = bot token (xoxb-...). Target = channel id. The bot " +
                "needs chat:write and channels:history and must be invited to the channel.",
            "googlechat" => "Webhook URL sends. Target = spaces/AAAA. For receiving, select a " +
                "credential whose Secret is the service-account JSON.",
            "zoom" => "Credential Username = client id, Secret = client secret of a " +
                "Server-to-Server OAuth app. Target = channel id.",
            _ => string.Empty,
        };
    }

    private static void SetRowVisible(Label label, Control input, bool visible)
    {
        label.Visible = visible;
        input.Visible = visible;
    }

    /// <summary>Builds a channel config from the current field values (without validation).</summary>
    private ChatChannelConfig BuildConfig(int id)
    {
        string type = SelectedProviderType;
        Dictionary<string, string> config = [];
        if (type == "teams")
        {
            if (_txtTenantId.Text.Trim().Length > 0) config["tenantId"] = _txtTenantId.Text.Trim();
            if (_txtClientId.Text.Trim().Length > 0) config["clientId"] = _txtClientId.Text.Trim();
            if (_txtChatId.Text.Trim().Length > 0) config["chatId"] = _txtChatId.Text.Trim();
        }
        else if (type == "zoom" && _txtAccountId.Text.Trim().Length > 0)
        {
            config["accountId"] = _txtAccountId.Text.Trim();
        }

        // "auto" is what every channel did before the choice existed, so it stays out of the stored
        // document and only a deliberate deviation is written down.
        if (type == "discord" && SelectedSendMode != "auto") config["sendMode"] = SelectedSendMode;

        return new ChatChannelConfig
        {
            Id = id,
            Name = _txtName.Text.Trim(),
            ProviderType = type,
            Target = _txtTarget.Text.Trim(),
            CredentialName = SelectedCredentialName,
            WebhookUrl = _txtWebhook.Text.Trim().Length > 0 ? _txtWebhook.Text.Trim() : null,
            ConfigJson = config.Count > 0 ? JsonSerializer.Serialize(config) : null,
            Enabled = _chkEnabled.Checked,
            PollIntervalSeconds = (int)_nudPollInterval.Value,
            AllowedRepliers = _txtAllowedRepliers.Text.Trim(),
        };
    }

    private void LoadConfig(ChatChannelConfig config)
    {
        _txtName.Text = config.Name;
        int providerIndex = Array.FindIndex(Providers, p => p.Type == config.ProviderType);
        _cmbProvider.SelectedIndex = providerIndex >= 0 ? providerIndex : 0;
        _txtTarget.Text = config.Target;
        _cmbCredential.SelectedItem = config.CredentialName ?? NoCredentialItem;
        if (_cmbCredential.SelectedIndex < 0)
            _cmbCredential.SelectedIndex = 0;
        _txtWebhook.Text = config.WebhookUrl ?? string.Empty;
        _nudPollInterval.Value = Math.Clamp(config.PollIntervalSeconds, (int)_nudPollInterval.Minimum, (int)_nudPollInterval.Maximum);
        _txtAllowedRepliers.Text = config.AllowedRepliers ?? string.Empty;
        _chkEnabled.Checked = config.Enabled;

        if (!string.IsNullOrWhiteSpace(config.ConfigJson))
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(config.ConfigJson);
                _txtTenantId.Text = ChatProviderSupport.GetStringOrNull(document.RootElement, "tenantId") ?? string.Empty;
                _txtClientId.Text = ChatProviderSupport.GetStringOrNull(document.RootElement, "clientId") ?? string.Empty;
                _txtChatId.Text = ChatProviderSupport.GetStringOrNull(document.RootElement, "chatId") ?? string.Empty;
                _txtAccountId.Text = ChatProviderSupport.GetStringOrNull(document.RootElement, "accountId") ?? string.Empty;
                string mode = ChatProviderSupport.GetStringOrNull(document.RootElement, "sendMode") ?? "auto";
                int modeIndex = Array.FindIndex(SendModes, m => m.Mode == mode);
                _cmbSendMode.SelectedIndex = modeIndex >= 0 ? modeIndex : 0;
            }
            catch (JsonException)
            {
                // Malformed stored config: leave the fields empty.
            }
        }

        UpdateProviderFields();
    }

    /// <summary>Validates the fields; shows a message and returns false when invalid.</summary>
    private bool ValidateFields()
    {
        ChatChannelConfig config = BuildConfig(0);

        if (config.Name.Length == 0)
            return Fail("Name is required.");

        bool webhookProvider = config.ProviderType is "teams" or "googlechat";
        string mode = SelectedSendMode;
        bool discordWebhook = config.ProviderType == "discord" && mode is "webhook" or "auto";
        if (!webhookProvider && !discordWebhook && config.Target.Length == 0)
            return Fail("Target (channel id) is required for this provider.");

        if (webhookProvider && string.IsNullOrWhiteSpace(config.WebhookUrl))
            return Fail("A webhook URL is required to send on this provider.");

        if (config.ProviderType == "discord" && mode == "webhook" && string.IsNullOrWhiteSpace(config.WebhookUrl))
            return Fail("This channel is set to send through a webhook but has no webhook URL.");

        if (config.ProviderType == "discord" && mode == "bot")
        {
            if (config.Target.Length == 0)
                return Fail("Sending through the bot API needs a channel id.");
            if (config.CredentialName is null)
                return Fail("Sending through the bot API needs a credential holding the bot token.");
        }

        if (!string.IsNullOrWhiteSpace(config.WebhookUrl) &&
            (!Uri.TryCreate(config.WebhookUrl, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps))
        {
            return Fail("The webhook URL must be an absolute https URL.");
        }

        if (config.ProviderType == "googlechat" && config.Target.Length > 0 &&
            !config.Target.StartsWith("spaces/", StringComparison.OrdinalIgnoreCase))
        {
            return Fail("The Google Chat target must look like 'spaces/AAAA'.");
        }

        if (config.ProviderType == "zoom" &&
            ChatProviderSupport.GetConfigValue(config, "accountId") is null)
        {
            return Fail("Account id is required for Zoom (Server-to-Server OAuth app).");
        }

        return true;

        bool Fail(string message)
        {
            MessageBox.Show(this, message, "Validation Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
    }

    private void BtnOk_Click(object? sender, EventArgs e)
    {
        if (ValidateFields())
            DialogResult = DialogResult.OK;
    }

    private async void BtnTest_Click(object? sender, EventArgs e)
    {
        if (!ValidateFields())
            return;

        ChatChannelConfig config = BuildConfig(0);
        IChatProvider provider = _factory.GetProvider(config);

        _btnTest.Enabled = false;
        try
        {
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(30));
            string sentId = await provider.SendAsync(config,
                $"Test message from the Kaeo LLM Proxy Chat Interface module ({DateTime.UtcNow:u}).",
                cts.Token);

            MessageBox.Show(this,
                "Test message sent successfully." + (sentId.Length > 0 ? $"\nMessage id: {sentId}" : string.Empty),
                "Test Succeeded", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (OperationCanceledException)
        {
            MessageBox.Show(this, "The test message timed out.", "Test Failed",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or IOException or JsonException or TaskCanceledException)
        {
            MessageBox.Show(this, $"Test failed: {ex.Message}", "Test Failed",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _btnTest.Enabled = true;
        }
    }

    /// <summary>
    /// Shows the modal add/edit dialog. Returns the edited channel on OK, or null when
    /// cancelled. Duplicate-name handling is done by the caller.
    /// </summary>
    public static ChatChannelConfig? ShowAddEditDialog(
        IWin32Window owner, ISecretProvider secrets, IReadOnlyList<string> credentialNames, ChatChannelConfig? existing = null)
    {
        using ChatChannelDialog dlg = new(secrets, credentialNames);

        if (existing is not null)
        {
            dlg.Text = "Edit Chat Channel";
            dlg.LoadConfig(existing);
        }
        else
        {
            dlg.Text = "Add Chat Channel";
        }

        return dlg.ShowDialog(owner) == DialogResult.OK ? dlg.BuildConfig(existing?.Id ?? 0) : null;
    }
}