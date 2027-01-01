using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;
using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Services;
using Kaeo.LlmProxy.Infrastructure;
using Kaeo.LlmProxy.VSExtension.Core;

namespace Kaeo.LlmProxy;

/// <summary>
/// Modal dialog for editing advanced per-model configuration that is not
/// displayed in the main mappings grid. The dialog blocks the main window
/// while open (ShowDialog).
/// </summary>
internal sealed class ModelMappingDialog : Form
{
    private const string NoneLabel = "(None)";

    private readonly Panel _pnlScroll = new();
    private readonly TableLayoutPanel _tlpMain = new();
    private readonly Label _lblProxyName = new();
    private readonly TextBox _txtProxyName = new();
    private readonly Label _lblUpstreamUrl = new();
    private readonly ComboBox _cmbUpstreamUrl = new();
    private readonly Label _lblUpstreamType = new();
    private readonly ComboBox _cmbUpstreamType = new();
    private readonly Label _lblModelType = new() { Text = "Model type" };
    private readonly ComboBox _cmbModelType = new();
    private readonly Label _lblFlow = new() { Text = "Decision flow" };
    private readonly ComboBox _cmbFlow = new();
    private readonly Label _lblCredential = new();
    private readonly ComboBox _cmbCredential = new();
    private readonly Label _lblModelName = new();
    private readonly ComboBox _cmbModelName = new();
    private readonly Button _btnFetchModels = new();
    private readonly Button _btnModelInfo = new();
    private readonly FlowLayoutPanel _flpModelButtons = new();
    private readonly Label _lblModelInfoStatus = new() { AutoSize = true, MaximumSize = new Size(460, 0), ForeColor = SystemColors.GrayText, Margin = new Padding(0, 2, 0, 2) };
    private readonly Label _lblStoredPrompt = new();
    private readonly ComboBox _cmbStoredPrompt = new();
    private readonly Label _lblContextSummarizeModel = new();
    private readonly ComboBox _cmbContextSummarizeModel = new();
    private readonly Label _lblUpstreamTimeout = new();
    private readonly TextBox _txtUpstreamTimeout = new();
    private readonly Label _lblConnectRetry = new();
    private readonly TextBox _txtConnectRetries = new();
    private readonly TextBox _txtConnectBackoffMs = new();
    private readonly Label _lblContextWindow = new();
    private readonly TextBox _txtContextWindow = new();
    private readonly Label _lblProactiveOverflowPercent = new();
    private readonly NumericUpDown _nudProactiveOverflowPercent = new();
    private readonly Label _lblProactiveOverflowTokens = new();
    private readonly NumericUpDown _nudProactiveOverflowTokens = new();
    private readonly GroupBox _grpCompaction = new();
    private readonly TableLayoutPanel _tlpCompaction = new();
    private readonly Label _lblAutoCompactPaths = new();
    private readonly ComboBox _cmbAutoCompactPaths = new();
    private readonly CheckBox _chkRedirectManualCompaction = new();
        // The status text describes the effective compaction behavior in a couple of sentences, so
    // the label needs to wrap inside the dialog rather than grow sideways: AutoSize combined with
    // a MaximumSize width is the WinForms pattern for a wrapping, self-sizing label.
    private readonly Label _lblCompactionStatus = new()
    {
        AutoSize = true,
        MaximumSize = new Size(460, 0),
        ForeColor = SystemColors.GrayText,
        Margin = new Padding(0, 2, 0, 2)
    };
    private readonly Label _lblTemperature = new();
    private readonly NumericUpDown _nudTemperature = new();
    private readonly Label _lblRepeatPenalty = new();
    private readonly NumericUpDown _nudRepeatPenalty = new();
    private readonly Label _lblReasoningEffortPriority = new();
    private readonly ComboBox _cmbReasoningEffortPriority = new();
    private readonly Label _lblReasoningEffortValues = new();
    private readonly TextBox _txtReasoningEffortValues = new();
    private readonly Label _lblReasoningEffort = new();
    private readonly ComboBox _cmbReasoningEffort = new();
    private readonly Label _lblReasoningEffortFormats = new();
    private readonly CheckedListBox _lstReasoningEffortFormats = new();
    private readonly CheckBox _chkIsEnabled = new();
    private readonly CheckBox _chkHidden = new();
    private readonly CheckBox _chkAutoManaged = new();
    private readonly Label _lblTempPriority = new();
    private readonly ComboBox _cmbTempPriority = new();
    private readonly Label _lblRepeatPenaltyPriority = new();
    private readonly ComboBox _cmbRepeatPenaltyPriority = new();
    private readonly CheckBox _chkEnableThinkingCompatibility = new();
    private readonly GroupBox _grpThinkingReasoning = new();
    private readonly TableLayoutPanel _tlpThinkingReasoning = new();
    private readonly Label _lblThinkingHandling = new();
    private readonly ComboBox _cmbThinkingHandling = new();
    private readonly GroupBox _grpClientCapabilities = new();
    private readonly TableLayoutPanel _tlpCapGroup = new();
    private readonly FlowLayoutPanel _flpCapButtons = new();
    private readonly Button _btnCapAutoDetect = new();
    private readonly Button _btnCapDefaults = new();
    private readonly Button _btnCapAdd = new();
    private readonly Button _btnCapRemove = new();
    private readonly Label _lblCapStatus = new() { AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(0, 2, 0, 4) };
    private readonly DataGridView _dgvCapabilities = new();
    private readonly CheckBox _chkEnableSseKeepAlive = new();
    private readonly CheckBox _chkEnableHeartbeats = new();
    private readonly CheckBox _chkRedactRequestBodies = new();
    private readonly CheckBox _chkRedactResponseBodies = new();
    private readonly CheckBox _chkRedactSensitiveJsonFields = new();
    private readonly GroupBox _grpRedaction = new();
    private readonly TableLayoutPanel _tlpRedaction = new();
    private readonly GroupBox _grpCopilotCompat = new();
    private readonly TableLayoutPanel _tlpCopilotCompat = new();
    private readonly CheckBox _chkEnableCopilotCompatibility = new();
    private readonly CheckBox _chkForwardClientAuthorization = new();
    private readonly CheckBox _chkEnableIncludeUsage = new();
    private readonly CheckBox _chkEnableApiTranslation = new();
    private readonly GroupBox _grpApiTranslation = new();
    private readonly TableLayoutPanel _tlpApiTranslation = new();
    private readonly Label _lblAnthropicMaxTokens = new();
    private readonly NumericUpDown _numAnthropicMaxTokens = new();
    private readonly Label _lblAnthropicApiVersion = new();
    private readonly TextBox _txtAnthropicApiVersion = new();
    private readonly Label _lblApiTranslationInfo = new();
    // The status text explains in prose what Copilot compatibility does, so the label needs to wrap
    // inside the dialog rather than grow sideways: AutoSize combined with a MaximumSize width is the
    // WinForms pattern for a wrapping, self-sizing label (same as _lblCompactionStatus).
    private readonly Label _lblCopilotCompatStatus = new()
    {
        AutoSize = true,
        MaximumSize = new Size(460, 0),
        ForeColor = SystemColors.GrayText,
        Margin = new Padding(0, 2, 0, 2)
    };
    private readonly FlowLayoutPanel _flpButtons = new();
    private readonly Button _btnOk = new();
    private readonly Button _btnCancel = new();
    private readonly ToolTip _toolTip = new();

    // Registered on the UI thread while the dialog is open so mouse-wheel notches scroll the
    // content panel instead of changing a focused ComboBox/NumericUpDown value.
    private WheelScrollFilter? _wheelFilter;

    // Cancelled when the dialog closes so in-flight fetch/detect calls stop and their
    // continuations never touch disposed controls.
    private readonly CancellationTokenSource _dialogCts = new();

    private string _upstreamUrl = string.Empty;
    private AppSettings? _settings;
    private StatisticsService? _stats;
    private readonly Dictionary<string, int> _compactModelNameToId = [];

    // Set while ShowConfigureDialog populates controls so model-name change events do not
    // prefill reasoning effort values over the values being loaded.
    private bool _suppressReasoningPrefill;

    public ModelMappingDialog()
    {
        InitializeUi();
        _cmbUpstreamUrl.TextChanged += (_, _) => _upstreamUrl = _cmbUpstreamUrl.Text.Trim();
        // The status label describes the effective compaction behavior, so every control that
        // feeds a gate must refresh it: the compaction model, the redirect checkbox, the
        // auto-compact path selection, and both threshold nudges.
        _cmbContextSummarizeModel.SelectedIndexChanged += (_, _) => UpdateCompactionStatus();
        _chkRedirectManualCompaction.CheckedChanged += (_, _) => UpdateCompactionStatus();
        _cmbAutoCompactPaths.SelectedIndexChanged += (_, _) => UpdateCompactionStatus();
        _nudProactiveOverflowPercent.ValueChanged += (_, _) => UpdateCompactionStatus();
        _nudProactiveOverflowTokens.ValueChanged += (_, _) => UpdateCompactionStatus();
        _txtContextWindow.TextChanged += (_, _) => UpdateCompactionStatus();
        // The Copilot compatibility status label describes what the toggle does, so refresh it live.
        _chkEnableCopilotCompatibility.CheckedChanged += (_, _) => UpdateCopilotCompatStatus();
        _toolTip.SetToolTip(
            _cmbUpstreamUrl,
            "Base URL of the OpenAI-compatible upstream, e.g. http://localhost:11434 or\n"
            + "https://provider.example/compatible-mode/v1. A trailing \"/v1\" is handled\n"
            + "automatically and won't be duplicated in requests.");
    }

    /// <summary>
    /// Updates the inline help under the compaction controls so the user always sees what the
    /// current selection actually does. The text is derived from the same gates the proxy
    /// enforces — the Auto-Compact Paths selection, the threshold, the Compaction Model and the
    /// redirect checkbox — so it cannot claim compaction is active when the proxy would do nothing.
    /// </summary>
    private void UpdateCompactionStatus()
    {
        bool hasTarget = _cmbContextSummarizeModel.SelectedItem is not null
            && !string.Equals(_cmbContextSummarizeModel.SelectedItem.ToString(), NoneLabel, StringComparison.OrdinalIgnoreCase);
        AutoCompactPaths paths = AutoCompactPaths;
        int threshold = EffectiveThresholdTokens();

        // Automatic compaction needs all three: a path selection, a non-zero threshold, and a
        // compaction model. Report the first missing piece so the user knows what to fix.
        string autoState = paths switch
        {
            Core.Models.AutoCompactPaths.None => "Automatic compaction: OFF (Auto-Compact Paths is Disabled).",
            _ when threshold <= 0 => "Automatic compaction: will not run — set a compaction threshold above.",
            _ when !hasTarget => "Automatic compaction: will not run — select a Compaction Model.",
            _ => $"Automatic compaction: ON for {paths.ToDisplayName()}, above ~{threshold:N0} tokens, using {_cmbContextSummarizeModel.SelectedItem}.",
        };

        // Manual compaction always reaches a model. A Copilot-detected summarization is routed by the
        // Settings tab's global Copilot compaction switch instead of anything on this dialog, so the
        // per-mapping redirect wording has to say so rather than imply it wins for Copilot.
        string manualState =
            $"Manual /compact (Copilot detected): controlled by the global Copilot compaction settings on "
            + $"the Settings tab, not by this dialog.\n"
            + (hasTarget && RedirectManualCompaction
                ? $"Manual /compact from other tools: redirected to the compaction model ({_cmbContextSummarizeModel.SelectedItem})."
                : hasTarget
                    ? "Manual /compact from other tools: forwarded to the model named in the request (redirect unchecked). Select 'Redirect manual compaction' to use the compaction model instead."
                    : "Manual /compact from other tools: forwarded to the model named in the request — no compaction model is selected.");

        _lblCompactionStatus.Text = $"{autoState}{Environment.NewLine}{manualState}";
    }

    /// <summary>
    /// Updates the inline help under the Copilot Compatibility controls so the user sees what the
    /// toggle does. When enabled the proxy guarantees a well-formed OpenAI SSE stream (terminal
    /// <c>data: [DONE]</c>, a synthesized usage chunk when the client asked for one, and an error
    /// frame rather than a silent close); when disabled the upstream's stream is relayed untouched.
    /// </summary>
    private void UpdateCopilotCompatStatus()
    {
        _lblCopilotCompatStatus.Text = EnableCopilotCompatibility
            ? "Copilot compatibility: ON. The proxy strips stream_options from the upstream request, "
              + "guarantees the SSE stream ends with data: [DONE], synthesizes the terminal usage "
              + "chunk the client asked for, and reports post-header failures as an error frame "
              + "instead of a silent close. Use for Microsoft.Extensions.AI clients such as Visual "
              + "Studio Copilot, which otherwise hang awaiting a stream end that never arrives."
            : "Copilot compatibility: OFF. The upstream's stream is relayed byte-for-byte. Turn this "
              + "on if a Microsoft.Extensions.AI client (e.g. Visual Studio Copilot) hangs or never "
              + "finishes a streamed response.";
    }

    /// <summary>
    /// Mirrors <see cref="ModelMapping.GetProactiveOverflowThreshold"/>: the absolute token value
    /// wins over the percentage, and the percentage is resolved against the effective context
    /// window. Returns 0 when no threshold is configured.
    /// </summary>
    private int EffectiveThresholdTokens() => ModelMapping.ResolveProactiveOverflowThreshold(
        (int)_nudProactiveOverflowTokens.Value,
        (int)_nudProactiveOverflowPercent.Value,
        ContextWindowTokens > 0 ? ContextWindowTokens : ModelMapping.DefaultContextWindowTokens);

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _wheelFilter = new WheelScrollFilter(this);
        Application.AddMessageFilter(_wheelFilter);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        if (_wheelFilter is not null)
        {
            Application.RemoveMessageFilter(_wheelFilter);
            _wheelFilter = null;
        }
        _dialogCts.Cancel();
        _dialogCts.Dispose();
        _toolTip.Dispose();
        base.OnFormClosed(e);
    }

    /// <summary>
    /// Routes mouse-wheel notches to the scrollable content panel instead of the focused
    /// control. A ComboBox or NumericUpDown with focus would otherwise change its own value
    /// as the user scrolls, making it easy to corrupt several settings at once. The wheel is
    /// a WM_MOUSEWHEEL message handled by the focused control's native window (not a key
    /// event), so it is intercepted here via an <see cref="IMessageFilter"/> scoped to this
    /// form's controls.
    /// </summary>
    private sealed class WheelScrollFilter : IMessageFilter
    {
        private const int WmMouseWheel = 0x020A;

        private readonly Form _form;

        public WheelScrollFilter(Form form)
        {
            _form = form;
        }

        public bool PreFilterMessage(ref Message m)
        {
            if (m.Msg != WmMouseWheel)
                return false;

            // Only act when the wheel is over one of this form's controls (the form itself or
            // any descendant). Control.FromHandle returns the control whose window received
            // the message; for a ComboBox/NumericUpDown that is the control itself.
            Control? control = Control.FromHandle(m.HWnd);
            if (control is null || !IsWithinForm(control))
                return false;

            // Only ComboBox and NumericUpDown change their value in response to the wheel.
            // Swallow the notch when it lands on one of those so scrolling the dialog can no
            // longer change a setting. For every other control (labels, group boxes, the panel
            // background) return false so the panel's native auto-scroll still works.
            return control is ComboBox or NumericUpDown;
        }

        /// <summary>
        /// Walks the parent chain to determine whether <paramref name="control"/> is the form
        /// itself or a descendant of it. <see cref="Control.Contains"/> only checks direct
        /// children, but the wheel target is typically nested (e.g. a ComboBox inside the
        /// layout panel), so the full ancestor chain must be examined.
        /// </summary>
        private bool IsWithinForm(Control? control)
        {
            Control? current = control;
            while (current is not null)
            {
                if (ReferenceEquals(current, _form))
                    return true;
                current = current.Parent;
            }
            return false;
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private string? StoredPromptName
    {
        get
        {
            string? value = _cmbStoredPrompt.SelectedItem?.ToString();
            return string.Equals(value, NoneLabel, StringComparison.OrdinalIgnoreCase)
                ? null
                : value;
        }
        set
        {
            string target = string.IsNullOrWhiteSpace(value) ? NoneLabel : value!;
            int idx = _cmbStoredPrompt.FindStringExact(target);
            _cmbStoredPrompt.SelectedIndex = idx >= 0 ? idx : 0;
        }
    }

    /// <summary>
    /// The Compaction Model dropdown, addressed by proxy name — the same convention this dialog
    /// already uses for <see cref="StoredPromptName"/> and <see cref="CredentialName"/>.
    /// </summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private string? ContextSummarizeModelName
    {
        get
        {
            string? value = _cmbContextSummarizeModel.SelectedItem?.ToString();
            return string.Equals(value, NoneLabel, StringComparison.OrdinalIgnoreCase)
                ? null
                : value;
        }
        set
        {
            string target = string.IsNullOrWhiteSpace(value) ? NoneLabel : value!;
            int idx = _cmbContextSummarizeModel.FindStringExact(target);
            _cmbContextSummarizeModel.SelectedIndex = idx >= 0 ? idx : 0;
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private string? CredentialName
    {
        get
        {
            string? value = _cmbCredential.SelectedItem?.ToString();
            return string.Equals(value, NoneLabel, StringComparison.OrdinalIgnoreCase)
                ? null
                : value;
        }
        set
        {
            string target = string.IsNullOrWhiteSpace(value) ? NoneLabel : value!;
            int idx = _cmbCredential.FindStringExact(target);
            _cmbCredential.SelectedIndex = idx >= 0 ? idx : 0;
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private bool RedactRequestBodies
    {
        get => _chkRedactRequestBodies.Checked;
        set => _chkRedactRequestBodies.Checked = value;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private bool RedactResponseBodies
    {
        get => _chkRedactResponseBodies.Checked;
        set => _chkRedactResponseBodies.Checked = value;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private bool RedactSensitiveJsonFields
    {
        get => _chkRedactSensitiveJsonFields.Checked;
        set => _chkRedactSensitiveJsonFields.Checked = value;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private SamplingPriority TemperaturePriority
    {
        get => (_cmbTempPriority.SelectedItem as SamplingPriorityOption)?.Priority ?? SamplingPriority.ClientApp;
        set => SelectSamplingPriority(_cmbTempPriority, value);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private SamplingPriority RepeatPenaltyPriority
    {
        get => (_cmbRepeatPenaltyPriority.SelectedItem as SamplingPriorityOption)?.Priority ?? SamplingPriority.ClientApp;
        set => SelectSamplingPriority(_cmbRepeatPenaltyPriority, value);
    }

    private static void SelectSamplingPriority(ComboBox combo, SamplingPriority value)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (((SamplingPriorityOption)combo.Items[i]!).Priority == value)
            {
                combo.SelectedIndex = i;
                return;
            }
        }

        combo.SelectedIndex = 0;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private bool EnableThinkingCompatibility
    {
        get => _chkEnableThinkingCompatibility.Checked;
        set => _chkEnableThinkingCompatibility.Checked = value;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private bool Hidden
    {
        get => _chkHidden.Checked;
        set => _chkHidden.Checked = value;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private bool EnableSseKeepAlive
    {
        get => _chkEnableSseKeepAlive.Checked;
        set => _chkEnableSseKeepAlive.Checked = value;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private bool EnableCopilotCompatibility
    {
        get => _chkEnableCopilotCompatibility.Checked;
        set
        {
            _chkEnableCopilotCompatibility.Checked = value;
            UpdateCopilotCompatStatus();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private bool EnableHeartbeats
    {
        get => _chkEnableHeartbeats.Checked;
        set => _chkEnableHeartbeats.Checked = value;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private bool ForwardClientAuthorization
    {
        get => _chkForwardClientAuthorization.Checked;
        set => _chkForwardClientAuthorization.Checked = value;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private bool EnableIncludeUsage
    {
        get => _chkEnableIncludeUsage.Checked;
        set => _chkEnableIncludeUsage.Checked = value;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private bool EnableApiTranslation
    {
        get => _chkEnableApiTranslation.Checked;
        set => _chkEnableApiTranslation.Checked = value;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private int AnthropicMaxTokens
    {
        get => (int)_numAnthropicMaxTokens.Value;
        set => _numAnthropicMaxTokens.Value = Math.Clamp(value, (int)_numAnthropicMaxTokens.Minimum, (int)_numAnthropicMaxTokens.Maximum);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private string AnthropicApiVersion
    {
        get => _txtAnthropicApiVersion.Text.Trim();
        set => _txtAnthropicApiVersion.Text = value;
    }

    /// <summary>
    /// The capability tokens currently enabled in the Model Capabilities table, returned in
    /// canonical order (known tokens first, then custom tokens in row order; deduped). Disabled
    /// rows and blank rows are excluded.
    /// </summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private List<string> Capabilities
    {
        get
        {
            List<string> tokens = [];
            foreach (DataGridViewRow row in _dgvCapabilities.Rows)
            {
                if (row.IsNewRow)
                    continue;
                bool enabled = row.Cells[1].Value is true;
                string? token = row.Cells[0].Value?.ToString();
                if (enabled && !string.IsNullOrWhiteSpace(token))
                    tokens.Add(token.Trim());
            }
            return ModelCapabilities.Normalize(tokens);
        }
        set
        {
            _dgvCapabilities.Rows.Clear();
            var capColumn = (DataGridViewComboBoxColumn?)_dgvCapabilities.Columns["_colCapCapability"];
            if (capColumn is null) return;
            foreach (string? token in value ?? [])
            {
                if (token is null) continue;
                if (!capColumn.Items.Contains(token))
                    capColumn.Items.Add(token);
                int idx = _dgvCapabilities.Rows.Add();
                DataGridViewRow row = _dgvCapabilities.Rows[idx];
                row.Cells[0].Value = token;
                row.Cells[1].Value = true;
            }
            PruneUnusedCustomCapabilityItems();
        }
    }



    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private int UpstreamTimeoutSeconds
    {
        get => int.TryParse(_txtUpstreamTimeout.Text, out int v) && v > 0 ? v : 300;
        set => _txtUpstreamTimeout.Text = value <= 0 ? "300" : value.ToString();
    }

    private int UpstreamConnectRetries
    {
        get => int.TryParse(_txtConnectRetries.Text, out int v) ? Math.Clamp(v, 0, 5) : 2;
        set => _txtConnectRetries.Text = value.ToString();
    }

    private int UpstreamConnectRetryBackoffMs
    {
        get => int.TryParse(_txtConnectBackoffMs.Text, out int v) && v > 0 ? v : 1000;
        set => _txtConnectBackoffMs.Text = value <= 0 ? "1000" : value.ToString();
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private int ContextWindowTokens
    {
        get => int.TryParse(_txtContextWindow.Text, out int v) && v >= 0 ? v : 0;
        set => _txtContextWindow.Text = value <= 0 ? string.Empty : value.ToString();
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private int ProactiveOverflowPercent
    {
        get => (int)_nudProactiveOverflowPercent.Value;
        set => _nudProactiveOverflowPercent.Value = Math.Clamp(value, 0, 100);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private int ProactiveOverflowTokens
    {
        get => (int)_nudProactiveOverflowTokens.Value;
        set => _nudProactiveOverflowTokens.Value = Math.Clamp(value, 0, (int)_nudProactiveOverflowTokens.Maximum);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private AutoCompactPaths AutoCompactPaths
    {
        get => _cmbAutoCompactPaths.SelectedItem is AutoCompactPathOption opt ? opt.Value : AutoCompactPaths.None;
        set
        {
            for (int i = 0; i < _cmbAutoCompactPaths.Items.Count; i++)
            {
                if (((AutoCompactPathOption)_cmbAutoCompactPaths.Items[i]!).Value == value)
                {
                    _cmbAutoCompactPaths.SelectedIndex = i;
                    return;
                }
            }
            _cmbAutoCompactPaths.SelectedIndex = 0;
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private bool RedirectManualCompaction
    {
        get => _chkRedirectManualCompaction.Checked;
        set => _chkRedirectManualCompaction.Checked = value;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private ThinkingMode ThinkingMode
    {
        get => (_cmbThinkingHandling.SelectedItem as ThinkingModeOption)?.Mode ?? ThinkingMode.LeaveInline;
        set
        {
            for (int i = 0; i < _cmbThinkingHandling.Items.Count; i++)
            {
                if (((ThinkingModeOption)_cmbThinkingHandling.Items[i]!).Mode == value)
                {
                    _cmbThinkingHandling.SelectedIndex = i;
                    return;
                }
            }

            _cmbThinkingHandling.SelectedIndex = 0;
        }
    }

    private static decimal ClampDecimal(double value, decimal min, decimal max, decimal fallback)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
            return fallback;

        decimal decimalValue = (decimal)value;
        if (decimalValue < min)
            return min;
        if (decimalValue > max)
            return max;

        return decimalValue;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private double Temperature
    {
        get => (double)_nudTemperature.Value;
        set => _nudTemperature.Value = ClampDecimal(value, _nudTemperature.Minimum, _nudTemperature.Maximum, 0.7M);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private double RepeatPenalty
    {
        get => (double)_nudRepeatPenalty.Value;
        set => _nudRepeatPenalty.Value = ClampDecimal(value, _nudRepeatPenalty.Minimum, _nudRepeatPenalty.Maximum, 1.0M);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private SamplingPriority ReasoningEffortPriority
    {
        get => (_cmbReasoningEffortPriority.SelectedItem as SamplingPriorityOption)?.Priority ?? SamplingPriority.ClientApp;
        set => SelectSamplingPriority(_cmbReasoningEffortPriority, value);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private string? ReasoningEffort
    {
        get
        {
            string value = _cmbReasoningEffort.Text.Trim();
            return value.Length == 0 ? null : value;
        }
        set => _cmbReasoningEffort.Text = value ?? string.Empty;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private List<string> ReasoningEffortValues
    {
        get => ParseReasoningEffortValues(_txtReasoningEffortValues.Text);
        set => _txtReasoningEffortValues.Text = string.Join(", ", value);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    private ReasoningEffortFormat ReasoningEffortFormat
    {
        get
        {
            ReasoningEffortFormat format = default;
            foreach (ReasoningEffortFormatOption option in _lstReasoningEffortFormats.CheckedItems)
                format |= option.Format;

            // Nothing selected degrades to Legacy so Proxy priority always injects a shape.
            return format == default ? ReasoningEffortFormat.Legacy : format;
        }
        set
        {
            for (int i = 0; i < _lstReasoningEffortFormats.Items.Count; i++)
            {
                ReasoningEffortFormatOption option = (ReasoningEffortFormatOption)_lstReasoningEffortFormats.Items[i]!;
                _lstReasoningEffortFormats.SetItemChecked(i, value.HasFlag(option.Format));
            }
        }
    }

    private static List<string> ParseReasoningEffortValues(string raw) =>
        [.. raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    /// <summary>
    /// Prefills the reasoning effort values and selection from a known model profile when the
    /// values field is empty and the model name matches a known family (e.g. glm-5.x,
    /// deepseek-v4, kimi-k3, qwen3.8-max).
    /// </summary>
    private void TryPrefillReasoningEffortProfile(string? modelName)
    {
        if (_suppressReasoningPrefill)
            return;

        if (_txtReasoningEffortValues.Text.Trim().Length > 0)
            return;

        if (!ReasoningEffortProfiles.TryGetProfile(modelName, out IReadOnlyList<string> values, out string defaultValue))
            return;

        _txtReasoningEffortValues.Text = string.Join(", ", values);
        _cmbReasoningEffort.Text = defaultValue;
    }

    /// <summary>
    /// Repopulates the reasoning effort selection dropdown with the values entered in the
    /// comma-separated list, preserving the current selection.
    /// </summary>
    private void PopulateReasoningEffortOptions()
    {
        string current = _cmbReasoningEffort.Text;
        _cmbReasoningEffort.Items.Clear();

        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (string value in ParseReasoningEffortValues(_txtReasoningEffortValues.Text))
        {
            if (seen.Add(value))
                _cmbReasoningEffort.Items.Add(value);
        }

        _cmbReasoningEffort.Text = current;
    }

    private void UpdateReasoningEffortControlStates()
    {
        // Reasoning effort values and selection should only be editable when the
        // priority is set to Proxy Priority. Under other priorities the proxy
        // either omits the field (Provider) or passes through the client value
        // (ClientApp) so editing here is not applicable.
        bool enabled = ReasoningEffortPriority == SamplingPriority.Proxy;
        _txtReasoningEffortValues.Enabled = enabled;
        _cmbReasoningEffort.Enabled = enabled;
        // The payload formats only matter under Proxy Priority, the only mode that injects.
        _lstReasoningEffortFormats.Enabled = ReasoningEffortPriority == SamplingPriority.Proxy;
    }

    /// <summary>
    /// Enables or disables sampling-related value controls (temperature / repeat penalty)
    /// based on their configured priority. Values are only editable when the priority
    /// is set to Proxy so the proxy can override the client.
    /// </summary>
    private void UpdateSamplingControlStates()
    {
        _nudTemperature.Enabled = TemperaturePriority == SamplingPriority.Proxy;
        _nudRepeatPenalty.Enabled = RepeatPenaltyPriority == SamplingPriority.Proxy;
    }

    private void PopulateStoredPrompts(IEnumerable<StoredPrompt> instructionSets)
    {
        _cmbStoredPrompt.Items.Clear();
        _cmbStoredPrompt.Items.Add(NoneLabel);
        foreach (StoredPrompt set in instructionSets)
        {
            _cmbStoredPrompt.Items.Add(set.Name);
        }
        _cmbStoredPrompt.SelectedIndex = 0;
    }

    /// <summary>
    /// Populates the context-summarize (/compact) model dropdown with the proxy names of all
    /// configured model mappings. The compact model is the smaller/faster model that a mapping's
    /// /compact requests are transparently redirected to.
    /// </summary>
    private void PopulateContextSummarizeModels()
    {
        _cmbContextSummarizeModel.Items.Clear();
        _cmbContextSummarizeModel.Items.Add(NoneLabel);
        _compactModelNameToId.Clear();
        if (_settings is not null)
        {
            foreach (ModelMapping m in _settings.ModelMappings)
            {
                if (!string.IsNullOrWhiteSpace(m.ProxyName))
                {
                    _cmbContextSummarizeModel.Items.Add(m.ProxyName);
                    _compactModelNameToId[m.ProxyName] = m.Id;
                }
            }
        }
        _cmbContextSummarizeModel.SelectedIndex = 0;
    }

    private void PopulateCredentials(IEnumerable<StoredCredential> credentials)
    {
        _cmbCredential.Items.Clear();
        _cmbCredential.Items.Add(NoneLabel);
        foreach (StoredCredential credential in credentials)
        {
            if (!string.IsNullOrWhiteSpace(credential.Name))
                _cmbCredential.Items.Add(credential.Name);
        }
        _cmbCredential.SelectedIndex = 0;
    }

    private void PopulateUpstreamUrls(IEnumerable<string> urls, string? selected)
    {
        _cmbUpstreamUrl.Items.Clear();
        foreach (string url in urls.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(url))
                _cmbUpstreamUrl.Items.Add(url);
        }

        if (!string.IsNullOrWhiteSpace(selected))
        {
            _cmbUpstreamUrl.Text = selected;
            _upstreamUrl = selected;
        }
    }

    private void PopulateModelItems(IEnumerable<string> models, string? selected)
    {
        _cmbModelName.Items.Clear();
        foreach (string m in models)
        {
            if (!string.IsNullOrWhiteSpace(m) && !_cmbModelName.Items.Contains(m))
                _cmbModelName.Items.Add(m);
        }

        if (!string.IsNullOrWhiteSpace(selected))
        {
            if (!_cmbModelName.Items.Contains(selected))
                _cmbModelName.Items.Add(selected);

            _cmbModelName.SelectedItem = selected;
        }
    }

    private void InitializeUi()
    {
        SuspendLayout();

        _tlpMain.ColumnCount = 3;
        _tlpMain.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _tlpMain.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        _tlpMain.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        // Every row sizes to its content. The table lives inside a scrollable panel so all
        // settings stay reachable when the content is taller than the dialog.
        _tlpMain.RowCount = 30;
        for (int i = 0; i < _tlpMain.RowCount; i++)
            _tlpMain.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _tlpMain.AutoSize = true;
        _tlpMain.AutoSizeMode = AutoSizeMode.GrowOnly;
        _tlpMain.Dock = DockStyle.Top;
        _tlpMain.Padding = new Padding(8);

        _tlpMain.Controls.Add(_lblProxyName, 0, 0);
        _tlpMain.SetColumnSpan(_txtProxyName, 2);
        _tlpMain.Controls.Add(_txtProxyName, 1, 0);

        _tlpMain.Controls.Add(_lblUpstreamUrl, 0, 1);
        _tlpMain.SetColumnSpan(_cmbUpstreamUrl, 2);
        _tlpMain.Controls.Add(_cmbUpstreamUrl, 1, 1);

        _tlpMain.Controls.Add(_lblUpstreamType, 0, 2);
        _tlpMain.SetColumnSpan(_cmbUpstreamType, 2);
        _tlpMain.Controls.Add(_cmbUpstreamType, 1, 2);

        _tlpMain.Controls.Add(_lblCredential, 0, 3);
        _tlpMain.SetColumnSpan(_cmbCredential, 2);
        _tlpMain.Controls.Add(_cmbCredential, 1, 3);

        _tlpMain.Controls.Add(_lblModelName, 0, 4);
        _tlpMain.Controls.Add(_cmbModelName, 1, 4);
        _flpModelButtons.Controls.Add(_btnFetchModels);
        _flpModelButtons.Controls.Add(_btnModelInfo);
        _tlpMain.Controls.Add(_flpModelButtons, 2, 4);

        _tlpMain.Controls.Add(_lblStoredPrompt, 0, 5);
        _tlpMain.SetColumnSpan(_cmbStoredPrompt, 2);
        _tlpMain.Controls.Add(_cmbStoredPrompt, 1, 5);

        // The model-info status gets its own full-width row; sharing row 5 with the instruction
        // combo made the two controls overlap whenever the status text was non-empty.
        _tlpMain.SetColumnSpan(_lblModelInfoStatus, 3);
        _tlpMain.Controls.Add(_lblModelInfoStatus, 0, 6);

        _tlpMain.Controls.Add(_lblUpstreamTimeout, 0, 7);
        _tlpMain.SetColumnSpan(_txtUpstreamTimeout, 2);
        _tlpMain.Controls.Add(_txtUpstreamTimeout, 1, 7);

        _tlpMain.Controls.Add(_lblConnectRetry, 0, 8);
        _tlpMain.Controls.Add(_txtConnectRetries, 1, 8);
        _tlpMain.Controls.Add(_txtConnectBackoffMs, 2, 8);

        _tlpMain.Controls.Add(_lblContextWindow, 0, 9);
        _tlpMain.SetColumnSpan(_txtContextWindow, 2);
        _tlpMain.Controls.Add(_txtContextWindow, 1, 9);

        // Group the compaction / context-threshold controls together inside a GroupBox
        _tlpMain.SetColumnSpan(_grpCompaction, 3);
        _tlpMain.Controls.Add(_grpCompaction, 0, 10);

        _tlpMain.Controls.Add(_lblTempPriority, 0, 11);
        _tlpMain.SetColumnSpan(_cmbTempPriority, 2);
        _tlpMain.Controls.Add(_cmbTempPriority, 1, 11);

        _tlpMain.Controls.Add(_lblTemperature, 0, 12);
        _tlpMain.SetColumnSpan(_nudTemperature, 2);
        _tlpMain.Controls.Add(_nudTemperature, 1, 12);

        _tlpMain.Controls.Add(_lblRepeatPenaltyPriority, 0, 13);
        _tlpMain.SetColumnSpan(_cmbRepeatPenaltyPriority, 2);
        _tlpMain.Controls.Add(_cmbRepeatPenaltyPriority, 1, 13);

        _tlpMain.Controls.Add(_lblRepeatPenalty, 0, 14);
        _tlpMain.SetColumnSpan(_nudRepeatPenalty, 2);
        _tlpMain.Controls.Add(_nudRepeatPenalty, 1, 14);
        _tlpMain.SetColumnSpan(_chkIsEnabled, 3);
        _tlpMain.Controls.Add(_chkIsEnabled, 0, 15);

        // Hidden sits directly under the Enabled checkbox: controls whether this mapping is
        // omitted from the discovery list endpoints (/v1/models, /api/tags) while remaining
        // fully usable for routing, heartbeats, keep-alive, and as a compaction target.
        _tlpMain.SetColumnSpan(_chkHidden, 3);
        _tlpMain.Controls.Add(_chkHidden, 0, 16);

        // Auto-managed sits with Enabled and Hidden: together they decide whether the model is
        // offered, and who gets to change that. Auto-managed also makes this mapping a discovery
        // source: its upstream is the endpoint the scan polls.
        _tlpMain.SetColumnSpan(_chkAutoManaged, 3);
        _tlpMain.Controls.Add(_chkAutoManaged, 0, 17);

        // Move the per-model SSE keep-alive option up near the top (right after hidden)
        _tlpMain.SetColumnSpan(_chkEnableSseKeepAlive, 3);
        _tlpMain.Controls.Add(_chkEnableSseKeepAlive, 0, 18);

        // Copilot Compatibility sits directly under the SSE keep-alive option: both govern how the
        // proxy behaves toward a streaming client. The group box holds the toggle plus a wrapping
        // status label, mirroring the Compaction group's layout.
        _tlpMain.SetColumnSpan(_grpCopilotCompat, 3);
        _tlpMain.Controls.Add(_grpCopilotCompat, 0, 19);

        _tlpMain.SetColumnSpan(_chkEnableHeartbeats, 3);
        _tlpMain.Controls.Add(_chkEnableHeartbeats, 0, 20);

        _tlpMain.SetColumnSpan(_chkEnableThinkingCompatibility, 3);
        _tlpMain.Controls.Add(_chkEnableThinkingCompatibility, 0, 21);

        _tlpMain.SetColumnSpan(_grpThinkingReasoning, 3);
        _tlpMain.Controls.Add(_grpThinkingReasoning, 0, 22);

        _tlpMain.SetColumnSpan(_grpClientCapabilities, 3);
        _tlpMain.Controls.Add(_grpClientCapabilities, 0, 23);

        // Group redaction-related checkboxes together
        _tlpMain.SetColumnSpan(_grpRedaction, 3);
        _tlpMain.Controls.Add(_grpRedaction, 0, 24);

        // Forwarding the client's own bearer token is a security decision rather than a
        // compatibility one, so it sits below the redaction group with the other
        // "what leaves this process" options.
        _tlpMain.SetColumnSpan(_chkForwardClientAuthorization, 3);
        _tlpMain.Controls.Add(_chkForwardClientAuthorization, 0, 25);

        _tlpMain.SetColumnSpan(_grpApiTranslation, 3);
        _tlpMain.Controls.Add(_grpApiTranslation, 0, 26);

        // Usage injection sits at the end of the streaming/compatibility options: like Copilot
        // compatibility it reshapes the upstream-bound request rather than the client-facing one.
        _tlpMain.SetColumnSpan(_chkEnableIncludeUsage, 3);
        _tlpMain.Controls.Add(_chkEnableIncludeUsage, 0, 27);

        _tlpMain.Controls.Add(_lblModelType, 0, 28);
        _tlpMain.SetColumnSpan(_cmbModelType, 2);
        _tlpMain.Controls.Add(_cmbModelType, 1, 28);

        _tlpMain.Controls.Add(_lblFlow, 0, 29);
        _tlpMain.SetColumnSpan(_cmbFlow, 2);
        _tlpMain.Controls.Add(_cmbFlow, 1, 29);

        _lblProxyName.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _lblProxyName.AutoSize = true;
        _lblProxyName.Margin = new Padding(0, 4, 8, 4);
        _lblProxyName.Text = "Proxy Name:";

        _txtProxyName.Dock = DockStyle.Fill;
        _txtProxyName.Margin = new Padding(0, 4, 0, 4);

        _lblUpstreamUrl.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _lblUpstreamUrl.AutoSize = true;
        _lblUpstreamUrl.Margin = new Padding(0, 4, 8, 4);
        _lblUpstreamUrl.Text = "Upstream URL:";

        _cmbUpstreamUrl.Dock = DockStyle.Fill;
        _cmbUpstreamUrl.DropDownStyle = ComboBoxStyle.DropDown;
        _cmbUpstreamUrl.Margin = new Padding(0, 4, 0, 4);

        _lblUpstreamType.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _lblUpstreamType.AutoSize = true;
        _lblUpstreamType.Margin = new Padding(0, 4, 8, 4);
        _lblUpstreamType.Text = "Target API (upstream):";

        _cmbModelType.Dock = DockStyle.Fill;
        _cmbModelType.DropDownStyle = ComboBoxStyle.DropDownList;
        _cmbFlow.Dock = DockStyle.Fill;
        _cmbFlow.DropDownStyle = ComboBoxStyle.DropDownList;
        _cmbUpstreamType.Dock = DockStyle.Fill;
        _cmbUpstreamType.DropDownStyle = ComboBoxStyle.DropDownList;
        _cmbUpstreamType.Margin = new Padding(0, 4, 0, 4);
        _toolTip.SetToolTip(
            _cmbUpstreamType,
            "The API format spoken by the TARGET (upstream) model server this mapping forwards to.\n"
            + "This is the DESTINATION, not the client: the proxy accepts OpenAI, Ollama and Anthropic\n"
            + "client requests on the same port and translates them into the format selected here.\n\n"
            + "OpenAI - OpenAI-compatible servers (llama.cpp, vLLM, OpenAI, Azure, etc.).\n"
            + "Ollama - an Ollama server (/api/chat).\n"
            + "Anthropic - the Anthropic Messages API (/v1/messages).\n\n"
            + "With 'Translate between API formats' enabled below, any client format is converted to\n"
            + "this target; with it disabled the request is forwarded verbatim (formats must match).");

        _lblCredential.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _lblCredential.AutoSize = true;
        _lblCredential.Margin = new Padding(0, 8, 8, 4);
        _lblCredential.Text = "Credential:";

        _cmbCredential.Dock = DockStyle.Fill;
        _cmbCredential.DropDownStyle = ComboBoxStyle.DropDownList;
        _cmbCredential.Margin = new Padding(0, 4, 0, 4);
        _toolTip.SetToolTip(
            _cmbCredential,
            "Use a centrally stored credential (API key) for upstream authentication.\n"
            + "Manage credentials on the Credentials tab.");

        _lblModelName.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _lblModelName.AutoSize = true;
        _lblModelName.Margin = new Padding(0, 8, 8, 4);
        _lblModelName.Text = "Model Name:";

        _cmbModelName.Dock = DockStyle.Fill;
        _cmbModelName.Margin = new Padding(0, 4, 4, 4);
        _cmbModelName.TextChanged += (_, _) => TryPrefillReasoningEffortProfile(_cmbModelName.Text);

        _flpModelButtons.AutoSize = true;
        _flpModelButtons.AutoSizeMode = AutoSizeMode.GrowOnly;
        _flpModelButtons.FlowDirection = FlowDirection.TopDown;
        _flpModelButtons.WrapContents = false;
        _flpModelButtons.Anchor = AnchorStyles.Right;
        _flpModelButtons.Margin = new Padding(0, 4, 0, 4);

        _btnFetchModels.AutoSize = true;
        _btnFetchModels.Margin = new Padding(0, 0, 0, 2);
        _btnFetchModels.MinimumSize = new Size(110, 24);
        _btnFetchModels.Text = "Fetch Models \u2193";
        _btnFetchModels.Click += BtnFetchModels_Click;

        _btnModelInfo.AutoSize = true;
        _btnModelInfo.Margin = new Padding(0);
        _btnModelInfo.MinimumSize = new Size(110, 24);
        _btnModelInfo.Text = "Model Info";
        _btnModelInfo.Click += BtnModelInfo_Click;

        _lblStoredPrompt.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _lblStoredPrompt.AutoSize = true;
        _lblStoredPrompt.Margin = new Padding(0, 8, 8, 4);
        _lblStoredPrompt.Text = "Stored Prompt:";

        _cmbStoredPrompt.Dock = DockStyle.Fill;
        _cmbStoredPrompt.DropDownStyle = ComboBoxStyle.DropDownList;
        _cmbStoredPrompt.Margin = new Padding(0, 4, 0, 4);

        _lblContextSummarizeModel.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _lblContextSummarizeModel.AutoSize = true;
        _lblContextSummarizeModel.Margin = new Padding(0, 8, 8, 4);
        _lblContextSummarizeModel.Text = "Compaction Model:";

        _cmbContextSummarizeModel.Dock = DockStyle.Fill;
        _cmbContextSummarizeModel.DropDownStyle = ComboBoxStyle.DropDownList;
        _cmbContextSummarizeModel.Margin = new Padding(0, 4, 0, 4);
        _toolTip.SetToolTip(
            _cmbContextSummarizeModel,
            "The model used as the compaction target for BOTH automatic and manual compaction of this model.\n"
            + "Automatic compaction summarizes this model's context with the selected model when the\n"
            + "threshold is exceeded; manual compaction (/compact) requests are sent here when\n"
            + "'Redirect manual compaction' is checked.\n"
            + "Leave (None) to disable compaction entirely — the proxy never compacts or redirects this\n"
            + "model's context, and /compact requests are forwarded to the model the client asked for.");

        _lblUpstreamTimeout.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _lblUpstreamTimeout.AutoSize = true;
        _lblUpstreamTimeout.Margin = new Padding(0, 8, 8, 4);
        _lblUpstreamTimeout.Text = "Upstream Timeout (s):";

        _txtUpstreamTimeout.Dock = DockStyle.Fill;
        _txtUpstreamTimeout.Margin = new Padding(0, 4, 0, 4);

        _lblConnectRetry.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _lblConnectRetry.AutoSize = true;
        _lblConnectRetry.Margin = new Padding(0, 8, 8, 4);
        _lblConnectRetry.Text = "Connect retries / backoff (ms):";

        _txtConnectRetries.Dock = DockStyle.Fill;
        _txtConnectRetries.Margin = new Padding(0, 4, 4, 4);
        _txtConnectBackoffMs.Dock = DockStyle.Fill;
        _txtConnectBackoffMs.Margin = new Padding(0, 4, 0, 4);

        _lblContextWindow.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _lblContextWindow.AutoSize = true;
        _lblContextWindow.Margin = new Padding(0, 8, 8, 4);
        _lblContextWindow.Text = "Context Window (tokens):";

        _txtContextWindow.Dock = DockStyle.Fill;
        _txtContextWindow.Margin = new Padding(0, 4, 0, 4);
        _txtContextWindow.PlaceholderText = $"Auto ({ModelMapping.DefaultContextWindowTokens:N0})";
        _toolTip.SetToolTip(
            _txtContextWindow,
            $"Model context window size in tokens. Leave empty to use the default ({ModelMapping.DefaultContextWindowTokens:N0}).\n"
            + "Override per-model if the auto-default is incorrect (e.g., qwen-max is 32K, qwen-long is 10M).");

        // Compaction/grouping: group the related controls inside a titled
        // GroupBox for clarity. AutoSize ensures the group grows with its content.
        _grpCompaction.AutoSize = true;
        _grpCompaction.AutoSizeMode = AutoSizeMode.GrowOnly;
        _grpCompaction.Dock = DockStyle.Fill;
        _grpCompaction.Margin = new Padding(0, 6, 0, 6);
        _grpCompaction.Padding = new Padding(8);
        _grpCompaction.Text = "Compaction / Context thresholds";

        _tlpCompaction.AutoSize = true;
        _tlpCompaction.AutoSizeMode = AutoSizeMode.GrowOnly;
        _tlpCompaction.Dock = DockStyle.Fill;
        _tlpCompaction.ColumnCount = 2;
        _tlpCompaction.RowCount = 6;
        _tlpCompaction.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 60));
        _tlpCompaction.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 40));
        _tlpCompaction.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _tlpCompaction.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _tlpCompaction.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _tlpCompaction.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _tlpCompaction.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _tlpCompaction.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _lblProactiveOverflowPercent.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _lblProactiveOverflowPercent.AutoSize = true;
        _lblProactiveOverflowPercent.Margin = new Padding(0, 8, 8, 4);
        _lblProactiveOverflowPercent.Text = "Compaction threshold (% of context):";

        _nudProactiveOverflowPercent.Dock = DockStyle.Left;
        _nudProactiveOverflowPercent.Margin = new Padding(0, 4, 0, 4);
        _nudProactiveOverflowPercent.Maximum = 100;
        _nudProactiveOverflowPercent.Minimum = 0;
        _nudProactiveOverflowPercent.Size = new Size(90, 25);
        _nudProactiveOverflowPercent.Value = 0;
        _toolTip.SetToolTip(_nudProactiveOverflowPercent,
            "When the estimated request size exceeds this percentage of the context window, the proxy\n"
            + "may automatically compact the conversation first. 0 disables automatic compaction.\n"
            + "Ignored unless Auto-Compact Paths is not Disabled and a Compaction Model is selected.");

        _lblProactiveOverflowTokens.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _lblProactiveOverflowTokens.AutoSize = true;
        _lblProactiveOverflowTokens.Margin = new Padding(0, 4, 8, 4);
        _lblProactiveOverflowTokens.Text = "Compaction threshold (tokens):";

        _nudProactiveOverflowTokens.Dock = DockStyle.Left;
        _nudProactiveOverflowTokens.Margin = new Padding(0, 4, 0, 4);
        _nudProactiveOverflowTokens.Maximum = 1_000_000;
        _nudProactiveOverflowTokens.Minimum = 0;
        _nudProactiveOverflowTokens.Size = new Size(120, 25);
        _nudProactiveOverflowTokens.Value = 0;
        _toolTip.SetToolTip(_nudProactiveOverflowTokens,
            "Absolute token threshold. Takes precedence over the percentage above.\n"
            + "0 disables automatic compaction. Estimated as ~4 chars/token of the serialized request.\n"
            + "Ignored unless Auto-Compact Paths is not Disabled and a Compaction Model is selected.");

        _lblAutoCompactPaths.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _lblAutoCompactPaths.AutoSize = true;
        _lblAutoCompactPaths.Margin = new Padding(0, 8, 8, 4);
        _lblAutoCompactPaths.Text = "Auto-Compact Paths:";

        _cmbAutoCompactPaths.Dock = DockStyle.Fill;
        _cmbAutoCompactPaths.DropDownStyle = ComboBoxStyle.DropDownList;
        _cmbAutoCompactPaths.Margin = new Padding(0, 4, 0, 4);
        _cmbAutoCompactPaths.Items.AddRange(
        [
            new AutoCompactPathOption(AutoCompactPaths.None, "Disabled"),
            new AutoCompactPathOption(AutoCompactPaths.Ollama, "Ollama /api/chat"),
            new AutoCompactPathOption(AutoCompactPaths.OpenAI, "OpenAI /v1/chat/completions"),
            new AutoCompactPathOption(AutoCompactPaths.Both, "Both"),
            new AutoCompactPathOption(AutoCompactPaths.ProxyOnly, "Proxy only (all paths)")
        ]);
        _cmbAutoCompactPaths.SelectedIndex = 0;
        _toolTip.SetToolTip(_cmbAutoCompactPaths,
            "Which API paths the proxy may automatically compact when the estimated request exceeds the\n"
            + "compaction threshold below. The proxy summarizes the conversation with the selected\n"
            + "Compaction Model, then forwards the compacted request upstream.\n\n"
            + "Disabled (default) - never auto-compact. Requests are passed to the model untouched and\n"
            + "the model handles its own context.\n"
            + "Ollama /api/chat - only Ollama chat requests.\n"
            + "OpenAI /v1/chat/completions - only OpenAI chat requests.\n"
            + "Both - the two paths above.\n"
            + "Proxy only (all paths) - every path the proxy handles, regardless of wire format.\n\n"
            + "These choices are mutually exclusive; only one is ever stored. Auto-compaction also\n"
            + "requires a non-zero threshold and a selected Compaction Model - without both it does\n"
            + "nothing.");

        _chkRedirectManualCompaction.AutoSize = true;
        _chkRedirectManualCompaction.Margin = new Padding(0, 4, 0, 4);
        _chkRedirectManualCompaction.Text = "Redirect manual compaction to the selected model";
        _toolTip.SetToolTip(
            _chkRedirectManualCompaction,
            "Controls where a manual compaction request (POST /v1/chat/completions/compact and\n"
            + "POST /v1/responses/compact) is sent. Either way the selected model produces the\n"
            + "summary and its response is returned to the client unchanged.\n\n"
            + "Checked - send the request to the Compaction Model selected above.\n"
            + "Unchecked (default) - send the request to the model named in the request, so that\n"
            + "model handles its own compaction.\n\n"
            + "Has no effect unless a Compaction Model is selected: with (None) the request always\n"
            + "goes to the model the client asked for.");

        // Add the compaction-related controls into the compaction table so they
        // are visually grouped inside the _grpCompaction GroupBox.
        // Order: Auto-Compact Paths, the two proactive overflow thresholds, the
        // compaction model target, the manual-redirect checkbox, then the status label.
        // Copilot-detected summarization is routed by the Settings tab's global switch, so it has no
        // control here.
        _tlpCompaction.Controls.Add(_lblAutoCompactPaths, 0, 0);
        _tlpCompaction.Controls.Add(_cmbAutoCompactPaths, 1, 0);
        _tlpCompaction.Controls.Add(_lblProactiveOverflowPercent, 0, 1);
        _tlpCompaction.Controls.Add(_nudProactiveOverflowPercent, 1, 1);
        _tlpCompaction.Controls.Add(_lblProactiveOverflowTokens, 0, 2);
        _tlpCompaction.Controls.Add(_nudProactiveOverflowTokens, 1, 2);
        _tlpCompaction.Controls.Add(_lblContextSummarizeModel, 0, 3);
        _tlpCompaction.Controls.Add(_cmbContextSummarizeModel, 1, 3);
        _tlpCompaction.Controls.Add(_chkRedirectManualCompaction, 0, 4);
        _tlpCompaction.SetColumnSpan(_chkRedirectManualCompaction, 2);
        _tlpCompaction.Controls.Add(_lblCompactionStatus, 0, 5);
        _tlpCompaction.SetColumnSpan(_lblCompactionStatus, 2);

        _grpCompaction.Controls.Add(_tlpCompaction);

        // Redaction group: group the three related checkboxes for clarity
        _grpRedaction.AutoSize = true;
        _grpRedaction.AutoSizeMode = AutoSizeMode.GrowOnly;
        _grpRedaction.Dock = DockStyle.Fill;
        _grpRedaction.Margin = new Padding(0, 6, 0, 6);
        _grpRedaction.Padding = new Padding(8);
        _grpRedaction.Text = "Redaction / Privacy";

        _tlpRedaction.AutoSize = true;
        _tlpRedaction.AutoSizeMode = AutoSizeMode.GrowOnly;
        _tlpRedaction.Dock = DockStyle.Fill;
        _tlpRedaction.ColumnCount = 1;
        _tlpRedaction.RowCount = 3;
        _tlpRedaction.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _tlpRedaction.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _tlpRedaction.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _tlpRedaction.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _tlpRedaction.Controls.Add(_chkRedactRequestBodies, 0, 0);
        _tlpRedaction.Controls.Add(_chkRedactResponseBodies, 0, 1);
        _tlpRedaction.Controls.Add(_chkRedactSensitiveJsonFields, 0, 2);

        _grpRedaction.Controls.Add(_tlpRedaction);

        _chkForwardClientAuthorization.AutoSize = true;
        _chkForwardClientAuthorization.Margin = new Padding(0, 2, 0, 2);
        _chkForwardClientAuthorization.Text = "Forward the client's own Authorization header to this upstream (unchecked by default)";
        _toolTip.SetToolTip(
            _chkForwardClientAuthorization,
            "OpenAI-compatible clients send their own bearer token in the Authorization header.\n"
            + "Unchecked (default) - that header is dropped before the request leaves this process\n"
            + "for a non-loopback upstream, so a mapping pointing at a third-party base URL never\n"
            + "receives a caller's credential. A loopback upstream is exempt: the token stays local.\n"
            + "Checked - the client's header is relayed, for upstreams that expect the caller's own\n"
            + "key (e.g. a client-supplied subscription credential, or another Kaeo proxy that\n"
            + "authenticates the same key).\n\n"
            + "A mapping with its own configured credential is unaffected either way: its key always\n"
            + "wins, so a correctly configured upstream is never shadowed by a client token.");

        // API Translation group: toggles cross-format conversion and carries the Anthropic-specific
        // settings that only apply when the upstream speaks the Anthropic Messages API.
        _grpApiTranslation.AutoSize = true;
        _grpApiTranslation.AutoSizeMode = AutoSizeMode.GrowOnly;
        _grpApiTranslation.Dock = DockStyle.Fill;
        _grpApiTranslation.Margin = new Padding(0, 6, 0, 6);
        _grpApiTranslation.Padding = new Padding(8);
        _grpApiTranslation.Text = "API Translation";

        _tlpApiTranslation.AutoSize = true;
        _tlpApiTranslation.AutoSizeMode = AutoSizeMode.GrowOnly;
        _tlpApiTranslation.Dock = DockStyle.Fill;
        _tlpApiTranslation.ColumnCount = 2;
        _tlpApiTranslation.RowCount = 4;
        _tlpApiTranslation.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _tlpApiTranslation.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _tlpApiTranslation.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _tlpApiTranslation.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _tlpApiTranslation.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _tlpApiTranslation.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _chkEnableApiTranslation.AutoSize = true;
        _chkEnableApiTranslation.Checked = true;
        _chkEnableApiTranslation.Margin = new Padding(0, 2, 0, 2);
        _chkEnableApiTranslation.Text = "Translate between API formats (OpenAI / Ollama / Anthropic)";
        _toolTip.SetToolTip(
            _chkEnableApiTranslation,
            "Checked (default) - when the client's API format differs from this upstream's type,\n"
            + "the proxy converts the request and response between OpenAI, Ollama and Anthropic shapes.\n"
            + "Unchecked - the request body is forwarded verbatim (raw passthrough), so only matching\n"
            + "formats work. Per-model sampling, instructions and compaction still apply.");

        _lblAnthropicMaxTokens.AutoSize = true;
        _lblAnthropicMaxTokens.Anchor = AnchorStyles.Left;
        _lblAnthropicMaxTokens.Margin = new Padding(0, 4, 8, 4);
        _lblAnthropicMaxTokens.Text = "Anthropic max_tokens:";

        _numAnthropicMaxTokens.Minimum = 1;
        _numAnthropicMaxTokens.Maximum = 1000000;
        _numAnthropicMaxTokens.Value = 4096;
        _numAnthropicMaxTokens.Dock = DockStyle.Fill;
        _numAnthropicMaxTokens.Margin = new Padding(0, 4, 0, 4);
        _toolTip.SetToolTip(_numAnthropicMaxTokens,
            "Anthropic requires max_tokens on every request. Used when the client did not supply one.");

        _lblAnthropicApiVersion.AutoSize = true;
        _lblAnthropicApiVersion.Anchor = AnchorStyles.Left;
        _lblAnthropicApiVersion.Margin = new Padding(0, 4, 8, 4);
        _lblAnthropicApiVersion.Text = "Anthropic API version:";

        _txtAnthropicApiVersion.Dock = DockStyle.Fill;
        _txtAnthropicApiVersion.Margin = new Padding(0, 4, 0, 4);
        _txtAnthropicApiVersion.Text = "2023-06-01";
        _toolTip.SetToolTip(_txtAnthropicApiVersion,
            "Sent as the anthropic-version header on Anthropic upstream requests.");

        _lblApiTranslationInfo.AutoSize = true;
        _lblApiTranslationInfo.MaximumSize = new Size(560, 0);
        _lblApiTranslationInfo.Margin = new Padding(0, 6, 0, 2);
        _lblApiTranslationInfo.Text =
            "The proxy accepts OpenAI (/v1/chat/completions), Ollama (/api/chat) and Anthropic "
            + "(/v1/messages) clients on the same port. Each request is translated into the Target "
            + "API selected above for the resolved model.";

        _tlpApiTranslation.Controls.Add(_chkEnableApiTranslation, 0, 0);
        _tlpApiTranslation.SetColumnSpan(_chkEnableApiTranslation, 2);
        _tlpApiTranslation.Controls.Add(_lblAnthropicMaxTokens, 0, 1);
        _tlpApiTranslation.Controls.Add(_numAnthropicMaxTokens, 1, 1);
        _tlpApiTranslation.Controls.Add(_lblAnthropicApiVersion, 0, 2);
        _tlpApiTranslation.Controls.Add(_txtAnthropicApiVersion, 1, 2);
        _tlpApiTranslation.Controls.Add(_lblApiTranslationInfo, 0, 3);
        _tlpApiTranslation.SetColumnSpan(_lblApiTranslationInfo, 2);

        _grpApiTranslation.Controls.Add(_tlpApiTranslation);

        // Copilot Compatibility group: a single toggle plus a wrapping status label that explains
        // what it does, mirroring the Compaction group's structure and theming.
        _grpCopilotCompat.AutoSize = true;
        _grpCopilotCompat.AutoSizeMode = AutoSizeMode.GrowOnly;
        _grpCopilotCompat.Dock = DockStyle.Fill;
        _grpCopilotCompat.Margin = new Padding(0, 6, 0, 6);
        _grpCopilotCompat.Padding = new Padding(8);
        _grpCopilotCompat.Text = "Copilot Compatibility";

        _tlpCopilotCompat.AutoSize = true;
        _tlpCopilotCompat.AutoSizeMode = AutoSizeMode.GrowOnly;
        _tlpCopilotCompat.Dock = DockStyle.Fill;
        _tlpCopilotCompat.ColumnCount = 1;
        _tlpCopilotCompat.RowCount = 2;
        _tlpCopilotCompat.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _tlpCopilotCompat.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _tlpCopilotCompat.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _chkEnableCopilotCompatibility.AutoSize = true;
        _chkEnableCopilotCompatibility.Checked = true;
        _chkEnableCopilotCompatibility.Margin = new Padding(0, 2, 0, 2);
        _chkEnableCopilotCompatibility.Text = "Enable Copilot-compatible streaming (well-formed SSE for Microsoft.Extensions.AI clients)";
        _toolTip.SetToolTip(
            _chkEnableCopilotCompatibility,
            "Microsoft.Extensions.AI clients — including Visual Studio Copilot — await a terminal\n"
            + "stream event and block indefinitely when it never arrives. Many OpenAI-compatible\n"
            + "local servers do not reliably emit one, and reject or ignore the stream_options block.\n\n"
            + "Checked (default) - the proxy strips stream_options from the upstream request,\n"
            + "guarantees the stream ends with 'data: [DONE]', synthesizes the terminal usage chunk\n"
            + "when the client asked for one via include_usage, and reports a post-header failure as\n"
            + "an error frame instead of closing the connection silently.\n"
            + "Unchecked - the upstream's stream is relayed byte-for-byte, with no added frames.\n\n"
            + "Independent of 'Enable SSE keep-alive' above, which only holds the connection open\n"
            + "while the upstream is still processing the prompt.");

        _tlpCopilotCompat.Controls.Add(_chkEnableCopilotCompatibility, 0, 0);
        _tlpCopilotCompat.Controls.Add(_lblCopilotCompatStatus, 0, 1);

        _grpCopilotCompat.Controls.Add(_tlpCopilotCompat);

        _chkEnableIncludeUsage.AutoSize = true;
        _chkEnableIncludeUsage.Margin = new Padding(0, 2, 0, 2);
        _chkEnableIncludeUsage.Text = "Request usage in upstream replies (injects stream_options.include_usage so real token counts come back)";
        _toolTip.SetToolTip(
            _chkEnableIncludeUsage,
            "Adds stream_options: {\"include_usage\": true} to the upstream-bound request for this\n"
            + "model so the upstream reports real token counts (e.g. LM Studio only emits usage when\n"
            + "asked). Any stream_options block the client sent is replaced, so a client cannot\n"
            + "defeat the setting with include_usage: false.\n\n"
            + "The global 'Request usage in upstream replies' setting on the Settings tab enables\n"
            + "this for every model; this checkbox turns it on for this model alone.");

        _lblTemperature.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _lblTemperature.AutoSize = true;
        _lblTemperature.Margin = new Padding(0, 8, 8, 4);
        _lblTemperature.Text = "Temperature:";

        _nudTemperature.DecimalPlaces = 2;
        _nudTemperature.Dock = DockStyle.Left;
        _nudTemperature.Increment = 0.05M;
        _nudTemperature.Margin = new Padding(0, 4, 0, 4);
        _nudTemperature.Maximum = 2.0M;
        _nudTemperature.Minimum = 0.0M;
        _nudTemperature.Size = new Size(90, 25);
        _nudTemperature.Value = 0.7M;

        _lblRepeatPenalty.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _lblRepeatPenalty.AutoSize = true;
        _lblRepeatPenalty.Margin = new Padding(0, 8, 8, 4);
        _lblRepeatPenalty.Text = "Repeat Penalty:";

        _nudRepeatPenalty.DecimalPlaces = 2;
        _nudRepeatPenalty.Dock = DockStyle.Left;
        _nudRepeatPenalty.Increment = 0.05M;
        _nudRepeatPenalty.Margin = new Padding(0, 4, 0, 4);
        _nudRepeatPenalty.Maximum = 2.0M;
        _nudRepeatPenalty.Minimum = 0.5M;
        _nudRepeatPenalty.Size = new Size(90, 25);
        _nudRepeatPenalty.Value = 1.0M;

        _lblReasoningEffortPriority.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _lblReasoningEffortPriority.AutoSize = true;
        _lblReasoningEffortPriority.Margin = new Padding(0, 8, 8, 4);
        _lblReasoningEffortPriority.Text = "Reasoning Effort Priority:";

        _cmbReasoningEffortPriority.Dock = DockStyle.Fill;
        _cmbReasoningEffortPriority.DropDownStyle = ComboBoxStyle.DropDownList;
        _cmbReasoningEffortPriority.Margin = new Padding(0, 4, 0, 4);
        _cmbReasoningEffortPriority.Items.AddRange([.. SamplingPriorityOptions()]);
        _cmbReasoningEffortPriority.SelectedIndex = 0;
        _cmbReasoningEffortPriority.SelectedIndexChanged += (_, _) => UpdateReasoningEffortControlStates();
        _toolTip.SetToolTip(
            _cmbReasoningEffortPriority,
            "Client App Priority passes the client's reasoning_effort through unchanged;\n"
            + "Proxy Priority always sends the configured Reasoning Effort (overriding the client);\n"
            + "Provider Priority omits the field so the provider's platform default wins.");

        _lblReasoningEffortValues.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _lblReasoningEffortValues.AutoSize = true;
        _lblReasoningEffortValues.Margin = new Padding(0, 8, 8, 4);
        _lblReasoningEffortValues.Text = "Reasoning Effort Values:";

        _txtReasoningEffortValues.Dock = DockStyle.Fill;
        _txtReasoningEffortValues.Margin = new Padding(0, 4, 0, 4);
        _txtReasoningEffortValues.PlaceholderText =
            $"Standard: {string.Join(", ", ReasoningEffortProfiles.StandardValues)}";
        _txtReasoningEffortValues.TextChanged += (_, _) => PopulateReasoningEffortOptions();
        _toolTip.SetToolTip(
            _txtReasoningEffortValues,
            "Comma-separated reasoning effort values this model supports, in priority order\n"
            + "(highest priority first). Standard values: low, medium, high, xhigh, max,\n"
            + "minimal, none. Known models are prefilled automatically.");

        _lblReasoningEffort.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _lblReasoningEffort.AutoSize = true;
        _lblReasoningEffort.Margin = new Padding(0, 8, 8, 4);
        _lblReasoningEffort.Text = "Reasoning Effort:";

        _cmbReasoningEffort.Dock = DockStyle.Fill;
        _cmbReasoningEffort.DropDownStyle = ComboBoxStyle.DropDown;
        _cmbReasoningEffort.Margin = new Padding(0, 4, 0, 4);
        _toolTip.SetToolTip(
            _cmbReasoningEffort,
            "The reasoning_effort value sent upstream when Reasoning Effort Priority is\n"
            + "Proxy Priority. Leave empty to send nothing.");

        _lblReasoningEffortFormats.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _lblReasoningEffortFormats.AutoSize = true;
        _lblReasoningEffortFormats.Margin = new Padding(0, 8, 8, 4);
        _lblReasoningEffortFormats.Text = "Reasoning Effort Formats:";

        _lstReasoningEffortFormats.CheckOnClick = true;
        _lstReasoningEffortFormats.Dock = DockStyle.Fill;
        _lstReasoningEffortFormats.Margin = new Padding(0, 4, 0, 4);
        _lstReasoningEffortFormats.Items.AddRange([.. ReasoningEffortFormatOptions()]);
        _toolTip.SetToolTip(
            _lstReasoningEffortFormats,
            "Wire shapes sent when Reasoning Effort Priority is Proxy Priority; select any\n"
            + "combination. Legacy sends top-level reasoning_effort; Modern sends the nested\n"
            + "reasoning.effort object; Qwen Cloud sends extra_body with enable_thinking and\n"
            + "reasoning_effort; llama.cpp/vLLM sends chat_template_kwargs. Ignored for the\n"
            + "other priorities.");

        _lblTempPriority.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _lblTempPriority.AutoSize = true;
        _lblTempPriority.Margin = new Padding(0, 8, 8, 4);
        _lblTempPriority.Text = "Temperature Priority:";

        _cmbTempPriority.Dock = DockStyle.Fill;
        _cmbTempPriority.DropDownStyle = ComboBoxStyle.DropDownList;
        _cmbTempPriority.Margin = new Padding(0, 4, 0, 4);
        _cmbTempPriority.Items.AddRange([.. SamplingPriorityOptions()]);
        _cmbTempPriority.SelectedIndex = 0;
        _cmbTempPriority.SelectedIndexChanged += (_, _) => UpdateSamplingControlStates();
        _toolTip.SetToolTip(
            _cmbTempPriority,
            "Client App Priority passes the client's temperature through; Proxy Priority always\n"
            + "sends the configured Temperature (overriding the client); Provider Priority omits the\n"
            + "field so the provider's platform setting wins.");

        _lblRepeatPenaltyPriority.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _lblRepeatPenaltyPriority.AutoSize = true;
        _lblRepeatPenaltyPriority.Margin = new Padding(0, 8, 8, 4);
        _lblRepeatPenaltyPriority.Text = "Repeat Penalty Priority:";

        _cmbRepeatPenaltyPriority.Dock = DockStyle.Fill;
        _cmbRepeatPenaltyPriority.DropDownStyle = ComboBoxStyle.DropDownList;
        _cmbRepeatPenaltyPriority.Margin = new Padding(0, 4, 0, 4);
        _cmbRepeatPenaltyPriority.Items.AddRange([.. SamplingPriorityOptions()]);
        _cmbRepeatPenaltyPriority.SelectedIndex = 0;
        _cmbRepeatPenaltyPriority.SelectedIndexChanged += (_, _) => UpdateSamplingControlStates();
        _toolTip.SetToolTip(
            _cmbRepeatPenaltyPriority,
            "Client App Priority passes the client's repeat penalty through; Proxy Priority always\n"
            + "sends the configured Repeat Penalty (overriding the client); Provider Priority omits\n"
            + "the field so the provider's platform setting wins.");

        _chkIsEnabled.AutoSize = true;
        _chkIsEnabled.Margin = new Padding(0, 8, 0, 2);
        _chkIsEnabled.Text = "Enable this proxy model";
        _chkIsEnabled.Checked = true;

        _chkHidden.AutoSize = true;
        _chkHidden.Margin = new Padding(0, 2, 0, 2);
        _chkHidden.Text = "Hide from model discovery (/v1/models, /api/tags)";
        _chkHidden.Checked = false;

        _chkAutoManaged.AutoSize = true;
        _chkAutoManaged.Margin = new Padding(0, 2, 0, 2);
        _chkAutoManaged.Text = "Auto-managed: switch this model off when its upstream stops answering";
        _chkAutoManaged.Checked = false;
        _chkAutoManaged.AccessibleDescription =
            "Disables this mapping once its model has been absent from the upstream model list, or "
            + "unreachable, for the configured grace period. New models are never added and a model "
            + "is never switched back on: its startup script re-registers it, or you enable it here.";
        _toolTip.SetToolTip(
            _chkAutoManaged,
            "When checked, auto-discovery watches this model's upstream and switches the mapping off\n"
            + "once the model has been gone for the grace period — either absent from /v1/models or\n"
            + "unreachable to the liveness probes.\n\n"
            + "Discovery never adds mappings and never switches one back on. A model that restarts on a\n"
            + "different port is only reachable again once its startup script updates the mapping\n"
            + "(PATCH /api/mappings/{name} sets the new upstreamUrl and wakes it) or you enable it here.\n\n"
            + "A model you switched off yourself is never switched off again, and never switched on.");
        _toolTip.SetToolTip(
            _chkHidden,
            "When checked, this mapping is omitted from the discovery list endpoints so clients\n"
            + "that auto-discover models (e.g. GitHub Copilot) do not pick it up. The mapping\n"
            + "remains fully usable for everything else: request routing still resolves it by\n"
            + "name, heartbeats and SSE keep-alive still run, and it is still eligible to be\n"
            + "selected as another mapping's compaction target.\n\n"
            + "Use this to keep an embeddings-only model available for explicit use without it\n"
            + "being advertised to tools that should not be picking it for chat.");

        _chkEnableThinkingCompatibility.AutoSize = true;
        _chkEnableThinkingCompatibility.Margin = new Padding(0, 2, 0, 2);
        _chkEnableThinkingCompatibility.Text = "Enable thinking compatibility (strip assistant response-prefill turns)";
        _toolTip.SetToolTip(
            _chkEnableThinkingCompatibility,
            "Removes a trailing assistant turn that the client sent only to prefill the model's\n"
            + "reply, which some models mishandle.\n\n"
            + "This affects only the request body sent upstream. It has nothing to do with the SSE\n"
            + "keep-alive that prevents client timeouts — see 'Enable SSE keep-alive for this model'.");

        _lblThinkingHandling.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _lblThinkingHandling.AutoSize = true;
        _lblThinkingHandling.Margin = new Padding(0, 8, 8, 4);
        _lblThinkingHandling.Text = "Thinking Handling:";

        _cmbThinkingHandling.Dock = DockStyle.Fill;
        _cmbThinkingHandling.DropDownStyle = ComboBoxStyle.DropDownList;
        _cmbThinkingHandling.Margin = new Padding(0, 4, 0, 4);
        _cmbThinkingHandling.Items.AddRange(
        [
            .. ThinkingModeOptions.Select(mode => new ThinkingModeOption(mode, ReasoningVocabulary.LabelForProxyMode(mode.ToString()))),
        ]);
        _cmbThinkingHandling.SelectedIndex = 0;
        // The copy comes from the shared vocabulary so the proxy's list and the extension's
        // Reasoning column describe one axis in one set of words instead of drifting apart.
        _toolTip.SetToolTip(
            _cmbThinkingHandling,
            "Controls how upstream reasoning is surfaced to clients.\n\n"
            + string.Join("\n\n", ThinkingModeOptions.Select(mode => ReasoningVocabulary.HelpForProxyMode(mode.ToString()))));

        _grpThinkingReasoning.AutoSize = true;
        _grpThinkingReasoning.AutoSizeMode = AutoSizeMode.GrowOnly;
        _grpThinkingReasoning.Controls.Add(_tlpThinkingReasoning);
        _grpThinkingReasoning.Dock = DockStyle.Fill;
        _grpThinkingReasoning.Margin = new Padding(0, 4, 0, 8);
        _grpThinkingReasoning.Text = "Thinking && Reasoning";

        _tlpThinkingReasoning.AutoSize = true;
        _tlpThinkingReasoning.AutoSizeMode = AutoSizeMode.GrowOnly;
        _tlpThinkingReasoning.ColumnCount = 2;
        _tlpThinkingReasoning.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _tlpThinkingReasoning.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        _tlpThinkingReasoning.Dock = DockStyle.Fill;
        _tlpThinkingReasoning.RowCount = 5;
        _tlpThinkingReasoning.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _tlpThinkingReasoning.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _tlpThinkingReasoning.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _tlpThinkingReasoning.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _tlpThinkingReasoning.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _tlpThinkingReasoning.Controls.Add(_lblThinkingHandling, 0, 0);
        _tlpThinkingReasoning.Controls.Add(_cmbThinkingHandling, 1, 0);
        _tlpThinkingReasoning.Controls.Add(_lblReasoningEffortPriority, 0, 1);
        _tlpThinkingReasoning.Controls.Add(_cmbReasoningEffortPriority, 1, 1);
        _tlpThinkingReasoning.Controls.Add(_lblReasoningEffortValues, 0, 2);
        _tlpThinkingReasoning.Controls.Add(_txtReasoningEffortValues, 1, 2);
        _tlpThinkingReasoning.Controls.Add(_lblReasoningEffort, 0, 3);
        _tlpThinkingReasoning.Controls.Add(_cmbReasoningEffort, 1, 3);
        _tlpThinkingReasoning.Controls.Add(_lblReasoningEffortFormats, 0, 4);
        _tlpThinkingReasoning.Controls.Add(_lstReasoningEffortFormats, 1, 4);

        _tlpCapGroup.ColumnCount = 1;
        _tlpCapGroup.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        _tlpCapGroup.RowCount = 3;
        _tlpCapGroup.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _tlpCapGroup.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _tlpCapGroup.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        _tlpCapGroup.Dock = DockStyle.Fill;
        _tlpCapGroup.Padding = new Padding(8);

        _flpCapButtons.AutoSize = true;
        _flpCapButtons.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _flpCapButtons.FlowDirection = FlowDirection.LeftToRight;
        _flpCapButtons.WrapContents = false;
        _flpCapButtons.Margin = new Padding(0);
        _flpCapButtons.Controls.Add(_btnCapAutoDetect);
        _flpCapButtons.Controls.Add(_btnCapDefaults);
        _flpCapButtons.Controls.Add(_btnCapAdd);
        _flpCapButtons.Controls.Add(_btnCapRemove);

        _btnCapAutoDetect.AutoSize = true;
        _btnCapAutoDetect.Margin = new Padding(0, 0, 4, 0);
        _btnCapAutoDetect.Text = "Auto-Detect";
        _btnCapAutoDetect.Click += BtnCapAutoDetect_Click;
        _toolTip.SetToolTip(
            _btnCapAutoDetect,
            "Best-effort: queries the upstream's model metadata endpoints (data calls only,\n"
            + "no model invocations) and fills the table with the detected capabilities.\n"
            + "Leaves the table blank when nothing can be detected.");

        _btnCapDefaults.AutoSize = true;
        _btnCapDefaults.Margin = new Padding(0, 0, 4, 0);
        _btnCapDefaults.Text = "Set Defaults";
        _btnCapDefaults.Click += BtnCapDefaults_Click;
        _toolTip.SetToolTip(
            _btnCapDefaults,
            "Replace the table with the default capability set (text, chat, function calling),\n"
            + "which is what clients such as GitHub Copilot require.");

        _btnCapAdd.AutoSize = true;
        _btnCapAdd.Margin = new Padding(0, 0, 4, 0);
        _btnCapAdd.Text = "Add";
        _btnCapAdd.Click += BtnCapAdd_Click;
        _toolTip.SetToolTip(
            _btnCapAdd,
            "Add a row. Pick a known capability from the dropdown or type a custom one.");

        _btnCapRemove.AutoSize = true;
        _btnCapRemove.Margin = new Padding(4, 0, 0, 0);
        _btnCapRemove.Text = "Remove";
        _btnCapRemove.Click += BtnCapRemove_Click;
        _toolTip.SetToolTip(_btnCapRemove, "Remove the selected row.");

        _lblCapStatus.Text = "Auto-Detect from the model, Add a known capability from the dropdown, or type a custom one. Tick Enabled to advertise it.";

        DataGridViewComboBoxColumn colCapability = new()
        {
            HeaderText = "Capability",
            Name = "_colCapCapability",
            FillWeight = 70,
            FlatStyle = FlatStyle.System,
        };
        foreach (string token in ModelCapabilities.Tokens)
            colCapability.Items.Add(token);

        DataGridViewCheckBoxColumn colEnabled = new()
        {
            HeaderText = "Enabled",
            Name = "_colCapEnabled",
            FillWeight = 30,
        };

        _dgvCapabilities.AllowUserToAddRows = false;
        _dgvCapabilities.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        _dgvCapabilities.RowHeadersVisible = false;
        _dgvCapabilities.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _dgvCapabilities.MultiSelect = false;
        _dgvCapabilities.Dock = DockStyle.Fill;
        _dgvCapabilities.MinimumSize = new Size(0, 100);
        _dgvCapabilities.Columns.Add(colCapability);
        _dgvCapabilities.Columns.Add(colEnabled);
        _dgvCapabilities.EditingControlShowing += DgvCapabilities_EditingControlShowing;
        _dgvCapabilities.CellValidating += DgvCapabilities_CellValidating;
        _dgvCapabilities.CellEndEdit += DgvCapabilities_CellEndEdit;

        _tlpCapGroup.Controls.Add(_flpCapButtons, 0, 0);
        _tlpCapGroup.Controls.Add(_lblCapStatus, 0, 1);
        _tlpCapGroup.Controls.Add(_dgvCapabilities, 0, 2);

        _grpClientCapabilities.AutoSize = false;
        _grpClientCapabilities.Size = new Size(560, 240);
        _grpClientCapabilities.Controls.Add(_tlpCapGroup);
        _grpClientCapabilities.Dock = DockStyle.Fill;
        _grpClientCapabilities.Margin = new Padding(0, 4, 0, 8);
        _grpClientCapabilities.Text = "Model Capabilities";

        _chkEnableSseKeepAlive.AutoSize = true;
        _chkEnableSseKeepAlive.Margin = new Padding(0, 2, 0, 2);
        _chkEnableSseKeepAlive.Text = "Enable SSE keep-alive for this model (prevent client timeouts while waiting)";
        _chkEnableSseKeepAlive.Checked = true;
        _toolTip.SetToolTip(
            _chkEnableSseKeepAlive,
            "Keeps the client connection alive while the upstream is still working, so streaming\n"
            + "clients do not time out during long prompt-processing or thinking phases.\n\n"
            + "Only used for streaming chat sessions passing through the proxy; leave it on unless\n"
            + "a client chokes on the extra frames. It does not change what the model is asked or\n"
            + "how its reasoning is returned — see 'Enable thinking compatibility' for that.\n"
            + "The global switch and interval are configured on the Settings tab.");

        _chkEnableHeartbeats.AutoSize = true;
        _chkEnableHeartbeats.Margin = new Padding(0, 2, 0, 2);
        _chkEnableHeartbeats.Text = "Enable heartbeats for this model (ping upstream to check it is up)";
        _chkEnableHeartbeats.Checked = true;
        _toolTip.SetToolTip(
            _chkEnableHeartbeats,
            "Periodically pings this model's upstream so the Heartbeats tab can report whether it is\n"
            + "up and reachable. A ping is a cheap /v1/models call only — it makes no chat request\n"
            + "and sends nothing to any client.\n\n"
            + "This is not the SSE keep-alive above, which holds an in-flight streaming session open.\n"
            + "The two are independent: turning one off never affects the other. The ping interval is\n"
            + "configured on the Heartbeats tab.");

        _chkRedactRequestBodies.AutoSize = true;
        _chkRedactRequestBodies.Margin = new Padding(0, 8, 0, 2);
        _chkRedactRequestBodies.Text = "Redact captured request bodies";

        _chkRedactResponseBodies.AutoSize = true;
        _chkRedactResponseBodies.Margin = new Padding(0, 2, 0, 2);
        _chkRedactResponseBodies.Text = "Redact captured response bodies";

        _chkRedactSensitiveJsonFields.AutoSize = true;
        _chkRedactSensitiveJsonFields.Margin = new Padding(0, 2, 0, 8);
        _chkRedactSensitiveJsonFields.Text = "Redact sensitive JSON fields (api keys, prompts, messages)";

        _flpButtons.AutoSize = true;
        _flpButtons.Controls.Add(_btnCancel);
        _flpButtons.Controls.Add(_btnOk);
        _flpButtons.Dock = DockStyle.Bottom;
        _flpButtons.FlowDirection = FlowDirection.RightToLeft;
        _flpButtons.Padding = new Padding(8);

        _btnOk.AutoSize = true;
        _btnOk.Click += BtnOk_Click;
        _btnOk.MinimumSize = new Size(80, 28);
        _btnOk.Text = "Save";

        _btnCancel.AutoSize = true;
        _btnCancel.DialogResult = DialogResult.Cancel;
        _btnCancel.Margin = new Padding(0, 0, 8, 0);
        _btnCancel.MinimumSize = new Size(80, 28);
        _btnCancel.Text = "Cancel";

        AcceptButton = _btnOk;
        AutoScaleDimensions = new SizeF(7F, 15F);
        AutoScaleMode = AutoScaleMode.Font;
        CancelButton = _btnCancel;
        ClientSize = new Size(600, 640);
        _pnlScroll.AutoScroll = true;
        _pnlScroll.Dock = DockStyle.Fill;
        _pnlScroll.Controls.Add(_tlpMain);
        // Add order defines dock Z-order: the bottom-docked button row must be added after the
        // fill panel so it is laid out first and the scroll area stops above it.
        Controls.Add(_pnlScroll);
        Controls.Add(_flpButtons);
        FormBorderStyle = FormBorderStyle.Sizable;
        MinimumSize = new Size(480, 420);
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        Text = "Configure Model";

        UpdateCompactionStatus();
        UpdateCopilotCompatStatus();
        ResumeLayout(false);
    }

    private void BtnOk_Click(object? sender, EventArgs e)
    {
        // Commit any pending capability cell edit so a typed custom value is captured before
        // the dialog closes and the capabilities are read.
        _dgvCapabilities.EndEdit();

        // Validate the upstream URL before accepting. A non-empty URL must be a valid absolute
        // URI using http/https; otherwise reject with a clear message and keep the dialog open
        // (DialogResult stays None). Setting DialogResult.OK closes the modal and returns OK.
        string url = _cmbUpstreamUrl.Text.Trim();
        if (!string.IsNullOrWhiteSpace(url))
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
            {
                MessageBox.Show(this,
                    "The upstream URL is not a valid absolute URL (e.g. http://192.168.1.10:8080).",
                    "Invalid Upstream URL", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (!uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
                && !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show(this,
                    $"The upstream URL scheme '{uri.Scheme}' is not supported. Use an http:// or https:// URL.",
                    "Invalid Upstream URL", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
        }

        DialogResult = DialogResult.OK;
    }

    private async void BtnFetchModels_Click(object? sender, EventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_upstreamUrl) ||
            !Uri.TryCreate(_upstreamUrl, UriKind.Absolute, out _))
        {
            MessageBox.Show(this,
                "This model mapping does not have a valid upstream URL configured. " +
                "Set the upstream URL in the main mappings grid first.",
                "Fetch Models", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _btnFetchModels.Enabled = false;
        string originalText = _btnFetchModels.Text;
        _btnFetchModels.Text = "Fetching\u2026";

        try
        {
            // Resolve the API key from the selected credential.
            string? apiKey = ResolveApiKey();

            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            UpstreamModelMetadata.FetchResult result = await UpstreamModelMetadata.FetchModelsAsync(
                _upstreamUrl,
                apiKey,
                timeoutSeconds: _settings?.ModelDiscoveryTimeoutSeconds
                    ?? AppSettings.DefaultModelDiscoveryTimeoutSeconds,
                cancellationToken: _dialogCts.Token);
            sw.Stop();

            if (IsDisposed)
                return;

            LogFetchModelsRequest(result, sw.Elapsed.TotalMilliseconds);

            if (result.Models.Count == 0)
            {
                MessageBox.Show(this,
                    $"Failed to fetch models from '{_upstreamUrl}'. Check that the server is reachable.",
                    "Fetch Models", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            string? current = _cmbModelName.SelectedItem?.ToString() ?? _cmbModelName.Text;

            _cmbModelName.Items.Clear();
            _cmbModelName.Items.AddRange([.. result.Models.Cast<object>()]);

            if (!string.IsNullOrWhiteSpace(current) && result.Models.Contains(current))
                _cmbModelName.SelectedItem = current;
            else if (_cmbModelName.Items.Count > 0)
                _cmbModelName.SelectedIndex = 0;

            // Try to extract context window from the list response (some providers include it).
            // Only auto-fill when the user hasn't already typed a value manually.
            if (string.IsNullOrWhiteSpace(_txtContextWindow.Text)
                && !string.IsNullOrWhiteSpace(result.ResponseBody)
                && UpstreamModelMetadata.TryExtractContextWindow(result.ResponseBody, out int? listContextWindow)
                && listContextWindow is > 0)
            {
                _txtContextWindow.Text = listContextWindow.Value.ToString();
            }
        }
        catch (OperationCanceledException)
        {
            // Dialog closed while fetching; nothing left to update.
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
                MessageBox.Show(this,
                    $"Failed to fetch models from '{_upstreamUrl}': {ex.Message}",
                    "Fetch Models", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            if (!IsDisposed)
            {
                _btnFetchModels.Enabled = true;
                _btnFetchModels.Text = originalText;
            }
        }
    }

    private async void BtnModelInfo_Click(object? sender, EventArgs e)
    {
        string modelId = _cmbModelName.Text.Trim();
        if (string.IsNullOrWhiteSpace(modelId))
        {
            MessageBox.Show(this, "Select a model first.", "No Model Selected",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        if (string.IsNullOrWhiteSpace(_upstreamUrl) ||
            !Uri.TryCreate(_upstreamUrl, UriKind.Absolute, out _))
        {
            MessageBox.Show(this, "Set the upstream URL first.", "No Upstream URL",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _btnModelInfo.Enabled = false;
        _lblModelInfoStatus.Text = "Fetching model info…";

        try
        {
            string? apiKey = ResolveApiKey();

            UpstreamModelMetadata.ModelJsonResult fetched =
                await UpstreamModelMetadata.FetchModelJsonAsync(_upstreamUrl, modelId, apiKey, _dialogCts.Token);

            if (IsDisposed)
                return;

            string body = fetched.Body;
            int statusCode = fetched.StatusCode;

            // Pretty-print for display.
            string displayText;
            try
            {
                using var doc = JsonDocument.Parse(body);
                displayText = JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { WriteIndented = true });
            }
            catch
            {
                displayText = body;
            }

            bool success = statusCode is >= 200 and < 300;
            _lblModelInfoStatus.ForeColor = SystemColors.GrayText;
            _lblModelInfoStatus.Text = success ? "Model info loaded." : $"HTTP {statusCode}";

            // Auto-fill the context window only from a successful response; an error body can
            // contain unrelated numbers that would silently overwrite a good configured value.
            if (success && UpstreamModelMetadata.TryExtractContextWindow(body, out int? contextWindow)
                && contextWindow is > 0)
            {
                _txtContextWindow.Text = contextWindow.Value.ToString();
                _lblModelInfoStatus.Text += $" Context window set to {contextWindow.Value:N0}.";
                _lblModelInfoStatus.ForeColor = Color.Green;
            }

            var dialog = new ModelInfoDialog(modelId, displayText);
            dialog.Show(this);
        }
        catch (OperationCanceledException)
        {
            // Dialog closed while fetching; nothing left to update.
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
            {
                _lblModelInfoStatus.ForeColor = Color.Red;
                _lblModelInfoStatus.Text = $"Error: {ex.Message}";
            }
        }
        finally
        {
            if (!IsDisposed)
                _btnModelInfo.Enabled = true;
        }
    }

    private async void BtnCapAutoDetect_Click(object? sender, EventArgs e)
    {
        string modelId = _cmbModelName.Text.Trim();
        if (string.IsNullOrWhiteSpace(modelId))
        {
            SetCapStatus("Select a model first.", Color.Red);
            return;
        }

        if (string.IsNullOrWhiteSpace(_upstreamUrl) ||
            !Uri.TryCreate(_upstreamUrl, UriKind.Absolute, out _))
        {
            SetCapStatus("Set the upstream URL first.", Color.Red);
            return;
        }

        _btnCapAutoDetect.Enabled = false;
        SetCapStatus("Detecting capabilities…", SystemColors.GrayText);

        try
        {
            CapabilityDetectionResult result = await CapabilityDetector.DetectAsync(
                _upstreamUrl, modelId, ResolveApiKey(), _dialogCts.Token);

            if (IsDisposed)
                return;

            // Replace the table contents entirely with the detected capabilities.
            Capabilities = result.Capabilities;
            SetCapStatus(result.Summary, result.Capabilities.Count > 0 ? Color.Green : SystemColors.GrayText);
        }
        catch (OperationCanceledException)
        {
            // Dialog closed while detecting; nothing left to update.
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
                SetCapStatus($"Error: {ex.Message}", Color.Red);
        }
        finally
        {
            if (!IsDisposed)
                _btnCapAutoDetect.Enabled = true;
        }
    }

    private void BtnCapDefaults_Click(object? sender, EventArgs e)
    {
        // Replace the table with the default capability set (text, chat, function calling).
        Capabilities = [.. ModelCapabilities.Defaults];
        SetCapStatus($"Set defaults: {string.Join(", ", ModelCapabilities.Defaults)}.", Color.Green);
    }

    private void BtnCapAdd_Click(object? sender, EventArgs e)
    {
        int idx = _dgvCapabilities.Rows.Add();
        _dgvCapabilities.Rows[idx].Cells[0].Value = string.Empty;
        _dgvCapabilities.Rows[idx].Cells[1].Value = true;
        _dgvCapabilities.CurrentCell = _dgvCapabilities.Rows[idx].Cells[0];
    }

    private void BtnCapRemove_Click(object? sender, EventArgs e)
    {
        int idx = _dgvCapabilities.SelectedRows.Count > 0
            ? _dgvCapabilities.SelectedRows[0].Index
            : _dgvCapabilities.CurrentRow?.Index ?? -1;
        if (idx >= 0 && idx < _dgvCapabilities.Rows.Count)
            _dgvCapabilities.Rows.RemoveAt(idx);
    }

    private void SetCapStatus(string text, Color color)
    {
        _lblCapStatus.Text = text;
        _lblCapStatus.ForeColor = color;
    }

    /// <summary>
    /// The built-in combo cell is select-only; make it editable so the user can pick a known
    /// capability from the dropdown OR type a custom one.
    /// </summary>
    private void DgvCapabilities_EditingControlShowing(object? sender, DataGridViewEditingControlShowingEventArgs e)
    {
        DataGridViewCell? cell = _dgvCapabilities.CurrentCell;
        if (cell is null || _dgvCapabilities.Columns[cell.ColumnIndex].Name != "_colCapCapability")
            return;
        if (e.Control is ComboBox combo)
            combo.DropDownStyle = ComboBoxStyle.DropDown;
    }

    // Holds the typed capability text captured in CellValidating (where the combo is still
    // active) so CellEndEdit can apply it. The grid commits SelectedItem (null for a custom
    // value) rather than the combo's Text, so the captured value is applied after the commit.
    private string? _pendingCapValue;

    /// <summary>
    /// Capture the typed text from the combo while it is still active, and register it in the
    /// column's Items so validation passes. The grid commits SelectedItem (null for a custom
    /// value) rather than the combo's Text, so the captured value is applied in CellEndEdit.
    /// </summary>
    private void DgvCapabilities_CellValidating(object? sender, DataGridViewCellValidatingEventArgs e)
    {
        if (_dgvCapabilities.Columns[e.ColumnIndex].Name != "_colCapCapability")
            return;

        string? value = _dgvCapabilities.EditingControl is ComboBox combo
            ? combo.Text?.Trim()
            : e.FormattedValue?.ToString()?.Trim();

        if (string.IsNullOrWhiteSpace(value))
            return;

        var col = (DataGridViewComboBoxColumn)_dgvCapabilities.Columns[e.ColumnIndex];
        if (!col.Items.Contains(value))
            col.Items.Add(value);

        _pendingCapValue = value;
    }

    /// <summary>
    /// Apply the captured typed text to the cell. The grid has already committed SelectedItem
    /// (null for a custom value) by the time this fires, so set the cell value explicitly.
    /// </summary>
    private void DgvCapabilities_CellEndEdit(object? sender, DataGridViewCellEventArgs e)
    {
        if (_dgvCapabilities.Columns[e.ColumnIndex].Name != "_colCapCapability")
            return;
        if (_pendingCapValue is null)
            return;
        _dgvCapabilities.Rows[e.RowIndex].Cells[e.ColumnIndex].Value = _pendingCapValue;
        _pendingCapValue = null;
        PruneUnusedCustomCapabilityItems();
    }

    /// <summary>
    /// Removes custom entries that CellValidating had to add to the combo's Items so a typed
    /// value could commit, but that no row actually uses — otherwise every abandoned typo
    /// stays in the dropdown for the rest of the dialog's lifetime.
    /// </summary>
    private void PruneUnusedCustomCapabilityItems()
    {
        if (_dgvCapabilities.Columns["_colCapCapability"] is not DataGridViewComboBoxColumn col)
            return;

        HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);
        foreach (DataGridViewRow row in _dgvCapabilities.Rows)
        {
            if (row.Cells["_colCapCapability"].Value is string s && !string.IsNullOrWhiteSpace(s))
                used.Add(s);
        }

        for (int i = col.Items.Count - 1; i >= 0; i--)
        {
            if (col.Items[i] is string item
                && !ModelCapabilities.Tokens.Contains(item)
                && !used.Contains(item))
            {
                col.Items.RemoveAt(i);
            }
        }
    }

    /// <summary>Resolves the API key for the currently selected credential, if any.</summary>
    private string? ResolveApiKey() => _settings?.FindCredential(CredentialName)?.Secret;

    /// <summary>
    /// Records the /v1/models discovery call in the request log, following the same body-capture
    /// gating and per-model redaction as proxied traffic. No-op when no statistics service was
    /// supplied to the dialog.
    /// </summary>
    private void LogFetchModelsRequest(UpstreamModelMetadata.FetchResult result, double durationMs)
    {
        if (_stats is null)
            return;

        string model = _cmbModelName.SelectedItem?.ToString() ?? _cmbModelName.Text ?? string.Empty;
        ModelMapping? mapping = _settings?.FindModelMapping(model);

        RequestLog log = new()
        {
            Method = "GET",
            OllamaPath = "(fetch models)",
            UpstreamPath = "/v1/models",
            Model = model,
            DurationMs = durationMs,
            StatusCode = result.StatusCode,
        };

        if (result.ErrorMessage is null)
        {
            log.Status = RequestStatus.Success;
        }
        else
        {
            log.Status = RequestStatus.Error;
            log.ErrorMessage = result.ErrorMessage;
        }

        if (result.ResponseBody is not null)
        {
            log.ResponseBytes = Encoding.UTF8.GetByteCount(result.ResponseBody);
            if (_settings?.CollectResponseDetails == true)
            {
                log.ResponseBody = mapping?.RedactResponseBodies ?? false
                    ? OllamaProxyHandler.RedactedBodyText
                    : mapping?.RedactSensitiveJsonFields ?? true
                        ? OllamaProxyHandler.RedactSensitiveJsonFields(result.ResponseBody)
                        : result.ResponseBody;
            }
        }
        else
        {
            log.ResponseBytes = -1;
        }

        _stats.AddLog(log);
    }

    /// <summary>
    /// Shows the modal dialog for the supplied <paramref name="mapping"/>. The dialog is
    /// modal — the owner cannot be activated until the user closes it. Returns true and
    /// writes the user's changes back to <paramref name="mapping"/> when accepted.
    /// </summary>
    /// <param name="existingModelItems">Models currently listed in the row's combo cell, used to seed the model picker.</param>
    /// <param name="existingUpstreamUrls">Upstream URLs from all mappings, used to populate the URL dropdown.</param>
    /// <param name="updatedModelItems">Receives the current list of model items after the dialog closes (whether OK or Cancel).</param>
    public static bool ShowConfigureDialog(
        IWin32Window owner,
        ModelMapping mapping,
        IEnumerable<StoredPrompt> instructionSets,
        IEnumerable<StoredCredential> credentials,
        IEnumerable<string> existingModelItems,
        IEnumerable<string> existingUpstreamUrls,
        AppSettings settings,
        StatisticsService? stats,
        out List<string> updatedModelItems)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        ArgumentNullException.ThrowIfNull(instructionSets);
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(existingModelItems);
        ArgumentNullException.ThrowIfNull(existingUpstreamUrls);
        ArgumentNullException.ThrowIfNull(settings);

        using ModelMappingDialog dlg = new();
        dlg._suppressReasoningPrefill = true;
        dlg._settings = settings;
        dlg._stats = stats;
        dlg.PopulateStoredPrompts(instructionSets);
        dlg.PopulateContextSummarizeModels();
        dlg.PopulateCredentials(credentials);
        dlg.PopulateUpstreamTypes(mapping.UpstreamType);
        dlg.PopulateModelType(mapping.ModelType);
        dlg.PopulateFlows(mapping.FlowId);
        dlg.PopulateUpstreamUrls(existingUpstreamUrls, mapping.UpstreamUrl);
        dlg._txtProxyName.Text = mapping.ProxyName ?? string.Empty;
        dlg.CredentialName = mapping.CredentialName;
        dlg._upstreamUrl = mapping.UpstreamUrl ?? string.Empty;
        dlg.PopulateModelItems(existingModelItems, mapping.ModelName);
        dlg.StoredPromptName = mapping.StoredPromptName;
        // Show the target the proxy will actually resolve to, so a stale stored ID cannot leave
        // the dropdown displaying a different model than compaction uses.
        dlg.ContextSummarizeModelName = settings.FindContextSummarizeTarget(mapping)?.ProxyName;
        dlg._chkIsEnabled.Checked = mapping.IsEnabled;
        dlg.Hidden = mapping.Hidden;
        dlg._chkAutoManaged.Checked = mapping.AutoManaged;
        dlg.TemperaturePriority = mapping.TemperaturePriority;
        dlg.RepeatPenaltyPriority = mapping.RepeatPenaltyPriority;
        dlg.EnableThinkingCompatibility = mapping.EnableThinkingCompatibility;
        dlg.ThinkingMode = mapping.ThinkingMode;
        dlg.Capabilities = mapping.Capabilities;

        dlg.EnableSseKeepAlive = mapping.EnableSseKeepAlive;
        dlg.EnableCopilotCompatibility = mapping.EnableCopilotCompatibility;
        dlg.EnableIncludeUsage = mapping.EnableIncludeUsage;
        dlg.EnableHeartbeats = mapping.EnableHeartbeats;
        dlg.UpstreamTimeoutSeconds = mapping.UpstreamTimeoutSeconds;
        dlg.UpstreamConnectRetries = mapping.UpstreamConnectRetries;
        dlg.UpstreamConnectRetryBackoffMs = mapping.UpstreamConnectRetryBackoffMs;
        dlg.ContextWindowTokens = mapping.ContextWindowTokens;
        dlg.ProactiveOverflowPercent = mapping.ProactiveOverflowPercent;
        dlg.ProactiveOverflowTokens = mapping.ProactiveOverflowTokens;
        dlg.AutoCompactPaths = mapping.AutoCompactPaths;
        dlg.RedirectManualCompaction = mapping.RedirectManualCompaction;
        dlg.Temperature = mapping.Temperature;
        dlg.RepeatPenalty = mapping.RepeatPenalty;
        dlg.ReasoningEffortPriority = mapping.ReasoningEffortPriority;
        dlg.ReasoningEffortValues = mapping.ReasoningEffortValues;
        dlg.ReasoningEffortFormat = mapping.ReasoningEffortFormat;
        if (!string.IsNullOrWhiteSpace(mapping.ReasoningEffort))
            dlg.ReasoningEffort = mapping.ReasoningEffort;
        dlg.UpdateSamplingControlStates();
        dlg.UpdateReasoningEffortControlStates();
        dlg._suppressReasoningPrefill = false;
        dlg.TryPrefillReasoningEffortProfile(mapping.ModelName);
        dlg.RedactRequestBodies = mapping.RedactRequestBodies;
        dlg.RedactResponseBodies = mapping.RedactResponseBodies;
        dlg.RedactSensitiveJsonFields = mapping.RedactSensitiveJsonFields;
        dlg.ForwardClientAuthorization = mapping.ForwardClientAuthorization;
        dlg.EnableApiTranslation = mapping.EnableApiTranslation;
        dlg.AnthropicMaxTokens = mapping.AnthropicMaxTokens;
        dlg.AnthropicApiVersion = mapping.AnthropicApiVersion;
        dlg.UpdateCompactionStatus();

        DialogResult result = dlg.ShowDialog(owner);

        updatedModelItems = [.. dlg._cmbModelName.Items.Cast<object>().Select(o => o?.ToString() ?? string.Empty)];

        if (result != DialogResult.OK)
            return false;

        mapping.ProxyName = dlg._txtProxyName.Text.Trim();
        mapping.IsEnabled = dlg._chkIsEnabled.Checked;
        mapping.Hidden = dlg.Hidden;
        mapping.AutoManaged = dlg._chkAutoManaged.Checked;
        // A dialog save is an operator decision, so it outranks discovery's bookkeeping: drop the
        // "missing since" and "disabled by discovery" markers, otherwise the service would keep
        // reporting a disable the operator has just overridden.
        mapping.AutoMissingSinceUtc = null;
        mapping.AutoDisabledUtc = null;
        mapping.AutoDisabledReason = null;
        mapping.UpstreamUrl = dlg._cmbUpstreamUrl.Text.Trim();
        mapping.CredentialName = dlg.CredentialName;
        mapping.UpstreamType = UpstreamTypeExtensions.FromDisplayName(dlg._cmbUpstreamType.SelectedItem?.ToString());
        mapping.ModelType = Enum.TryParse<ModelType>(dlg._cmbModelType.SelectedItem?.ToString(), out ModelType kind)
            ? kind
            : ModelType.Llm;
        string? flowName = dlg._cmbFlow.SelectedItem?.ToString();
        mapping.FlowId = flowName is null or "(none)"
            ? null
            : dlg._settings?.Flows.FirstOrDefault(f => f.Name == flowName)?.Id;
        mapping.ModelName = (dlg._cmbModelName.SelectedItem?.ToString() ?? dlg._cmbModelName.Text ?? string.Empty).Trim();
        mapping.StoredPromptName = dlg.StoredPromptName;
        dlg.ApplyCompactionTarget(mapping);
        mapping.TemperaturePriority = dlg.TemperaturePriority;
        mapping.RepeatPenaltyPriority = dlg.RepeatPenaltyPriority;
        mapping.EnableThinkingCompatibility = dlg.EnableThinkingCompatibility;
        mapping.ThinkingMode = dlg.ThinkingMode;
        mapping.Capabilities = dlg.Capabilities;

        mapping.EnableSseKeepAlive = dlg.EnableSseKeepAlive;
        mapping.EnableCopilotCompatibility = dlg.EnableCopilotCompatibility;
        mapping.EnableIncludeUsage = dlg.EnableIncludeUsage;
        mapping.EnableHeartbeats = dlg.EnableHeartbeats;
        mapping.UpstreamTimeoutSeconds = dlg.UpstreamTimeoutSeconds;
        mapping.UpstreamConnectRetries = dlg.UpstreamConnectRetries;
        mapping.UpstreamConnectRetryBackoffMs = dlg.UpstreamConnectRetryBackoffMs;
        mapping.ContextWindowTokens = dlg.ContextWindowTokens;
        mapping.ProactiveOverflowPercent = dlg.ProactiveOverflowPercent;
        mapping.ProactiveOverflowTokens = dlg.ProactiveOverflowTokens;
        mapping.AutoCompactPaths = dlg.AutoCompactPaths;
        mapping.RedirectManualCompaction = dlg.RedirectManualCompaction;
        mapping.Temperature = dlg.Temperature;
        mapping.RepeatPenalty = dlg.RepeatPenalty;
        mapping.ReasoningEffortPriority = dlg.ReasoningEffortPriority;
        mapping.ReasoningEffort = dlg.ReasoningEffort;
        mapping.ReasoningEffortValues = dlg.ReasoningEffortValues;
        mapping.ReasoningEffortFormat = dlg.ReasoningEffortFormat;
        mapping.RedactRequestBodies = dlg.RedactRequestBodies;
        mapping.RedactResponseBodies = dlg.RedactResponseBodies;
        mapping.RedactSensitiveJsonFields = dlg.RedactSensitiveJsonFields;
        mapping.ForwardClientAuthorization = dlg.ForwardClientAuthorization;
        mapping.EnableApiTranslation = dlg.EnableApiTranslation;
        mapping.AnthropicMaxTokens = dlg.AnthropicMaxTokens;
        mapping.AnthropicApiVersion = string.IsNullOrWhiteSpace(dlg.AnthropicApiVersion) ? "2023-06-01" : dlg.AnthropicApiVersion;
        return true;
    }

    /// <summary>
    /// Writes the Compaction Model selection back onto <paramref name="mapping"/>. Stores the
    /// proxy name the user picked along with its current ID, so the name remains available to
    /// confirm the ID still means the same model when the mapping is later loaded.
    /// </summary>
    private void ApplyCompactionTarget(ModelMapping mapping)
    {
        string? name = ContextSummarizeModelName;
        mapping.ContextSummarizeModelName = name;
        mapping.ContextSummarizeModelId = name is not null && _compactModelNameToId.TryGetValue(name, out int id)
            ? id
            : null;
    }

    private void PopulateModelType(ModelType selected)
    {
        _cmbModelType.Items.Clear();
        foreach (ModelType type in Enum.GetValues<ModelType>())
            _cmbModelType.Items.Add(type.ToString());
        _cmbModelType.SelectedItem = selected.ToString();
    }

    private void PopulateFlows(int? selectedId)
    {
        _cmbFlow.Items.Clear();
        _cmbFlow.Items.Add("(none)");
        List<FlowRecord> flows = _settings?.Flows ?? [];
        foreach (FlowRecord flow in flows)
            _cmbFlow.Items.Add(flow.Name);
        int index = selectedId.HasValue ? flows.FindIndex(f => f.Id == selectedId.Value) : -1;
        _cmbFlow.SelectedIndex = index < 0 ? 0 : index + 1;
    }

    private void PopulateUpstreamTypes(UpstreamType selected)
    {
        _cmbUpstreamType.Items.Clear();
        _cmbUpstreamType.Items.Add(UpstreamType.OpenAI.ToDisplayName());
        _cmbUpstreamType.Items.Add(UpstreamType.Ollama.ToDisplayName());
        _cmbUpstreamType.Items.Add(UpstreamType.Anthropic.ToDisplayName());
        // LlamaCpp is a legacy persisted value treated as OpenAI-compatible; normalize it so old
        // mappings don't show a blank combo (and save back as OpenAI).
        UpstreamType normalized = selected == UpstreamType.LlamaCpp ? UpstreamType.OpenAI : selected;
        _cmbUpstreamType.SelectedItem = normalized.ToDisplayName();
    }

    /// <summary>Display wrapper binding a friendly label to an <see cref="AutoCompactPaths"/> value.</summary>
    private sealed record AutoCompactPathOption(AutoCompactPaths Value, string Label)
    {
        public override string ToString() => Label;
    }

    /// <summary>Display wrapper binding a friendly label to a <see cref="ThinkingMode"/> value.</summary>
    private sealed record ThinkingModeOption(ThinkingMode Mode, string Label)
    {
        public override string ToString() => Label;
    }

    /// <summary>
    /// The order the Thinking Handling list presents its options in: the plain policies first, the
    /// Qwen-specific variant last. Labels and help text come from <see cref="ReasoningVocabulary"/>.
    /// </summary>
    private static readonly ThinkingMode[] ThinkingModeOptions =
    [
        ThinkingMode.LeaveInline,
        ThinkingMode.MoveToReasoningContent,
        ThinkingMode.StripFromOutput,
        ThinkingMode.QwenThinkingCompatible,
    ];

    /// <summary>Display wrapper binding a friendly label to a <see cref="SamplingPriority"/> value.</summary>
    private sealed record SamplingPriorityOption(SamplingPriority Priority, string Label)
    {
        public override string ToString() => Label;
    }

    /// <summary>Display wrapper binding a friendly label to a <see cref="ReasoningEffortFormat"/> value.</summary>
    private sealed record ReasoningEffortFormatOption(ReasoningEffortFormat Format, string Label)
    {
        public override string ToString() => Label;
    }

    private static ReasoningEffortFormatOption[] ReasoningEffortFormatOptions() =>
    [
        new(ReasoningEffortFormat.Legacy, "Legacy (top-level reasoning_effort)"),
        new(ReasoningEffortFormat.Modern, "Modern (nested reasoning.effort)"),
        new(ReasoningEffortFormat.QwenCloud, "Qwen Cloud (extra_body with enable_thinking)"),
        new(ReasoningEffortFormat.ChatTemplateKwargs, "llama.cpp / vLLM (chat_template_kwargs)"),
    ];

    private static SamplingPriorityOption[] SamplingPriorityOptions() =>
    [
        new(SamplingPriority.ClientApp, "Client App Priority (client value wins)"),
        new(SamplingPriority.Proxy, "Proxy Priority (configured value overrides client)"),
        new(SamplingPriority.Provider, "Provider Priority (field omitted, platform setting wins)"),
    ];
}
