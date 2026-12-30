using System.Data.Common;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Core.Security;
using Kaeo.LlmProxy.Services;
using Kaeo.LlmProxy.Services.Mcp;
using Kaeo.LlmProxy.Infrastructure;
using Kaeo.LlmProxy.Infrastructure.Mcp;
using Kaeo.LlmProxy.Infrastructure.Modules;
using Kaeo.LlmProxy.Core.Modules;
using Serilog;

namespace Kaeo.LlmProxy;

internal partial class MainForm : Form
{
    private readonly AppSettings _settings;
    private readonly StatisticsService _stats;
    private readonly ProxyServer _server;
    private readonly OllamaProxyHandler _handler;
    private readonly PerformanceService _perfService;
    private readonly AppDatabase _database;
    private readonly ProxyAccessService _access;
    private readonly ModuleHost _moduleHost;
    private readonly McpServerService _mcpServer;
    private readonly StatisticsService _mcpStats;

    /// <summary>
    /// Requests the proxy answered without calling a model (health probes, static endpoints,
    /// CORS preflight, local stubs, and rejections). Surfaced as its own Logs sub-tab so these
    /// high-frequency rows cannot bury real model traffic in the Proxy tab.
    /// </summary>
    private readonly StatisticsService _nonProxiedStats;

        /// <summary>
        /// Web dashboard (web server) request traffic. Surfaced as its own Logs sub-tab so the
        /// dashboard's own page loads and API calls do not mix with model or MCP traffic.
        /// </summary>
        private readonly StatisticsService _webStats;

        private readonly StreamMonitor? _streamMonitor;

        /// <summary>
        /// Owns the web dashboard listener. Null only in hosts that never create one, in which
        /// case the dashboard's Web Server group reports "not available".
        /// </summary>
        private readonly WebDashboardService? _webDashboard;

                /// <summary>
                /// Drives the auto-managed model scan. Null in hosts that do not run it, in which case the
                /// auto-discovery group reports "not available" and Discover Now is disabled.
                /// </summary>
                private readonly ModelAutoDiscoveryService? _modelDiscovery;

        // Tabs injected by loaded modules
    // module is disabled or unregistered while the dashboard is open.
    private readonly Dictionary<string, TabPage> _moduleTabs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TabPage> _moduleHelpPages = new(StringComparer.OrdinalIgnoreCase);
    private TabControl _helpModulesTabs = null!;
    private TabPage _helpModulesPlaceholder = null!;

    // Cached snapshot of log summaries backing the virtual-mode ListView. Only visible rows
    // (plus a small buffer) are materialized as ListViewItem objects via RetrieveVirtualItem.
    private IReadOnlyList<RequestLog> _logCache = [];
    private IReadOnlyList<RequestLog> _mcpLogCache = [];
    private IReadOnlyList<RequestLog> _nonProxiedLogCache = [];
    private IReadOnlyList<RequestLog> _webLogCache = [];
    private IReadOnlyList<SystemLogEntry> _sysLogCache = [];
    private bool _sysLogRefreshInFlight;

    // Shared so repeated log-detail windows do not leak a GDI font handle per textbox
    // (TextBox.Dispose does not dispose its Font).
    private static readonly Font _detailsFont = new("Consolas", 9F);

        /// <summary>
        /// Debounces the System Logs free-text filter so a database query is not issued per keystroke.
        /// Created lazily on first use and disposed with the form.
        /// </summary>
        private System.Windows.Forms.Timer? _sysLogFilterDebounce;

    // Set while LoadSettingsToForm populates controls so the immediate-save event handlers
    // do not persist values that are merely being loaded.
    private bool _loadingSettings;

    // Set while a dashboard start/stop/restart operation is in flight so rapid repeated clicks
    // cannot start overlapping operations; the refresh methods keep the control buttons
    // disabled for the duration.
    private bool _proxyOperationInProgress;
    private bool _mcpDashOperationInProgress;
    private bool _webDashOperationInProgress;

    // Coalesces concurrent MCP settings applies so rapid successive changes produce at most
    // one in-flight apply plus one follow-up.
    private bool _applyingMcpSettings;
    private bool _mcpSettingsApplyPending;

    internal event EventHandler? MinimizedToTray;

    private const string TestConsoleKeepAliveMarker = "__kaeo_test_console_keep_alive__";

    private static readonly JsonSerializerOptions _indentedJsonOptions = new() { WriteIndented = true };

    // Shared client for the test console. Creating a new HttpClient per test send causes socket
    // churn; per-request timeouts are enforced with a linked CancellationTokenSource instead.
    private static readonly HttpClient _testConsoleClient = new() { Timeout = Timeout.InfiniteTimeSpan };

    // Shows a per-field error glyph instead of silently discarding a settings save when one
    // numeric textbox is invalid.
    private readonly ErrorProvider _inputErrors = new();

    // Right-click menus for the Models grid and the Credentials list. The menus are built once
    // in the constructor; checked states and the instruction-set submenu are refreshed on each
    // Opening so they always describe the row under the cursor.
    private readonly ContextMenuStrip _mappingsContextMenu = new();
    private readonly ContextMenuStrip _credentialsContextMenu = new();
    private readonly ToolStripMenuItem _mnuMappingEnabled = new("Enabled");
    private readonly ToolStripMenuItem _mnuMappingInstructionSet = new("Instruction Set");
    private readonly ToolStripMenuItem _mnuMappingHidden = new("Hidden");
    private readonly ToolStripMenuItem _mnuMappingAuto = new("Auto-Managed");
    private readonly ToolStripMenuItem _mnuMappingCopy = new("Copy");
    private readonly ToolStripMenuItem _mnuCredentialEdit = new("Edit");
    private readonly ToolStripMenuItem _mnuCredentialCopy = new("Copy");

    public MainForm(AppSettings settings, StatisticsService stats, ProxyServer server, OllamaProxyHandler handler, PerformanceService perfService, AppDatabase database, ProxyAccessService access, ModuleHost moduleHost, McpServerService mcpServer, StatisticsService nonProxiedStats, StatisticsService webStats, StreamMonitor? streamMonitor = null, WebDashboardService? webDashboard = null, ModelAutoDiscoveryService? modelDiscovery = null)
    {
        _settings = settings;
        _stats = stats;
        _server = server;
        _handler = handler;
        _perfService = perfService;
        _database = database;
        _access = access;
        _moduleHost = moduleHost;
        _mcpServer = mcpServer;
        _mcpStats = mcpServer.Statistics;
        _nonProxiedStats = nonProxiedStats;
        _webStats = webStats;
        _streamMonitor = streamMonitor;
        _webDashboard = webDashboard;
        _modelDiscovery = modelDiscovery;

                if (_streamMonitor is not null)
                    _streamMonitor.StreamsChanged += OnStreamsChanged;

                InitializeComponent();
        Icon = Program.GetApplicationIcon();

        // Right-click menus for the Models grid and the Credentials list.
        BuildMappingsContextMenu();
        BuildCredentialsContextMenu();

        TabPage usersPage = new("Users");
        usersPage.Controls.Add(new ProxyUsersControl(_database, _access, _settings, _moduleHost, SaveProxyApiKeyRequirement));
        _tabControl.TabPages.Insert(_tabControl.TabPages.IndexOf(_tabCredentials) + 1, usersPage);

        TabPage flowsPage = new("Flows") { Padding = new Padding(4) };
        flowsPage.Controls.Add(new FlowsControl(_database, _settings));
        _tabControl.TabPages.Insert(_tabControl.TabPages.IndexOf(usersPage) + 1, flowsPage);

        // Inject configuration tabs for already-loaded modules and track module registry
        // changes so imports, enables, disables, and removals update the tabs live.
        _moduleHost.ModulesChanged += OnModulesChanged;
        AddModuleTabs();
        BuildHelpContent();
        AddModuleHelpPages();

        // Virtual mode materializes only the visible rows (plus a small buffer) instead of
        // creating a ListViewItem for every log entry on each refresh.
        _lstLogs.VirtualMode = true;
        _lstLogs.RetrieveVirtualItem += LstLogs_RetrieveVirtualItem;
        _lstMcpLogs.VirtualMode = true;
        _lstMcpLogs.RetrieveVirtualItem += LstMcpLogs_RetrieveVirtualItem;
        _lstNonProxiedLogs.VirtualMode = true;
        _lstNonProxiedLogs.RetrieveVirtualItem += LstNonProxiedLogs_RetrieveVirtualItem;
        _lstWebLogs.VirtualMode = true;
        _lstWebLogs.RetrieveVirtualItem += LstWebLogs_RetrieveVirtualItem;
        _lstSysLogs.VirtualMode = true;
        _lstSysLogs.RetrieveVirtualItem += LstSysLogs_RetrieveVirtualItem;

        // Capture the selected entry's identity at selection time so a timer refresh that shifts
        // rows between selection and details lookup cannot show the wrong entry.
        _lstLogs.SelectedIndexChanged += LogList_SelectedIndexChanged;
        _lstMcpLogs.SelectedIndexChanged += LogList_SelectedIndexChanged;
        _lstNonProxiedLogs.SelectedIndexChanged += LogList_SelectedIndexChanged;
        _lstWebLogs.SelectedIndexChanged += LogList_SelectedIndexChanged;

        _stats.StatsChanged += OnStatsChanged;
        _mcpStats.StatsChanged += OnMcpStatsChanged;
        _server.StatusChanged += OnServerStatusChanged;
        _perfService.Sampled += OnPerfSampled;
        _chkApiExplorer.CheckedChanged += (_, _) => UpdateApiExplorerUrlLabel();
        _lblApiExplorerUrl.Click += LblApiExplorerUrl_Click;
        _lblApiSpecUrl.Click += LblApiSpecUrl_Click;
        _lblMcpApiExplorerUrl.Click += LblMcpApiExplorerUrl_Click;
        _lblMcpSpecUrl.Click += LblMcpSpecUrl_Click;

        // Settings on the Settings tab persist immediately when changed; only the Listener
        // group (port/address) requires an explicit save because it needs a proxy restart.
        _txtMaxLogs.Validated += (_, _) => SaveGeneralSettings();
        _txtCompactionFallback.Validated += (_, _) => SaveGeneralSettings();
        _cmbCopilotCompactionModel.SelectedIndexChanged += (_, _) => SaveGeneralSettings();
        _chkCopilotCompactionRouting.CheckedChanged += (_, _) => SaveGeneralSettings();
        _cmbCompactionInstructionSet.SelectedIndexChanged += (_, _) => SaveGeneralSettings();
        _txtCompactionTarget.Validated += (_, _) => SaveGeneralSettings();
        _txtMaxConcurrentCompactions.Validated += (_, _) => SaveGeneralSettings();
        _chkAutoStart.CheckedChanged += (_, _) => SaveGeneralSettings();
        _chkStartWithDashboard.CheckedChanged += (_, _) => SaveGeneralSettings();
        _chkRunAsAdmin.CheckedChanged += (_, _) => SaveGeneralSettings();
        _chkAllowMultipleInstances.CheckedChanged += (_, _) => SaveGeneralSettings();
        _chkCollectDetails.CheckedChanged += (_, _) => SaveGeneralSettings();
        _chkCollectResponseDetails.CheckedChanged += (_, _) => SaveGeneralSettings();
        _chkDebugMode.CheckedChanged += (_, _) => SaveGeneralSettings();
        _chkIrTranslation.CheckedChanged += (_, _) => SaveGeneralSettings();
        _chkIncludeUsage.CheckedChanged += (_, _) => SaveGeneralSettings();
        _txtTeamCityVersion.Validated += (_, _) => SaveGeneralSettings();
        _txtOctopusVersion.Validated += (_, _) => SaveGeneralSettings();
        _chkCollectLocalStubs.CheckedChanged += (_, _) => SaveGeneralSettings();
        _chkCollectRejectedRequests.CheckedChanged += (_, _) => SaveGeneralSettings();
        _chkCollectHealthProbes.CheckedChanged += (_, _) => SaveGeneralSettings();
        _chkCollectVersionExplorer.CheckedChanged += (_, _) => SaveGeneralSettings();
        _chkCollectCorsPreflight.CheckedChanged += (_, _) => SaveGeneralSettings();
        _chkPerformanceSampling.CheckedChanged += (_, _) => SaveGeneralSettings();
        _chkApiExplorer.CheckedChanged += (_, _) => SaveGeneralSettings();

        // The global SSE keep-alive switch and interval live on the Settings tab with the other
        // immediately-saved options, so they follow the same convention: the checkbox saves on
        // toggle and the interval on validation (a half-typed value is never persisted).
        _chkSseKeepAlive.CheckedChanged += (_, _) => SaveGeneralSettings();
        _txtKeepAliveInterval.Validated += (_, _) => SaveKeepAliveSettings();
        _txtLogDir.Validated += (_, _) => SaveLoggingSettings();
        _cmbMinLevel.SelectedIndexChanged += (_, _) => SaveLoggingSettings();
        _cmbHeartbeatLevel.SelectedIndexChanged += (_, _) => SaveLoggingSettings();
        _txtAppLogSize.Validated += (_, _) => SaveLoggingSettings();
        _txtAppLogRetain.Validated += (_, _) => SaveLoggingSettings();
        _txtReqLogSize.Validated += (_, _) => SaveLoggingSettings();
        _txtRequestDbPath.Validated += (_, _) => SaveLoggingSettings();
        _txtLogRetention.Validated += (_, _) => SaveLoggingSettings();

        // Web dashboard settings use an explicit Save button (they need an application restart);
        // these handlers only refresh the URL preview label.
        _chkWebDashboardEnabled.CheckedChanged += (_, _) => UpdateWebDashboardUrlLabel();
        _txtWebDashboardPort.TextChanged += (_, _) => UpdateWebDashboardUrlLabel();
        _txtWebDashboardAddress.TextChanged += (_, _) => UpdateWebDashboardUrlLabel();
        _cmbWebDashboardScheme.SelectedIndexChanged += (_, _) => UpdateWebDashboardUrlLabel();

        // The Dashboard tab shows the browsable URL for the running listener; clicking it opens
        // the browser, which is the same address the tray menu uses.
        _lblDashWebUrlValue.Click += LblDashWebUrlValue_Click;

        // MCP tab settings persist and restart the server immediately, like the Settings tab.
        _mcpServer.StatusChanged += OnMcpStatusChanged;
        if (_webDashboard is not null)
            _webDashboard.StatusChanged += OnWebDashboardStatusChanged;
        _chkMcpEnabled.CheckedChanged += (_, _) => OnMcpSettingChanged();
        _chkMcpApiExplorer.CheckedChanged += (_, _) => UpdateMcpApiExplorerUrlLabel();
        _chkMcpApiExplorer.CheckedChanged += (_, _) => OnMcpSettingChanged();
        _chkMcpCollectRequest.CheckedChanged += (_, _) => OnMcpSettingChanged();
        _chkMcpCollectResponse.CheckedChanged += (_, _) => OnMcpSettingChanged();
        _nudMcpPort.Validated += (_, _) => OnMcpSettingChanged();
        _cboMcpListenAddress.SelectedIndexChanged += (_, _) => OnMcpSettingChanged();
        _cboMcpListenAddress.Validated += (_, _) => OnMcpSettingChanged();
        _btnMcpApply.Click += (_, _) => OnMcpSettingChanged();

        // System Logs tab
        // Levels are a filter set: every level is listed and starts checked, and the user can
        // combine any subset. The drop-down lists them all with checkboxes.
        foreach (string level in SystemLogLevels)
            _clbSysLogLevel.AddItem(level, true);

        // Wired only after the items exist: adding an item with a check state raises the control's
        // internal ItemCheck, and a refresh posted from there would run before the form is usable.
        _clbSysLogLevel.SelectionChanged += (_, _) => RefreshSystemLogsDebounced();
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        LoadSettingsToForm();
        RefreshStatus();
        RefreshStats();
        RefreshMcpStats();
        RefreshLogs();
        RefreshMcpLogs();
        RefreshNonProxiedLogs();
        RefreshSystemLogs();
        RefreshHeartbeats();
        RefreshCredentials();
        RefreshModules();
        RefreshModuleFolderBox();
        LoadMcpSettingsToForm();
        UpdateMcpStatusDisplays();
        RefreshWebDashboardStatus();
        _stats.ConnectionHealthChanged += OnConnectionHealthChanged;
        _database.ModelMappingsSaved += OnModelMappingsSaved;
        _cmbRefreshInterval.SelectedIndex = 1; // default: 2 s
        _refreshTimer.Start();
        _tabControl.SelectedIndexChanged += TabControl_SelectedIndexChanged;
    }

    /// <summary>
    /// Re-syncs the mappings grid whenever the window regains focus. The web dashboard edits the
    /// same <see cref="AppSettings.ModelMappings"/> list, and the grid is only a snapshot of it.
    /// </summary>
    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        SyncMappingsGridFromSettings();
    }

    /// <summary>
    /// Marshals a mapping re-sync onto the UI thread after the database rewrote the mapping table
    /// (the web dashboard does this from an ASP.NET request thread).
    /// </summary>
    private void OnModelMappingsSaved()
    {
        if (IsDisposed || !IsHandleCreated)
            return;

        try
        {
            BeginInvoke(SyncMappingsGridFromSettings);
        }
        catch (InvalidOperationException)
        {
            // The form was disposed between the check and the marshal — nothing left to refresh.
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Hide to tray instead of closing when user clicks X.
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            MinimizedToTray?.Invoke(this, EventArgs.Empty);
            return;
        }
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _refreshTimer.Stop();
        _sysLogFilterDebounce?.Stop();
        _sysLogFilterDebounce?.Dispose();
        _sysLogFilterDebounce = null;
        _stats.StatsChanged -= OnStatsChanged;
        _mcpStats.StatsChanged -= OnMcpStatsChanged;
        _stats.ConnectionHealthChanged -= OnConnectionHealthChanged;
        _database.ModelMappingsSaved -= OnModelMappingsSaved;
        _server.StatusChanged -= OnServerStatusChanged;
        _perfService.Sampled -= OnPerfSampled;
        _moduleHost.ModulesChanged -= OnModulesChanged;
        _mcpServer.StatusChanged -= OnMcpStatusChanged;
        if (_webDashboard is not null)
            _webDashboard.StatusChanged -= OnWebDashboardStatusChanged;
        if (_streamMonitor is not null)
            _streamMonitor.StreamsChanged -= OnStreamsChanged;
        _inputErrors.Dispose();
        base.OnFormClosed(e);
    }

    // ── MCP tab ─────────────────────────────────────────────────────────────

    private void LoadMcpSettingsToForm()
    {
        _loadingSettings = true;
        try
        {
            McpServerSettings settings = _mcpServer.LoadSettings();

            _chkMcpEnabled.Checked = settings.Enabled;
            _chkMcpApiExplorer.Checked = settings.EnableApiExplorer;
            _chkMcpCollectRequest.Checked = settings.CollectRequestDetails;
            _chkMcpCollectResponse.Checked = settings.CollectResponseDetails;
            _nudMcpPort.Value = Math.Clamp(settings.ListenPort, (int)_nudMcpPort.Minimum, (int)_nudMcpPort.Maximum);
            PopulateListenAddressOptions(_cboMcpListenAddress, settings.ListenAddress);
            UpdateMcpApiExplorerUrlLabel();
        }
        finally
        {
            _loadingSettings = false;
        }
    }

    private void SaveMcpSettingsFromForm()
    {
        McpServerSettings settings = new()
        {
            Enabled = _chkMcpEnabled.Checked,
            ListenPort = (int)_nudMcpPort.Value,
            ListenAddress = _cboMcpListenAddress.Text.Trim(),
            EnableApiExplorer = _chkMcpApiExplorer.Checked,
            CollectRequestDetails = _chkMcpCollectRequest.Checked,
            CollectResponseDetails = _chkMcpCollectResponse.Checked,
        };

        _mcpServer.SaveSettings(settings);
    }

    private void OnMcpSettingChanged()
    {
        if (_loadingSettings)
            return;

        UpdateMcpApiExplorerUrlLabel();
        if (!TryPersist("MCP settings", () => { SaveMcpSettingsFromForm(); return true; }))
            return;
        _ = ApplyMcpServerSettingsAsync();
    }

    private async Task ApplyMcpServerSettingsAsync()
    {
        if (_applyingMcpSettings)
        {
            _mcpSettingsApplyPending = true;
            return;
        }

        _applyingMcpSettings = true;
        _btnMcpApply.Enabled = false;

        try
        {
            do
            {
                _mcpSettingsApplyPending = false;

                try
                {
                    await _mcpServer.ApplySettingsAsync();
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Failed to apply MCP server settings");
                }
            } while (_mcpSettingsApplyPending);
        }
        finally
        {
            _applyingMcpSettings = false;
            _btnMcpApply.Enabled = true;
            UpdateMcpStatusDisplays();
        }
    }

    private void OnMcpStatusChanged(object? sender, string status)
    {
        // Never run the fallback on the raiser's thread: if the handle is not created yet the
        // status is read by OnLoad anyway. The catch covers the dispose race between the check
        // and BeginInvoke during shutdown.
        if (IsDisposed || !IsHandleCreated)
            return;
        try
        {
            BeginInvoke(UpdateMcpStatusDisplays);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void UpdateMcpStatusLabel() => _lblMcpStatus.Text = _mcpServer.Status;

    /// <summary>
    /// Updates the MCP tab's status label and the dashboard MCP Status group from the
    /// service's current runtime state.
    /// </summary>
    private void UpdateMcpStatusDisplays()
    {
        UpdateMcpStatusLabel();
        RefreshMcpDashboardStatus();
    }

    /// <summary>
    /// Refreshes the dashboard MCP Status group: shows the status plus the address and port
    /// the MCP server is currently running on (fixed until the service restarts) and
    /// enables/disables the MCP control buttons accordingly.
    /// </summary>
    private void RefreshMcpDashboardStatus()
    {
        bool running = _mcpServer.IsRunning;
        string status = _mcpServer.Status;

        _lblDashMcpStatusValue.Text = running ? "Running" : status;
        _lblDashMcpStatusValue.ForeColor = running
            ? Color.Green
            : status.StartsWith("Failed", StringComparison.OrdinalIgnoreCase)
                ? Color.Red
                : SystemColors.ControlText;

        _lblDashMcpAddressValue.Text = running ? _mcpServer.ListenAddress : "-";
        _lblDashMcpPortValue.Text = running ? _mcpServer.ListenPort.ToString() : "-";

        _btnDashMcpStart.Enabled = !running && !_mcpDashOperationInProgress;
        _btnDashMcpStop.Enabled = running && !_mcpDashOperationInProgress;
        // Restart stays enabled while stopped: a refused bind leaves the server not running, and
        // retrying the bind is exactly what a stopped-but-enabled server needs.
        _btnDashMcpRestart.Enabled = !_mcpDashOperationInProgress;
    }

    /// <summary>
    /// Builds the MCP API Explorer (Scalar) URL from the form's listen address and port,
    /// substituting localhost for wildcard bind addresses.
    /// </summary>
    private string BuildMcpApiExplorerUrl() => FormatLocalBaseUrl(_cboMcpListenAddress.Text, (int)_nudMcpPort.Value, McpServerHost.ScalarPath);

        /// <summary>
        /// Builds the MCP OpenAPI specification (JSON) URL from the form's listen address and
        /// port, substituting localhost for wildcard bind addresses.
        /// </summary>
        private string BuildMcpSpecUrl() => FormatLocalBaseUrl(_cboMcpListenAddress.Text, (int)_nudMcpPort.Value, McpServerHost.SpecPath);

    /// <summary>
    /// Updates the MCP API Explorer and OpenAPI spec URL note labels based on the current
    /// enable state, listen address, and port.
    /// </summary>
    private void UpdateMcpApiExplorerUrlLabel()
    {
        if (!_chkMcpApiExplorer.Checked)
        {
            _lblMcpApiExplorerUrl.Text = "API Explorer URL: (enable to see URL)";
            _lblMcpApiExplorerUrl.ForeColor = SystemColors.GrayText;
            _lblMcpApiExplorerUrl.Cursor = Cursors.Default;
            _lblMcpSpecUrl.Text = "OpenAPI Spec URL: (enable to see URL)";
            _lblMcpSpecUrl.ForeColor = SystemColors.GrayText;
            _lblMcpSpecUrl.Cursor = Cursors.Default;
            return;
        }

        _lblMcpApiExplorerUrl.Text = $"API Explorer URL: {BuildMcpApiExplorerUrl()}";
        _lblMcpApiExplorerUrl.ForeColor = SystemColors.Highlight;
        _lblMcpApiExplorerUrl.Cursor = Cursors.Hand;
        _lblMcpSpecUrl.Text = $"OpenAPI Spec URL: {BuildMcpSpecUrl()}";
        _lblMcpSpecUrl.ForeColor = SystemColors.Highlight;
        _lblMcpSpecUrl.Cursor = Cursors.Hand;
    }

    private void LblMcpApiExplorerUrl_Click(object? sender, EventArgs e)
    {
        if (_chkMcpApiExplorer.Checked)
            OpenUrlInBrowser(BuildMcpApiExplorerUrl());
    }

    private void LblMcpSpecUrl_Click(object? sender, EventArgs e)
    {
        if (_chkMcpApiExplorer.Checked)
            OpenUrlInBrowser(BuildMcpSpecUrl());
    }

    // ── Status ──────────────────────────────────────────────────────────

    /// <summary>
    /// Refreshes the dashboard Proxy Status group: shows the status plus the address and port
    /// the proxy is currently bound to (fixed until the proxy restarts) and enables/disables
    /// the proxy control buttons accordingly.
    /// </summary>
    private void RefreshStatus()
    {
        bool running = _server.IsRunning;
        _lblStatusValue.Text = running ? "Running" : "Stopped";
        _lblStatusValue.ForeColor = running ? Color.Green : Color.Red;
        _lblStatusAddressValue.Text = running ? _server.ListenAddress : "-";
        _lblStatusPortValue.Text = running ? _server.ListenPort.ToString() : "-";
        _btnStart.Enabled = !running && !_proxyOperationInProgress;
        _btnStop.Enabled = running && !_proxyOperationInProgress;
        _btnRestart.Enabled = running && !_proxyOperationInProgress;
    }

    /// <summary>
    /// Builds the proxy API Explorer (Scalar) URL from the persisted listener settings,
    /// substituting localhost for wildcard bind addresses.
    /// </summary>
    private string BuildApiExplorerUrl() => FormatLocalBaseUrl(_settings.ListenAddress, _settings.ListenPort, EndpointPaths.Scalar);

            /// <summary>
            /// Builds the proxy OpenAPI specification (JSON) URL from the persisted listener settings,
            /// substituting localhost for wildcard bind addresses.
            /// </summary>
            private string BuildApiSpecUrl() => FormatLocalBaseUrl(_settings.ListenAddress, _settings.ListenPort, EndpointPaths.OpenApiSpec);

        /// <summary>
        /// Formats a local HTTP URL, substituting "localhost" for any wildcard bind address
        /// so the generated link is always clickable from this machine.
        /// </summary>
        private static string FormatLocalBaseUrl(string host, int port, string path)
        {
            return $"http://{NetworkingHelpers.ResolveBrowsableHost(host)}:{port}{path}";
        }

    /// <summary>
    /// Updates the API Explorer and OpenAPI spec URL note labels based on the current enable
    /// state, listen address, and port.
    /// </summary>
    private void UpdateApiExplorerUrlLabel()
    {
        if (!_chkApiExplorer.Checked)
        {
            _lblApiExplorerUrl.Text = "API Explorer URL: (enable to see URL)";
            _lblApiExplorerUrl.ForeColor = SystemColors.GrayText;
            _lblApiExplorerUrl.Cursor = Cursors.Default;
            _lblApiSpecUrl.Text = "OpenAPI Spec URL: (enable to see URL)";
            _lblApiSpecUrl.ForeColor = SystemColors.GrayText;
            _lblApiSpecUrl.Cursor = Cursors.Default;
            return;
        }

        _lblApiExplorerUrl.Text = $"API Explorer URL: {BuildApiExplorerUrl()}";
        _lblApiExplorerUrl.ForeColor = SystemColors.Highlight;
        _lblApiExplorerUrl.Cursor = Cursors.Hand;
        _lblApiSpecUrl.Text = $"OpenAPI Spec URL: {BuildApiSpecUrl()}";
        _lblApiSpecUrl.ForeColor = SystemColors.Highlight;
        _lblApiSpecUrl.Cursor = Cursors.Hand;
    }

    private void LblApiExplorerUrl_Click(object? sender, EventArgs e)
    {
        if (_chkApiExplorer.Checked)
            OpenUrlInBrowser(BuildApiExplorerUrl());
    }

    private void LblApiSpecUrl_Click(object? sender, EventArgs e)
    {
        if (_chkApiExplorer.Checked)
            OpenUrlInBrowser(BuildApiSpecUrl());
    }

    /// <summary>Opens the given URL in the system's default browser.</summary>
    private static void OpenUrlInBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            Log.Warning(ex, "Failed to open the default browser for {Url}", url);
            MessageBox.Show($"Could not open the default browser: {ex.Message}", "Error",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void OnServerStatusChanged(object? sender, string status)
    {
        if (IsDisposed || !IsHandleCreated) return;
        if (InvokeRequired)
        {
            SafeBeginInvoke(RefreshStatus);
            return;
        }
        RefreshStatus();
    }

    /// <summary>
    /// Posts to the UI thread, tolerating the dispose race between the IsDisposed/IsHandleCreated
    /// check and BeginInvoke while the form is closing on the UI thread.
    /// </summary>
    private void SafeBeginInvoke(Action action)
    {
        try
        {
            BeginInvoke(action);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    /// <summary>
    /// Runs a synchronous button operation with the button disabled so a click re-entering
    /// through a MessageBox message pump cannot retrigger it.
    /// </summary>
    private static void RunOnceWhileDisabled(Button button, Action operation)
    {
        if (!button.Enabled)
            return;

        button.Enabled = false;
        try
        {
            operation();
        }
        finally
        {
            button.Enabled = true;
        }
    }

    private void BtnStart_Click(object? sender, EventArgs e)
    {
        if (_proxyOperationInProgress)
            return;

        _proxyOperationInProgress = true;
        RefreshStatus();

        try
        {
            _server.Start(_settings.ListenPort, _settings.ListenAddress, _settings.MaxConcurrentRequests);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Failed to start: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _proxyOperationInProgress = false;
            RefreshStatus();
        }
    }

    private async void BtnStop_Click(object? sender, EventArgs e)
    {
        if (_proxyOperationInProgress)
            return;

        _proxyOperationInProgress = true;
        RefreshStatus();

        try
        {
            await _server.StopAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Error stopping: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _proxyOperationInProgress = false;
            RefreshStatus();
        }
    }

    private async void BtnRestart_Click(object? sender, EventArgs e)
    {
        if (_proxyOperationInProgress)
            return;

        _proxyOperationInProgress = true;
        RefreshStatus();

        try
        {
            await _server.RestartAsync(_settings.ListenPort, _settings.ListenAddress, _settings.MaxConcurrentRequests);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Error restarting: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _proxyOperationInProgress = false;
            RefreshStatus();
        }
    }

    private async void BtnDashMcpStart_Click(object? sender, EventArgs e)
    {
        if (_mcpDashOperationInProgress)
            return;

        _mcpDashOperationInProgress = true;
        RefreshMcpDashboardStatus();

        try
        {
            await _mcpServer.StartAsync(forceStart: true);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to start the MCP server from the dashboard");
            MessageBox.Show($"Failed to start the MCP server: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _mcpDashOperationInProgress = false;
            RefreshMcpDashboardStatus();
        }
    }

    private async void BtnDashMcpStop_Click(object? sender, EventArgs e)
    {
        if (_mcpDashOperationInProgress)
            return;

        _mcpDashOperationInProgress = true;
        RefreshMcpDashboardStatus();

        try
        {
            await _mcpServer.StopAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to stop the MCP server from the dashboard");
            MessageBox.Show($"Error stopping the MCP server: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _mcpDashOperationInProgress = false;
            RefreshMcpDashboardStatus();
        }
    }

    private async void BtnDashMcpRestart_Click(object? sender, EventArgs e)
    {
        if (_mcpDashOperationInProgress)
            return;

        _mcpDashOperationInProgress = true;
        RefreshMcpDashboardStatus();

        try
        {
            await _mcpServer.RestartAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to restart the MCP server from the dashboard");
            MessageBox.Show($"Error restarting the MCP server: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _mcpDashOperationInProgress = false;
            RefreshMcpDashboardStatus();
        }
    }

    // ── Web dashboard status group ──────────────────────────────────────────

    private void OnWebDashboardStatusChanged(object? sender, string status)
    {
        if (IsDisposed || !IsHandleCreated)
            return;
        try
        {
            BeginInvoke(RefreshWebDashboardStatus);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    /// <summary>
    /// Refreshes the dashboard Web Server group: shows whether the listener is up, the browsable
    /// URL, and the address/port it bound, and enables the control buttons accordingly.
    /// </summary>
    private void RefreshWebDashboardStatus()
    {
        if (_webDashboard is null)
        {
            _lblDashWebStatusValue.Text = "Not available";
            _lblDashWebUrlValue.Text = "-";
            _lblDashWebUrlValue.Cursor = Cursors.Default;
            _lblDashWebPortValue.Text = "-";
            _btnDashWebStart.Enabled = false;
            _btnDashWebStop.Enabled = false;
            _btnDashWebRestart.Enabled = false;
            return;
        }

        bool running = _webDashboard.IsRunning;
        string status = _webDashboard.Status;

        _lblDashWebStatusValue.Text = running ? "Running" : status;
        _lblDashWebStatusValue.ForeColor = running
            ? Color.Green
            : status.StartsWith("Failed", StringComparison.OrdinalIgnoreCase)
                ? Color.Red
                : SystemColors.ControlText;

        string? url = _webDashboard.Url;
        _lblDashWebUrlValue.Text = running ? url ?? "-" : "-";
        _lblDashWebUrlValue.Cursor = running && url is not null ? Cursors.Hand : Cursors.Default;
        _lblDashWebUrlValue.ForeColor = running && url is not null ? SystemColors.Highlight : SystemColors.ControlText;
        _lblDashWebPortValue.Text = $"{_webDashboard.ListenAddress}:{_webDashboard.ListenPort}";

        _btnDashWebStart.Enabled = !running && _webDashboard.CanControl && !_webDashOperationInProgress;
        _btnDashWebStop.Enabled = running && !_webDashOperationInProgress;
        _btnDashWebRestart.Enabled = running && !_webDashOperationInProgress;
    }

    private void LblDashWebUrlValue_Click(object? sender, EventArgs e)
    {
        if (_webDashboard is { IsRunning: true } dashboard && dashboard.Url is { Length: > 0 } url)
            OpenUrlInBrowser(url);
    }

    private async void BtnDashWebStart_Click(object? sender, EventArgs e)
    {
        if (_webDashboard is null || _webDashOperationInProgress)
            return;

        _webDashOperationInProgress = true;
        RefreshWebDashboardStatus();

        try
        {
            await _webDashboard.StartAsync(forceStart: true);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to start the web dashboard from the dashboard");
            MessageBox.Show($"Failed to start the web server: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _webDashOperationInProgress = false;
            RefreshWebDashboardStatus();
        }
    }

    private async void BtnDashWebStop_Click(object? sender, EventArgs e)
    {
        if (_webDashboard is null || _webDashOperationInProgress)
            return;

        _webDashOperationInProgress = true;
        RefreshWebDashboardStatus();

        try
        {
            await _webDashboard.StopAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to stop the web dashboard from the dashboard");
            MessageBox.Show($"Error stopping the web server: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _webDashOperationInProgress = false;
            RefreshWebDashboardStatus();
        }
    }

    private async void BtnDashWebRestart_Click(object? sender, EventArgs e)
    {
        if (_webDashboard is null || _webDashOperationInProgress)
            return;

        _webDashOperationInProgress = true;
        RefreshWebDashboardStatus();

        try
        {
            await _webDashboard.RestartAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to restart the web dashboard from the dashboard");
            MessageBox.Show($"Error restarting the web server: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _webDashOperationInProgress = false;
            RefreshWebDashboardStatus();
        }
    }

    // ── Stats ────────────────────────────────────────────────────────────────

    private void RefreshStats()
    {
        _lblTotalRequestsValue.Text = _stats.TotalRequests.ToString("N0");
        _lblTotalErrorsValue.Text = _stats.TotalErrors.ToString("N0");
        _lblPromptTokensValue.Text = _stats.TotalPromptTokens.ToString("N0");
        _lblCompletionTokensValue.Text = _stats.TotalCompletionTokens.ToString("N0");
        _lblRpsValue.Text = _stats.RequestsPerSecond.ToString("F2");
    }

    private void OnStatsChanged(object? sender, EventArgs e)
    {
        if (IsDisposed || !IsHandleCreated) return;
        if (InvokeRequired)
        {
            SafeBeginInvoke(RefreshStats);
            return;
        }
        RefreshStats();
    }

    private void RefreshMcpStats()
    {
        _lblMcpTotalRequestsValue.Text = _mcpStats.TotalRequests.ToString("N0");
        _lblMcpTotalErrorsValue.Text = _mcpStats.TotalErrors.ToString("N0");
        _lblMcpRpsValue.Text = _mcpStats.RequestsPerSecond.ToString("F2");
    }

    private void OnMcpStatsChanged(object? sender, EventArgs e)
    {
        if (IsDisposed || !IsHandleCreated) return;
        if (InvokeRequired)
        {
            SafeBeginInvoke(RefreshMcpStats);
            return;
        }
        RefreshMcpStats();
    }

    private void OnPerfSampled(object? sender, EventArgs e)
    {
        if (IsDisposed || !IsHandleCreated) return;
        if (InvokeRequired)
        {
            SafeBeginInvoke(UpdatePerfLabels);
            return;
        }
        UpdatePerfLabels();
    }

    private void UpdatePerfLabels()
    {
        _lblCpuValue.Text = $"{_perfService.CpuPercent:F1}%";
        _lblRamValue.Text = $"{_perfService.MemoryMb:F0} MB";
        UpdateDatabaseStorageLabels();
    }

    /// <summary>
    /// Refreshes the database storage rows of the Process Performance group. The sizes are read
    /// from the file system rather than sampled by <see cref="PerformanceService"/>, so they stay
    /// correct when performance sampling is switched off; the dashboard tick keeps them moving in
    /// that case.
    /// </summary>
    private void UpdateDatabaseStorageLabels()
    {
        DatabaseStorageInfo storage = _database.GetStorageInfo();

        if (storage.IsInMemory)
        {
            _lblDbValue.Text = "in-memory";
            _lblWalValue.Text = _lblShmValue.Text = _lblDbTotalValue.Text = "—";
            return;
        }

        _lblDbValue.Text = FormatFileSize(storage.DatabaseBytes);
        _lblWalValue.Text = FormatFileSize(storage.WalBytes);
        _lblShmValue.Text = FormatFileSize(storage.SharedMemoryBytes);
        _lblDbTotalValue.Text = FormatFileSize(storage.TotalBytes);
    }

    /// <summary>
    /// File size in the largest unit that still leaves a whole number in front of the decimal. A
    /// database runs from a few kilobytes to multiple gigabytes, so a fixed MB suffix would read as
    /// 0.00 MB or 2048.00 MB.
    /// </summary>
    private static string FormatFileSize(long bytes) => bytes switch
    {
        < 0 => "?",
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):F2} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):F2} GB",
    };

    private void BtnResetStats_Click(object? sender, EventArgs e) =>
        RunOnceWhileDisabled(_btnResetStats, () =>
        {
            _stats.Reset();
            RefreshStats();
            RefreshLogs();
        });

    private void BtnResetMcpStats_Click(object? sender, EventArgs e) =>
        RunOnceWhileDisabled(_btnResetMcpStats, () =>
        {
            _mcpStats.Reset();
            RefreshMcpStats();
            RefreshMcpLogs();
        });

    // ── Logs ─────────────────────────────────────────────────────────────────

        /// <summary>
        /// The levels offered in the System Logs filter, in severity order. Kept in sync with the
        /// Serilog level names so what the user checks matches what the sink wrote.
        /// </summary>
        private static readonly string[] SystemLogLevels =
            ["Verbose", "Debug", "Information", "Warning", "Error", "Fatal"];

        /// <summary>
        /// Case-insensitive free-text match across the fields a user can see in a request-log row,
        /// so the same term works whether it names a method, a path, a model, or a status. A blank
        /// filter matches everything.
        /// </summary>
        private static bool MatchesFilter(RequestLog log, string filter)
        {
            if (string.IsNullOrWhiteSpace(filter))
                return true;

            return log.Method.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || log.OllamaPath.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || log.Model.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || log.OriginalModel.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || log.Status.ToString().Contains(filter, StringComparison.OrdinalIgnoreCase)
                || log.StatusCode.ToString().Contains(filter, StringComparison.OrdinalIgnoreCase)
                || (log.ClientAddress?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false);
        }

        private void RefreshLogs()
        {
            if (IsDisposed || !IsHandleCreated) return;

            string filter = _txtProxyLogFilter.Text;
            _logCache = [.. _stats.GetRecentLogs().Where(log => MatchesFilter(log, filter))];
            _lstLogs.VirtualListSize = _logCache.Count;
            _lstLogs.Invalidate();
        }

        private void RefreshMcpLogs()
        {
            if (IsDisposed || !IsHandleCreated) return;

            string filter = _txtMcpLogFilter.Text;
            _mcpLogCache = [.. _mcpStats.GetRecentLogs().Where(log => MatchesFilter(log, filter))];
            _lstMcpLogs.VirtualListSize = _mcpLogCache.Count;
            _lstMcpLogs.Invalidate();
        }

        private void RefreshNonProxiedLogs()
        {
            if (IsDisposed || !IsHandleCreated) return;

            string filter = _txtNonProxiedLogFilter.Text;
            _nonProxiedLogCache = [.. _nonProxiedStats.GetRecentLogs().Where(log => MatchesFilter(log, filter))];
            _lstNonProxiedLogs.VirtualListSize = _nonProxiedLogCache.Count;
            _lstNonProxiedLogs.Invalidate();
        }

        private void RefreshWebLogs()
        {
            if (IsDisposed || !IsHandleCreated) return;

            string filter = _txtWebLogFilter.Text;
            _webLogCache = [.. _webStats.GetRecentLogs().Where(log => MatchesFilter(log, filter))];
            _lstWebLogs.VirtualListSize = _webLogCache.Count;
            _lstWebLogs.Invalidate();
        }

        /// <summary>
        /// Re-applies the active tab's filter. Text filters are applied in memory over the cached
        /// summaries rather than re-queried, so typing re-filters instantly without a database round
        /// trip; the timer-driven refresh still re-reads the store.
        /// </summary>
        private void LogFilter_TextChanged(object? sender, EventArgs e) => RefreshActiveLogTab();

        private void SysLogFilter_TextChanged(object? sender, EventArgs e) =>
            RefreshSystemLogsDebounced();

        /// <summary>
        /// Re-queries after the heartbeat split is toggled and persists the choice. The split is applied in
        /// SQL rather than to the cached rows, so a refresh is required rather than a re-render.
        /// </summary>
        private void SysLogHideHeartbeats_CheckedChanged(object? sender, EventArgs e)
        {
            if (_loadingSettings)
                return;

            SaveGeneralSettings();
            RefreshSystemLogs();
        }

        /// <summary>
        /// Refreshes the System Logs list after a short debounce so a fast typist does not trigger a
        /// database query per keystroke. The debounce timer is created once and restarted on each call.
        /// </summary>
        private void RefreshSystemLogsDebounced()
        {
            _sysLogFilterDebounce ??= new System.Windows.Forms.Timer { Interval = 250 };
            _sysLogFilterDebounce.Tick -= SysLogFilterDebounce_Tick;
            _sysLogFilterDebounce.Tick += SysLogFilterDebounce_Tick;
            _sysLogFilterDebounce.Stop();
            _sysLogFilterDebounce.Start();
        }

        private void SysLogFilterDebounce_Tick(object? sender, EventArgs e)
        {
            _sysLogFilterDebounce?.Stop();
            RefreshSystemLogs();
        }

    private void LstLogs_RetrieveVirtualItem(object? sender, RetrieveVirtualItemEventArgs e)
    {
        if (e.ItemIndex < 0 || e.ItemIndex >= _logCache.Count)
        {
            e.Item = new ListViewItem(string.Empty);
            return;
        }

        RequestLog log = _logCache[e.ItemIndex];
        var item = new ListViewItem(log.Timestamp.ToString("M/d HH:mm:ss"));
        item.SubItems.Add(log.Method);
        item.SubItems.Add(log.OllamaPath);
        item.SubItems.Add(string.IsNullOrEmpty(log.OriginalModel) ? log.Model : $"{log.OriginalModel} → {log.Model}");
        item.SubItems.Add(log.Status.ToString());
        item.SubItems.Add($"{log.DurationMs:F0}");
        item.SubItems.Add(log.PromptTokens > 0 ? log.PromptTokens.ToString() : string.Empty);
        item.SubItems.Add(log.CompletionTokens > 0 ? log.CompletionTokens.ToString() : string.Empty);
        item.SubItems.Add(log.ReasoningTokens > 0 ? log.ReasoningTokens.ToString() : string.Empty);
        item.SubItems.Add(log.CachedPromptTokens > 0 ? log.CachedPromptTokens.ToString() : string.Empty);
        item.SubItems.Add(log.DraftN > 0 ? $"{(double)log.DraftNAccepted / log.DraftN * 100:F0}%" : string.Empty);
        item.SubItems.Add(FormatBytes(log.RequestBytes, log.ResponseBytes));
        item.Tag = log;

        item.ForeColor = log.Status switch
        {
            RequestStatus.Error => Color.Red,
            RequestStatus.Cancelled => Color.DarkOrange,
            _ => SystemColors.WindowText,
        };

        e.Item = item;
    }

    private void LstMcpLogs_RetrieveVirtualItem(object? sender, RetrieveVirtualItemEventArgs e)
    {
        if (e.ItemIndex < 0 || e.ItemIndex >= _mcpLogCache.Count)
        {
            e.Item = new ListViewItem(string.Empty);
            return;
        }

        RequestLog log = _mcpLogCache[e.ItemIndex];
        var item = new ListViewItem(log.Timestamp.ToString("M/d HH:mm:ss"));
        item.SubItems.Add(log.Method);
        item.SubItems.Add(log.OllamaPath);
        item.SubItems.Add(log.Status.ToString());
        item.SubItems.Add($"{log.DurationMs:F0}");
        item.SubItems.Add(FormatBytes(log.RequestBytes, log.ResponseBytes));
        item.Tag = log;

        item.ForeColor = log.Status switch
        {
            RequestStatus.Error => Color.Red,
            RequestStatus.Cancelled => Color.DarkOrange,
            _ => SystemColors.WindowText,
        };

        e.Item = item;
    }

    private void LstNonProxiedLogs_RetrieveVirtualItem(object? sender, RetrieveVirtualItemEventArgs e)
    {
        if (e.ItemIndex < 0 || e.ItemIndex >= _nonProxiedLogCache.Count)
        {
            e.Item = new ListViewItem(string.Empty);
            return;
        }

        RequestLog log = _nonProxiedLogCache[e.ItemIndex];
        var item = new ListViewItem(log.Timestamp.ToString("M/d HH:mm:ss"));
        item.SubItems.Add(log.Method);
        item.SubItems.Add(log.OllamaPath);
        item.SubItems.Add(log.Status.ToString());
        item.SubItems.Add($"{log.DurationMs:F0}");
        item.SubItems.Add(FormatBytes(log.RequestBytes, log.ResponseBytes));
        item.Tag = log;

        item.ForeColor = log.Status switch
        {
            RequestStatus.Error => Color.Red,
            RequestStatus.Cancelled => Color.DarkOrange,
            _ => SystemColors.WindowText,
        };

        e.Item = item;
    }

    private void LstWebLogs_RetrieveVirtualItem(object? sender, RetrieveVirtualItemEventArgs e)
    {
        if (e.ItemIndex < 0 || e.ItemIndex >= _webLogCache.Count)
        {
            e.Item = new ListViewItem(string.Empty);
            return;
        }

        RequestLog log = _webLogCache[e.ItemIndex];
        var item = new ListViewItem(log.Timestamp.ToString("M/d HH:mm:ss"));
        item.SubItems.Add(log.Method);
        item.SubItems.Add(log.OllamaPath);
        item.SubItems.Add(log.Status.ToString());
        item.SubItems.Add($"{log.DurationMs:F0}");
        item.SubItems.Add(FormatBytes(log.RequestBytes, log.ResponseBytes));
        item.Tag = log;

        item.ForeColor = log.Status switch
        {
            RequestStatus.Error => Color.Red,
            RequestStatus.Cancelled => Color.DarkOrange,
            _ => SystemColors.WindowText,
        };

        e.Item = item;
    }

    private void BtnClearLogs_Click(object? sender, EventArgs e) =>
        RunOnceWhileDisabled(_btnClearLogs, () =>
        {
            try
            {
                if (_logSubTabs.SelectedTab == _logMcpPage)
                {
                    _mcpStats.ClearLogs();
                    _mcpLogCache = [];
                    _lstMcpLogs.VirtualListSize = 0;
                    _lstMcpLogs.Invalidate();
                }
                else if (_logSubTabs.SelectedTab == _logNonProxiedPage)
                {
                    _nonProxiedStats.ClearLogs();
                    _nonProxiedLogCache = [];
                    _lstNonProxiedLogs.VirtualListSize = 0;
                    _lstNonProxiedLogs.Invalidate();
                }
                else if (_logSubTabs.SelectedTab == _logWebPage)
                {
                    _webStats.ClearLogs();
                    _webLogCache = [];
                    _lstWebLogs.VirtualListSize = 0;
                    _lstWebLogs.Invalidate();
                }
                else if (_logSubTabs.SelectedTab == _tabSysLogs)
                {
                    _database.ClearSystemLogs();
                    AppLogger.SysLog.Clear();
                    RefreshSystemLogs();
                }
                else
                {
                    _stats.ClearLogs();
                    _logCache = [];
                    _lstLogs.VirtualListSize = 0;
                    _lstLogs.Invalidate();
                }
            }
            catch (IOException ex)
            {
                // Another instance may hold the database file; degrade instead of crashing.
                Log.Warning(ex, "Could not clear logs");
                MessageBox.Show(
                    $"The logs could not be cleared.\n\n{ex.Message}\n\nAnother instance may be holding the database file.",
                    "Clear Failed", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        });

    private void BtnRefreshLogs_Click(object? sender, EventArgs e) =>
        RunOnceWhileDisabled(_btnRefreshLogs, RefreshActiveLogTab);

    private void BtnLogDetails_Click(object? sender, EventArgs e)
    {
        if (_logSubTabs.SelectedTab == _logMcpPage)
            ShowSelectedLogDetails(_lstMcpLogs, _mcpLogCache, LogSource.Mcp);
        else if (_logSubTabs.SelectedTab == _logNonProxiedPage)
            ShowSelectedLogDetails(_lstNonProxiedLogs, _nonProxiedLogCache, LogSource.NonProxied);
        else if (_logSubTabs.SelectedTab == _logWebPage)
            ShowSelectedLogDetails(_lstWebLogs, _webLogCache, LogSource.Web);
        else if (_logSubTabs.SelectedTab == _tabSysLogs)
            ShowSelectedSysLogDetails();
        else
            ShowSelectedLogDetails(_lstLogs, _logCache, LogSource.Proxy);
    }

    private void ShowSelectedSysLogDetails()
    {
        if (_lstSysLogs.SelectedIndices.Count == 0)
        {
            MessageBox.Show("Select a log entry first.", "No selection",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        int index = _lstSysLogs.SelectedIndices[0];
        if (index < 0 || index >= _sysLogCache.Count)
            return;

        SystemLogEntry entry = _sysLogCache[index];

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Timestamp : {entry.Timestamp:yyyy-MM-dd HH:mm:ss.fff}");
        sb.AppendLine($"Level     : {entry.Level}");
        sb.AppendLine($"Source    : {entry.SourceContext ?? "—"}");
        sb.AppendLine();
        sb.AppendLine("── Message ──────────────────────────────────────────────────────");
        sb.AppendLine(entry.Message);
        if (!string.IsNullOrEmpty(entry.Exception))
        {
            sb.AppendLine();
            sb.AppendLine("── Exception ──────────────────────────────────────────────────");
            sb.AppendLine(entry.Exception);
        }

        using var form = new Form
        {
            Text = $"System Log — {entry.Timestamp:HH:mm:ss} [{entry.Level}]",
            Size = new Size(780, 540),
            MinimumSize = new Size(500, 300),
            MaximizeBox = true,
            FormBorderStyle = FormBorderStyle.Sizable,
            ShowInTaskbar = false,
            StartPosition = FormStartPosition.CenterParent,
        };
        form.Controls.Add(CreateLogDetailsTextBox(sb.ToString()));
        form.ShowDialog(this);
    }

    private void LstSysLogs_DoubleClick(object? sender, EventArgs e) =>
        ShowSelectedSysLogDetails();

    private void LogList_SelectedIndexChanged(object? sender, EventArgs e)
    {
        if (sender is not ListView list || list.SelectedIndices.Count == 0)
            return;

        IReadOnlyList<RequestLog> cache =
            list == _lstMcpLogs ? _mcpLogCache :
            list == _lstNonProxiedLogs ? _nonProxiedLogCache : _logCache;

        int index = list.SelectedIndices[0];
        if (index >= 0 && index < cache.Count)
            list.Tag = cache[index].RequestId;
    }

    private void ShowSelectedLogDetails(ListView list, IReadOnlyList<RequestLog> cache, LogSource source)
    {
        if (list.SelectedIndices.Count == 0)
        {
            MessageBox.Show("Select a log entry first.", "No selection",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        // Prefer the identity captured at selection time: a refresh may have shifted rows since.
        if (list.Tag is string requestId && !string.IsNullOrEmpty(requestId))
        {
            foreach (RequestLog entry in cache)
            {
                if (entry.RequestId == requestId)
                {
                    ShowLogDetails(entry, source);
                    return;
                }
            }
        }

        int index = list.SelectedIndices[0];
        if (index >= 0 && index < cache.Count)
            ShowLogDetails(cache[index], source);
    }

    private void LstLogs_DoubleClick(object? sender, EventArgs e) =>
        ShowSelectedLogDetails(_lstLogs, _logCache, LogSource.Proxy);

    private void LstMcpLogs_DoubleClick(object? sender, EventArgs e) =>
        ShowSelectedLogDetails(_lstMcpLogs, _mcpLogCache, LogSource.Mcp);

    private void LstNonProxiedLogs_DoubleClick(object? sender, EventArgs e) =>
        ShowSelectedLogDetails(_lstNonProxiedLogs, _nonProxiedLogCache, LogSource.NonProxied);

    private void LstWebLogs_DoubleClick(object? sender, EventArgs e) =>
        ShowSelectedLogDetails(_lstWebLogs, _webLogCache, LogSource.Web);

    private void ShowLogDetails(RequestLog log, LogSource source)
    {
        // The in-memory entry is a lightweight summary without request/response bodies.
        // Load the full entry from SQLite on demand so large bodies stay out of memory.
        RequestLog? full = _database.LoadFullLogEntry(log.Timestamp, source);
        if (full is null)
        {
            MessageBox.Show("Log entry not found in the database. It may have been pruned.",
                "Not Found", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        log = full;

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Timestamp : {log.Timestamp:yyyy-MM-dd HH:mm:ss.fff}");
        sb.AppendLine($"Method    : {log.Method}");
        sb.AppendLine($"Path      : {log.OllamaPath}");
        // Attribution: which caller produced this row. Decisive for the headless requests that
        // carry no model or meaningful path (health probes, unknown endpoints, malformed bodies),
        // which otherwise give nothing to trace a source from.
        if (!string.IsNullOrEmpty(log.ClientAddress))
            sb.AppendLine($"Client    : {log.ClientAddress}");
        // Derived from the agent string, so extension traffic is nameable without reading the header.
        string? clientTag = ClientTag.Classify(log.UserAgent);
        if (!string.IsNullOrEmpty(clientTag))
            sb.AppendLine($"Client app: {clientTag}");
        if (!string.IsNullOrEmpty(log.UserAgent))
            sb.AppendLine($"Agent     : {log.UserAgent}");
        if (source == LogSource.Proxy)
        {
            sb.AppendLine($"Upstream  : {log.UpstreamPath}");
            if (string.IsNullOrEmpty(log.OriginalModel))
                sb.AppendLine($"Model     : {log.Model}");
            else
                sb.AppendLine($"Model     : {log.OriginalModel} → {log.Model} (compact redirect)");
        }
        sb.AppendLine($"Status    : {log.Status} ({log.StatusCode})");
        if (source == LogSource.Proxy)
            sb.AppendLine($"Streaming : {log.Streaming}");
        if (!string.IsNullOrEmpty(log.StopReason))
            sb.AppendLine($"Stop Reason: {log.StopReason}");
        sb.AppendLine($"Duration  : {log.DurationMs:F1} ms");
        if (source == LogSource.Proxy)
        {
            sb.AppendLine($"Tokens    : {log.PromptTokens} prompt + {log.CompletionTokens} completion (total {log.TotalTokens})");
            sb.AppendLine($"            {log.CachedPromptTokens} cached prompt, {log.ReasoningTokens} reasoning");
        }
        sb.AppendLine($"Bytes     : {FormatBytes(log.RequestBytes, log.ResponseBytes)} (request / response)");

        if (!string.IsNullOrEmpty(log.DebugSummary))
        {
            sb.AppendLine();
            sb.AppendLine("── Debug: applied overrides & transformations ────────────────");
            sb.AppendLine(log.DebugSummary);
        }

        if (!string.IsNullOrEmpty(log.ErrorMessage))
        {
            sb.AppendLine();
            sb.AppendLine("── Error ──────────────────────────────────────────────────────");
            sb.AppendLine(log.ErrorMessage);
        }

        if (log.ExceptionId.HasValue)
        {
            // Each source's exceptions live in its own statistics instance; querying the proxy
            // instance for an MCP/non-proxied entry would never find them.
            StatisticsService statsForSource = source switch
            {
                LogSource.Mcp => _mcpStats,
                LogSource.NonProxied => _nonProxiedStats,
                LogSource.Web => _webStats,
                _ => _stats,
            };
            ExceptionDetail? ex = statsForSource.GetException(log.ExceptionId.Value);
            if (ex is not null)
            {
                sb.AppendLine();
                sb.AppendLine("── Exception ──────────────────────────────────────────────────");
                sb.AppendLine($"Type    : {ex.ExceptionType}");
                sb.AppendLine($"Message : {ex.Message}");

                if (ex.InnerExceptions.Count > 0)
                {
                    sb.AppendLine("Inner   :");
                    foreach (string inner in ex.InnerExceptions)
                        sb.AppendLine($"  {inner}");
                }

                if (!string.IsNullOrEmpty(ex.StackTrace))
                {
                    sb.AppendLine();
                    sb.AppendLine("Stack Trace:");
                    sb.AppendLine(ex.StackTrace);
                }
            }
        }

        using var detailForm = new Form
        {
            Text = $"Log Details — {log.Timestamp:HH:mm:ss} {log.OllamaPath}",
            Size = new Size(780, 540),
            MinimumSize = new Size(500, 300),
            MaximizeBox = true,
            FormBorderStyle = FormBorderStyle.Sizable,
            ShowInTaskbar = false,
            StartPosition = FormStartPosition.CenterParent,
        };

        TabControl tabControl = new()
        {
            Dock = DockStyle.Fill,
            Name = "_tabLogDetails",
        };

        TabPage summaryTab = new()
        {
            Name = "_tabLogSummary",
            Padding = new Padding(8),
            Text = "Summary",
        };

        TextBox summaryText = CreateLogDetailsTextBox(sb.ToString());
        summaryTab.Controls.Add(summaryText);
        tabControl.Controls.Add(summaryTab);

        if (log.RequestBody is not null)
        {
            TabPage requestTab = new()
            {
                Name = "_tabLogRequestBody",
                Padding = new Padding(8),
                Text = "Request Body",
            };

            requestTab.Controls.Add(CreateLogDetailsTextBox(FormatBody(log.RequestBody)));
            tabControl.Controls.Add(requestTab);
        }

        if (log.UpstreamRequestBody is not null)
        {
            TabPage upstreamTab = new()
            {
                Name = "_tabLogUpstreamRequestBody",
                Padding = new Padding(8),
                Text = "Upstream Request Body",
            };

            upstreamTab.Controls.Add(CreateLogDetailsTextBox(FormatBody(log.UpstreamRequestBody)));
            tabControl.Controls.Add(upstreamTab);
        }

        if (log.UpstreamResponseBody is not null)
        {
            TabPage upstreamResponseTab = new()
            {
                Name = "_tabLogUpstreamResponseBody",
                Padding = new Padding(8),
                Text = "Upstream Response Body (OpenAI)",
            };

            upstreamResponseTab.Controls.Add(CreateLogDetailsTextBox(FormatBody(log.UpstreamResponseBody)));
            tabControl.Controls.Add(upstreamResponseTab);
        }

        if (log.ResponseBody is not null)
        {
            TabPage responseTab = new()
            {
                Name = "_tabLogResponseBody",
                Padding = new Padding(8),
                Text = "Response Body (Ollama)",
            };

            TextBox responseText = CreateLogDetailsTextBox(FormatBody(log.ResponseBody));
            responseTab.Controls.Add(responseText);
            tabControl.Controls.Add(responseTab);
        }

        if (log.RequestHeaders is not null)
        {
            TabPage requestHeadersTab = new()
            {
                Name = "_tabLogRequestHeaders",
                Padding = new Padding(8),
                Text = "Request Headers",
            };

            requestHeadersTab.Controls.Add(CreateLogDetailsTextBox(log.RequestHeaders));
            tabControl.Controls.Add(requestHeadersTab);
        }

        if (log.ResponseHeaders is not null)
        {
            TabPage responseHeadersTab = new()
            {
                Name = "_tabLogResponseHeaders",
                Padding = new Padding(8),
                Text = "Response Headers",
            };

            responseHeadersTab.Controls.Add(CreateLogDetailsTextBox(log.ResponseHeaders));
            tabControl.Controls.Add(responseHeadersTab);
        }

        detailForm.Controls.Add(tabControl);
        detailForm.ShowDialog(this);
    }

    private static TextBox CreateLogDetailsTextBox(string text)
    {
        return new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Both,
            WordWrap = false,
            Font = _detailsFont,
            Text = text,
        };
    }

    private static string FormatBytes(long requestBytes, long responseBytes)
    {
        static string Fmt(long b) => b switch
        {
            < 0 => "?",
            < 1024 => $"{b} B",
            < 1024 * 1024 => $"{b / 1024.0:F1} KB",
            _ => $"{b / (1024.0 * 1024):F2} MB",
        };
        return $"{Fmt(requestBytes)} / {Fmt(responseBytes)}";
    }

    private static string FormatBody(string body)
    {
        if (TryFormatJson(body, out string? formattedJson))
            return formattedJson;

        if (LooksLikeServerSentEvents(body))
            return FormatServerSentEvents(body);

        return body;
    }

    private static bool TryFormatJson(string body, out string formattedJson)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            formattedJson = JsonSerializer.Serialize(doc, _indentedJsonOptions);
            return true;
        }
        catch (JsonException)
        {
            formattedJson = string.Empty;
            return false;
        }
    }

    private static bool LooksLikeServerSentEvents(string body)
    {
        ReadOnlySpan<char> span = body.AsSpan().TrimStart();
        return span.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || span.StartsWith("event:", StringComparison.OrdinalIgnoreCase)
            || span.StartsWith("id:", StringComparison.OrdinalIgnoreCase)
            || span.StartsWith("retry:", StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatServerSentEvents(string body)
    {
        var sb = new StringBuilder();
        using var reader = new StringReader(body);

        while (reader.ReadLine() is string line)
        {
            if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                string payload = line[5..].TrimStart();
                if (string.Equals(payload, "[DONE]", StringComparison.Ordinal))
                {
                    sb.AppendLine("data: [DONE]");
                    continue;
                }

                if (TryFormatJson(payload, out string? formattedPayload))
                {
                    sb.AppendLine("data:");
                    using var payloadReader = new StringReader(formattedPayload);
                    while (payloadReader.ReadLine() is string payloadLine)
                        sb.Append("  ").AppendLine(payloadLine);
                    continue;
                }
            }

            sb.AppendLine(line);
        }

        return sb.ToString().TrimEnd();
    }

    // ── System Logs tab ─────────────────────────────────────────────────────

    private void RefreshSystemLogs()
    {
        // Skip when a query is already running; the next timer tick picks up any newer filter.
        if (IsDisposed || !IsHandleCreated || _sysLogRefreshInFlight)
            return;

        _sysLogRefreshInFlight = true;
        _ = RefreshSystemLogsCoreAsync();
    }

    /// <summary>
    /// Runs the SQLite query off the UI thread and materializes only the visible rows through
    /// virtual mode, so a large system_logs table cannot stall the window every refresh tick.
    /// </summary>
    private async Task RefreshSystemLogsCoreAsync()
    {
        try
        {
            // Only send levels the user actually checked; with every level checked (the initial
            // state) the set covers all rows and the query needs no level clause at all.
            List<string> levels = [.. _clbSysLogLevel.SelectedItems];
            List<string>? levelFilters =
                levels.Count > 0 && levels.Count < SystemLogLevels.Length ? levels : null;
            string? searchText = string.IsNullOrWhiteSpace(_txtSysLogFilter.Text) ? null : _txtSysLogFilter.Text.Trim();
            bool hideHeartbeats = _chkSysLogHideHeartbeats.Checked;

            IReadOnlyList<SystemLogEntry> entries = await Task.Run(() => _database.GetSystemLogs(
                levelFilter: null, limit: 500, levelFilters: levelFilters, searchText: searchText,
                excludeHeartbeats: hideHeartbeats));

            if (IsDisposed)
                return;

            _sysLogCache = entries;

            bool dbHealthy = AppLogger.DbSink?.IsUsingDatabase ?? true;
            string scope = levelFilters is null ? "all levels" : $"{levelFilters.Count} level(s)";
            if (hideHeartbeats)
                scope += ", heartbeats hidden";
            _lblSysLogStatus.Text = dbHealthy
                ? $"Database ({entries.Count} entries, {scope})"
                : "Fallback file active (DB unavailable)";
            _lblSysLogStatus.ForeColor = dbHealthy ? SystemColors.ControlText : Color.OrangeRed;

            _lstSysLogs.VirtualListSize = entries.Count;
            _lstSysLogs.Invalidate();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not refresh system logs");
            if (!IsDisposed)
            {
                _lblSysLogStatus.Text = $"Error: {ex.Message}";
                _lblSysLogStatus.ForeColor = Color.OrangeRed;
            }
        }
        finally
        {
            _sysLogRefreshInFlight = false;
        }
    }

    private void LstSysLogs_RetrieveVirtualItem(object? sender, RetrieveVirtualItemEventArgs e)
    {
        if (e.ItemIndex < 0 || e.ItemIndex >= _sysLogCache.Count)
        {
            e.Item = new ListViewItem(string.Empty);
            return;
        }

        SystemLogEntry entry = _sysLogCache[e.ItemIndex];
        var item = new ListViewItem(entry.Timestamp.ToString("yyyy-MM-dd HH:mm:ss"));
        item.SubItems.Add(entry.Level);
        item.SubItems.Add(entry.Message);
        item.SubItems.Add(entry.SourceContext ?? "");
        item.ForeColor = entry.Level switch
        {
            "Error" or "Fatal" => Color.OrangeRed,
            "Warning" => Color.DarkOrange,
            _ => SystemColors.ControlText,
        };
        item.Tag = entry;
        e.Item = item;
    }

    private void RefreshTimer_Tick(object? sender, EventArgs e)
    {
        if (_tabControl.SelectedTab == _tabLogs && _chkAutoRefresh.Checked)
            RefreshActiveLogTab();
        // Storage sizes are file reads rather than sampled metrics, so this tick is what keeps them
        // current when performance sampling is disabled and Sampled never fires.
        else if (_tabControl.SelectedTab == _tabDashboard)
            UpdateDatabaseStorageLabels();
    }

    private void RefreshActiveLogTab()
    {
        if (_logSubTabs.SelectedTab == _logMcpPage)
            RefreshMcpLogs();
        else if (_logSubTabs.SelectedTab == _logNonProxiedPage)
            RefreshNonProxiedLogs();
        else if (_logSubTabs.SelectedTab == _logWebPage)
            RefreshWebLogs();
        else if (_logSubTabs.SelectedTab == _tabSysLogs)
            RefreshSystemLogs();
        else if (_logSubTabs.SelectedTab == _logStreamsPage)
            RefreshStreams();
        else
            RefreshLogs();
    }

    private void LogSubTabs_SelectionChanged(object? sender, EventArgs e) =>
        RefreshActiveLogTab();

    // ── Heartbeats tab ──────────────────────────────────────────────────────

    private void OnConnectionHealthChanged(object? sender, EventArgs e)
    {
        if (IsDisposed || !IsHandleCreated) return;
        if (InvokeRequired)
        {
            SafeBeginInvoke(RefreshHeartbeats);
            return;
        }
        RefreshHeartbeats();
    }

    // ── Streams tab ────────────────────────────────────────────────────────

    private void OnStreamsChanged(object? sender, EventArgs e)
    {
        if (IsDisposed || !IsHandleCreated) return;
        if (InvokeRequired)
        {
            SafeBeginInvoke(RefreshStreams);
            return;
        }
        RefreshStreams();
    }

    private void LstStreams_SelectedIndexChanged(object? sender, EventArgs e) =>
        UpdateStreamLivePanes();

    private void RefreshStreams()
    {
        if (IsDisposed || !IsHandleCreated || _streamMonitor is null)
            return;

        IReadOnlyList<StreamSnapshot> live = _streamMonitor.Snapshot();
        IReadOnlyList<StreamSnapshot> history = _streamMonitor.RecentHistory();

        // Remember the selected request ID so we can restore it after rebuild.
        string? selectedId = _lstStreams.SelectedItems.Count > 0
            ? (_lstStreams.SelectedItems[0].Tag as StreamSnapshot)?.RequestId
            : null;

        _lstStreams.BeginUpdate();
        try
        {
            _lstStreams.Items.Clear();

            // Live streams first, then completed history (newest completed first).
            foreach (StreamSnapshot s in live)
                AddStreamRow(s, live: true);

            foreach (StreamSnapshot s in history)
                AddStreamRow(s, live: false);

            // Restore selection.
            if (selectedId is not null)
            {
                foreach (ListViewItem row in _lstStreams.Items)
                {
                    if ((row.Tag as StreamSnapshot)?.RequestId == selectedId)
                    {
                        row.Selected = true;
                        break;
                    }
                }
            }
        }
        finally
        {
            _lstStreams.EndUpdate();
        }

        UpdateStreamLivePanes();
    }

    private void AddStreamRow(StreamSnapshot s, bool live)
    {
        string timeText = s.StartedUtc.ToLocalTime().ToString("HH:mm:ss");
        string stateText;
        Color rowColor;

        if (live)
        {
            stateText = FormatStreamStateText(s.State);
            rowColor = s.State switch
            {
                StreamState.Streaming => Color.Green,
                StreamState.Waiting => Color.DarkOrange,
                _ => SystemColors.WindowText,
            };
        }
        else
        {
            TimeSpan dur = s.EndedUtc == DateTime.MinValue
                ? TimeSpan.Zero
                : s.EndedUtc - s.StartedUtc;

            stateText = dur.TotalSeconds < 1
                ? "Completed"
                : dur.TotalMinutes >= 1
                    ? $"Completed ({dur.TotalMinutes:F0}m {dur.Seconds}s)"
                    : $"Completed ({dur.Seconds}s)";

            rowColor = SystemColors.GrayText;
        }

        var item = new ListViewItem(timeText);
        item.SubItems.Add(s.Kind.ToString());
        item.SubItems.Add(s.Method);
        item.SubItems.Add(s.Path);
        item.SubItems.Add(s.Model);
        item.SubItems.Add(stateText);
        item.SubItems.Add(FormatBytesCompact(s.UpstreamBytes));
        item.SubItems.Add(FormatBytesCompact(s.ClientBytes));
        item.SubItems.Add(s.FrameCount.ToString());
        item.Tag = s;
        item.ForeColor = rowColor;

        _lstStreams.Items.Add(item);
    }

    private void UpdateStreamLivePanes()
    {
        if (_lstStreams.SelectedItems.Count == 0)
        {
            _txtStreamRaw.Clear();
            _txtStreamForwarded.Clear();
            return;
        }

        if (_lstStreams.SelectedItems[0].Tag is not StreamSnapshot snapshot)
            return;

        _txtStreamRaw.Text = snapshot.RawUpstreamText;
        _txtStreamForwarded.Text = snapshot.ForwardedText;

        _txtStreamRaw.Select(_txtStreamRaw.TextLength, 0);
        _txtStreamRaw.ScrollToCaret();
        _txtStreamForwarded.Select(_txtStreamForwarded.TextLength, 0);
        _txtStreamForwarded.ScrollToCaret();
    }

    private static string FormatStreamStateText(StreamState state) => state switch
    {
        StreamState.Connecting => "Connecting",
        StreamState.Streaming => "Streaming",
        StreamState.Waiting => "Waiting",
        _ => state.ToString(),
    };

    private static string FormatBytesCompact(long bytes)
    {
        if (bytes >= 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1}M";
        if (bytes >= 1024) return $"{bytes / 1024.0:F1}K";
        return bytes.ToString();
    }

    private void RefreshHeartbeats()
    {
        Dictionary<string, ConnectionHealthSnapshot> snapshots = _stats.GetConnectionHealthStats()
            .ToDictionary(s => s.Model, StringComparer.OrdinalIgnoreCase);
        List<ConnectionHealthDisplayRow> rows = [];

        foreach (ModelMapping mapping in _settings.ModelMappings)
        {
            string modelName = string.IsNullOrWhiteSpace(mapping.ProxyName)
                ? mapping.ModelName
                : mapping.ProxyName;

            if (string.IsNullOrWhiteSpace(modelName))
                continue;

            // ProxyName/ModelName can be null on a deserialized mapping; TryGetValue throws on a
            // null key, which would surface inside a timer/health callback.
            ConnectionHealthSnapshot? proxySnapshot = null;
            ConnectionHealthSnapshot? modelSnapshot = null;
            if (!string.IsNullOrWhiteSpace(mapping.ProxyName))
                snapshots.TryGetValue(mapping.ProxyName, out proxySnapshot);
            if (!string.IsNullOrWhiteSpace(mapping.ModelName))
                snapshots.TryGetValue(mapping.ModelName, out modelSnapshot);
            ConnectionHealthSnapshot? snapshot = PickSnapshot(proxySnapshot, modelSnapshot);

            rows.Add(new ConnectionHealthDisplayRow(
                modelName,
                mapping.IsEnabled && mapping.EnableHeartbeats,
                mapping.IsEnabled && mapping.EnableSseKeepAlive && _settings.EnableSseKeepAlive,
                snapshot?.Attempts ?? 0,
                snapshot?.Failures ?? 0,
                snapshot?.LastAttemptUtc ?? default,
                snapshot?.LastStatus ?? "Not checked",
                snapshot?.LastError ?? string.Empty,
                snapshot?.Count ?? 0,
                snapshot?.LastSentUtc ?? default));
        }

        // Counters left over from models that are no longer mapped are deliberately dropped: a
        // deleted or renamed model can never be probed again, so its stale numbers only push the
        // models that matter off the visible rows. Reset counters clears them from memory.
        PopulatePingGrid(rows);
        PopulateKeepAliveGrid(rows);
    }

    /// <summary>Fills the liveness-ping grid from the shared connection-health rows.</summary>
    private void PopulatePingGrid(IReadOnlyList<ConnectionHealthDisplayRow> rows)
    {
        _lstPings.BeginUpdate();
        _lstPings.Items.Clear();

        foreach (ConnectionHealthDisplayRow row in rows
            .OrderByDescending(r => r.LastPingUtc)
            .ThenBy(r => r.Model, StringComparer.OrdinalIgnoreCase))
        {
            ListViewItem item = new(row.Model);
            item.SubItems.Add(row.PingEnabled ? "Yes" : "No");
            item.SubItems.Add(row.LastStatus);
            item.SubItems.Add(row.Pings.ToString("N0"));
            item.SubItems.Add(row.PingFailures.ToString("N0"));
            item.SubItems.Add(FormatTimestamp(row.LastPingUtc));
            item.SubItems.Add(string.IsNullOrWhiteSpace(row.LastError) ? "—" : row.LastError);

            if (!row.PingEnabled)
                item.ForeColor = SystemColors.GrayText;
            else if (row.PingFailures > 0 && row.Pings == 0)
                item.ForeColor = Color.Firebrick;
            else
                item.ForeColor = SystemColors.WindowText;

            _lstPings.Items.Add(item);
        }

        _lstPings.EndUpdate();
    }

    /// <summary>Fills the SSE keep-alive grid from the shared connection-health rows.</summary>
    private void PopulateKeepAliveGrid(IReadOnlyList<ConnectionHealthDisplayRow> rows)
    {
        _lstKeepAlives.BeginUpdate();
        _lstKeepAlives.Items.Clear();

        foreach (ConnectionHealthDisplayRow row in rows
            .OrderByDescending(r => r.LastKeepAliveUtc)
            .ThenBy(r => r.Model, StringComparer.OrdinalIgnoreCase))
        {
            ListViewItem item = new(row.Model);
            item.SubItems.Add(row.KeepAliveEnabled ? "Yes" : "No");
            item.SubItems.Add(row.KeepAlivesSent.ToString("N0"));
            item.SubItems.Add(FormatTimestamp(row.LastKeepAliveUtc));

            item.ForeColor = row.KeepAliveEnabled ? SystemColors.WindowText : SystemColors.GrayText;

            _lstKeepAlives.Items.Add(item);
        }

        _lstKeepAlives.EndUpdate();
    }

    private static string FormatTimestamp(DateTime utc) =>
        utc == default ? "—" : utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");

    /// <summary>
    /// Combines the snapshots recorded under a mapping's proxy name and upstream model name.
    /// The ping registers under whichever name <c>GetHeartbeatModelName</c> resolves while keep-alive
    /// frames are counted under the name the client requested, so the two can land on different keys;
    /// choosing one snapshot instead of merging would silently hide the other feature's activity.
    /// Returns null when neither name has reported anything yet.
    /// </summary>
    private static ConnectionHealthSnapshot? PickSnapshot(
        ConnectionHealthSnapshot? proxySnapshot,
        ConnectionHealthSnapshot? modelSnapshot)
    {
        if (proxySnapshot is null)
            return modelSnapshot;
        if (modelSnapshot is null)
            return proxySnapshot;

        // Same underlying entry reached through both names: merging would double every counter.
        if (string.Equals(proxySnapshot.Model, modelSnapshot.Model, StringComparison.OrdinalIgnoreCase))
            return proxySnapshot;

        return new ConnectionHealthSnapshot(
            proxySnapshot.Model,
            proxySnapshot.Attempts + modelSnapshot.Attempts,
            proxySnapshot.Count + modelSnapshot.Count,
            proxySnapshot.Failures + modelSnapshot.Failures,
            Later(proxySnapshot.LastAttemptUtc, modelSnapshot.LastAttemptUtc),
            Later(proxySnapshot.LastSentUtc, modelSnapshot.LastSentUtc),
            proxySnapshot.LastAttemptUtc >= modelSnapshot.LastAttemptUtc
                ? proxySnapshot.LastStatus
                : modelSnapshot.LastStatus,
            proxySnapshot.LastAttemptUtc >= modelSnapshot.LastAttemptUtc
                ? proxySnapshot.LastError
                : modelSnapshot.LastError);
    }

    /// <summary>Returns the later of two UTC timestamps, treating the default value as oldest.</summary>
    private static DateTime Later(DateTime a, DateTime b) => a > b ? a : b;

    /// <summary>
    /// Saves the heartbeat ping interval. The ping is enabled per model in the Model Mapping dialog,
    /// so only the cadence is configured here.
    /// </summary>
    private void BtnSaveHeartbeats_Click(object? sender, EventArgs e) =>
        RunOnceWhileDisabled(_btnSaveHeartbeats, () =>
        {
            if (!int.TryParse(_txtHeartbeatInterval.Text, out int heartbeatIntervalSeconds)
                || heartbeatIntervalSeconds < AppSettings.MinHeartbeatIntervalSeconds
                || heartbeatIntervalSeconds > AppSettings.MaxHeartbeatIntervalSeconds)
            {
                MessageBox.Show(
                    $"Heartbeat interval must be a number between {AppSettings.MinHeartbeatIntervalSeconds} "
                    + $"and {AppSettings.MaxHeartbeatIntervalSeconds} seconds.",
                    "Validation", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            _settings.HeartbeatIntervalSeconds = heartbeatIntervalSeconds;

                        // Auto-discovery settings live in the same group and are saved by the same button: they
                        // are the other half of "how often does the proxy poll the upstream".
                        if (!int.TryParse(_txtDiscoveryInterval.Text, out int discoveryInterval)
                            || discoveryInterval < AppSettings.MinModelAutoDiscoveryIntervalSeconds
                            || discoveryInterval > AppSettings.MaxModelAutoDiscoveryIntervalSeconds)
                        {
                            MessageBox.Show(
                                $"Auto-discovery scan interval must be a number between "
                                + $"{AppSettings.MinModelAutoDiscoveryIntervalSeconds} and "
                                + $"{AppSettings.MaxModelAutoDiscoveryIntervalSeconds} seconds.",
                                "Validation", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            return;
                        }

                        if (!int.TryParse(_txtDiscoveryOffline.Text, out int discoveryOffline)
                            || discoveryOffline < AppSettings.MinModelAutoDiscoveryOfflineMinutes
                            || discoveryOffline > AppSettings.MaxModelAutoDiscoveryOfflineMinutes)
                        {
                            MessageBox.Show(
                                $"The auto-discovery offline grace period must be a number between "
                                + $"{AppSettings.MinModelAutoDiscoveryOfflineMinutes} and "
                                + $"{AppSettings.MaxModelAutoDiscoveryOfflineMinutes} minutes.",
                                "Validation", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            return;
                        }

                        _settings.EnableModelAutoDiscovery = _chkEnableModelDiscovery.Checked;
                        _settings.ModelAutoDiscoveryIntervalSeconds = discoveryInterval;
                        _settings.ModelAutoDiscoveryOfflineMinutes = discoveryOffline;
                        _settings.Save();
                        // Persist to the database as well: the discovery settings live in runtime settings, so a
                        // save that only wrote settings.jsonc would be overwritten on the next load.
                        try
                        {
                            _database.SaveRuntimeSettings(_settings.CreateRuntimeSettings());
                        }
                        catch (Exception ex) when (ex is IOException or DbException)
                        {
                            Log.Warning(ex, "Could not persist runtime settings to the database; changes apply for this session only");
                        }

                        _handler.UpdateSettings(_settings);
                        RefreshHeartbeats();
                        UpdateModelDiscoveryStatus();

                        MessageBox.Show("Heartbeat and auto-discovery settings saved.", "Saved",
                            MessageBoxButtons.OK, MessageBoxIcon.Information);
                    });

                /// <summary>
                /// Runs one auto-discovery scan from the button, then refreshes the grid (the scan can disable
                /// mappings) and the status line.
                /// </summary>
                private async void BtnDiscoverModelsNow_Click(object? sender, EventArgs e)
                {
                    if (_modelDiscovery is null)
                        return;

                    _btnDiscoverModelsNow.Enabled = false;
                    _lblDiscoveryStatus.Text = "Scanning upstreams…";
                    try
                    {
                        ModelAutoDiscoveryResult result = await _modelDiscovery.RunOnceAsync();
                        SyncMappingsGridFromSettings();
                        UpdateModelDiscoveryStatus();
                        MessageBox.Show(
                            $"Scanned {result.Sources} upstream(s)."
                            + $"\n\nDisabled: {result.Disabled}"
                            + $"\nBack upstream (left off): {result.BackUpstream}"
                            + $"\nUnreachable: {result.FailedSources}"
                            + (result.Messages.Count > 0 ? "\n\n" + string.Join("\n", result.Messages) : string.Empty),
                            "Model discovery", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "Manual model discovery scan failed");
                        _lblDiscoveryStatus.Text = "Discovery failed: " + ex.Message;
                    }
                    finally
                    {
                        _btnDiscoverModelsNow.Enabled = true;
                    }
                }

                /// <summary>
                /// Renders the auto-discovery state on the Heartbeats tab: the master switch, the last scan, and
                /// what it did. Kept separate from the settings load so the periodic refresh can call it alone.
                /// </summary>
                private void UpdateModelDiscoveryStatus()
                {
                    _chkEnableModelDiscovery.Checked = _settings.EnableModelAutoDiscovery;

                    if (_modelDiscovery is null)
                    {
                        _lblDiscoveryStatus.Text = "Auto-discovery is not running in this host.";
                        _btnDiscoverModelsNow.Enabled = false;
                        return;
                    }

                    _btnDiscoverModelsNow.Enabled = true;
                    if (_modelDiscovery.LastScanUtc is not { } lastScan)
                    {
                        _lblDiscoveryStatus.Text = "Auto-discovery has not scanned yet.";
                        return;
                    }

                    ModelAutoDiscoveryResult result = _modelDiscovery.LastResult ?? ModelAutoDiscoveryResult.None;
                    _lblDiscoveryStatus.Text =
                        $"Last scan {lastScan.ToLocalTime():g}: {result.Disabled} disabled, "
                        + $"{result.BackUpstream} back upstream (left off), "
                        + $"{result.FailedSources} unreachable.";
                }

    /// <summary>
    /// Persists the SSE keep-alive interval from the Settings tab immediately when it changes.
    /// Invalid or out-of-range input is ignored and left in the box so a partially typed value is
    /// never persisted, matching the other Settings-tab text boxes.
    /// </summary>
    private void SaveKeepAliveSettings()
    {
        if (_loadingSettings)
            return;

        if (!int.TryParse(_txtKeepAliveInterval.Text, out int keepAliveIntervalSeconds)
            || keepAliveIntervalSeconds < AppSettings.MinSseKeepAliveIntervalSeconds
            || keepAliveIntervalSeconds > AppSettings.MaxSseKeepAliveIntervalSeconds)
        {
            _inputErrors.SetError(_txtKeepAliveInterval,
                $"Enter a whole number between {AppSettings.MinSseKeepAliveIntervalSeconds} and {AppSettings.MaxSseKeepAliveIntervalSeconds}.");
            return;
        }
        _inputErrors.SetError(_txtKeepAliveInterval, string.Empty);

        int previous = _settings.SseKeepAliveIntervalSeconds;
        _settings.SseKeepAliveIntervalSeconds = keepAliveIntervalSeconds;
        TryPersist("Keep-alive settings", PersistSettingsCore,
            () => _settings.SseKeepAliveIntervalSeconds = previous);
        RefreshHeartbeats();
    }

    private void BtnResetCounters_Click(object? sender, EventArgs e) =>
        RunOnceWhileDisabled(_btnResetCounters, () =>
        {
            _stats.ResetConnectionHealth();
            RefreshHeartbeats();
        });

    /// <summary>
    /// One model's connection-health state, covering both independent features. Ping fields describe
    /// the periodic upstream liveness check; keep-alive fields describe frames sent to hold a
    /// streaming chat session open.
    /// </summary>
    private readonly record struct ConnectionHealthDisplayRow(
        string Model,
        bool PingEnabled,
        bool KeepAliveEnabled,
        long Pings,
        long PingFailures,
        DateTime LastPingUtc,
        string LastStatus,
        string LastError,
        long KeepAlivesSent,
        DateTime LastKeepAliveUtc);

    private void CmbRefreshInterval_SelectedIndexChanged(object? sender, EventArgs e)
    {
        int intervalMs = _cmbRefreshInterval.SelectedIndex switch
        {
            0 => 1_000,
            1 => 2_000,
            2 => 5_000,
            3 => 10_000,
            4 => 30_000,
            _ => 2_000,
        };
        _refreshTimer.Interval = intervalMs;
    }

    // ── Settings ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Fills the Listen Address dropdown with "all interfaces" (0.0.0.0), "localhost", and
    /// every non-loopback IPv4/IPv6 address currently assigned to the machine, then selects
    /// the value that matches the current setting (or adds it as a custom entry if it's an
    /// address the dropdown doesn't otherwise enumerate, e.g. a specific NIC IP that changed).
    /// </summary>
    private void PopulateListenAddressOptions() =>
        PopulateListenAddressOptions(_cmbListenAddress, _settings.ListenAddress);

    /// <summary>
    /// Fills a listen-address dropdown with "all interfaces" (0.0.0.0), "localhost", and every
    /// non-loopback IPv4/IPv6 address currently assigned to the machine, then selects the given
    /// current value (adding it as a custom entry when not otherwise enumerated, e.g. a specific
    /// NIC IP that changed).
    /// </summary>
    private static void PopulateListenAddressOptions(ComboBox combo, string currentValue)
    {
        combo.Items.Clear();
        combo.Items.Add("0.0.0.0");
        combo.Items.Add("localhost");

        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;

                foreach (UnicastIPAddressInformation addr in nic.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
                        continue;
                    if (IPAddress.IsLoopback(addr.Address))
                        continue;
                    if (addr.Address.IsIPv6LinkLocal)
                        continue;

                    string ip = addr.Address.ToString();
                    if (!combo.Items.Contains(ip))
                        combo.Items.Add(ip);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to enumerate local network interfaces for the Listen Address dropdown");
        }

        string current = string.IsNullOrWhiteSpace(currentValue) ? "localhost" : currentValue.Trim();
        if (!combo.Items.Contains(current))
            combo.Items.Add(current);

        combo.Text = current;
    }

    private void LoadSettingsToForm()
    {
        _loadingSettings = true;
        try
        {
        _txtListenPort.Text = _settings.ListenPort.ToString();
        PopulateListenAddressOptions();
        _txtMaxLogs.Text = _settings.MaxLogEntries.ToString();
        _txtCompactionFallback.Text = _settings.CompactionFallbackContextTokens.ToString();
        PopulateCopilotCompactionModels();
        PopulateCompactionInstructionSets();
        _txtCompactionTarget.Text = _settings.CompactionTargetTokens > 0
            ? _settings.CompactionTargetTokens.ToString()
            : string.Empty;
        _txtMaxConcurrentCompactions.Text = _settings.MaxConcurrentCompactions.ToString();
        _chkCopilotCompactionRouting.Checked = _settings.EnableCopilotCompactionRouting;
        _chkAutoStart.Checked = _settings.AutoStartProxy;
        _chkStartWithDashboard.Checked = _settings.StartWithDashboardOpen;
        _chkRunAsAdmin.Checked = _settings.RunAsAdministrator;
        _chkAllowMultipleInstances.Checked = _settings.AllowMultipleInstances;
        _chkCollectDetails.Checked = _settings.CollectRequestDetails;
        _chkCollectResponseDetails.Checked = _settings.CollectResponseDetails;
        _chkSysLogHideHeartbeats.Checked = _settings.HideHeartbeatLogs;
        _chkDebugMode.Checked = _settings.DebugMode;
        _chkIrTranslation.Checked = _settings.UseIrTranslation;
        _chkIncludeUsage.Checked = _settings.EnableIncludeUsage;
        _txtTeamCityVersion.Text = _settings.TeamCityVersion ?? string.Empty;
        _txtOctopusVersion.Text = _settings.OctopusVersion ?? string.Empty;
        HashSet<NonProxiedCategory> capture = _settings.CollectNonProxiedCategories;
        _chkCollectLocalStubs.Checked = capture.Contains(NonProxiedCategory.LocalStubs);
        _chkCollectRejectedRequests.Checked = capture.Contains(NonProxiedCategory.RejectedRequests);
        _chkCollectHealthProbes.Checked = capture.Contains(NonProxiedCategory.HealthProbes);
        _chkCollectVersionExplorer.Checked = capture.Contains(NonProxiedCategory.VersionAndExplorer);
        _chkCollectCorsPreflight.Checked = capture.Contains(NonProxiedCategory.CorsPreflight);
        _chkPerformanceSampling.Checked = _settings.EnablePerformanceSampling;
        _chkApiExplorer.Checked = _settings.EnableApiExplorer;
        _chkSseKeepAlive.Checked = _settings.EnableSseKeepAlive;
        _txtKeepAliveInterval.Text = _settings.SseKeepAliveIntervalSeconds.ToString();
        _txtHeartbeatInterval.Text = _settings.HeartbeatIntervalSeconds.ToString();
                _txtDiscoveryInterval.Text = _settings.ModelAutoDiscoveryIntervalSeconds.ToString();
                _txtDiscoveryOffline.Text = _settings.ModelAutoDiscoveryOfflineMinutes.ToString();
                UpdateModelDiscoveryStatus();

        // Web dashboard settings (explicit Save button; application restart to apply).
        WebDashboardSettings webDashboard = _settings.WebDashboard;
        _chkWebDashboardEnabled.Checked = webDashboard.Enabled;
        _chkWebDashboardRequireLogin.Checked = webDashboard.RequireLogin;
        _txtWebDashboardPort.Text = webDashboard.Port.ToString();
        _txtWebDashboardAddress.Text = webDashboard.ListenAddress;
        _cmbWebDashboardScheme.SelectedIndex = string.Equals(webDashboard.Scheme, "Https", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        LoadWebDashboardCertificateCredentials(webDashboard.CertificateCredentialName);
        UpdateWebDashboardUrlLabel();

        _dgvMappings.Rows.Clear();
        foreach (ModelMapping mapping in _settings.ModelMappings)
        {
            // Carry the full per-row advanced configuration on the row Tag — these fields are
            // edited in the modal Configure dialog. Clone so no property is dropped when the
            // grid is rebuilt (e.g. after instruction-set edits).
            AddMappingRow(mapping.Clone());
        }

        // Load instructions list
        RefreshInstructionsList();

        // Logging settings
        _txtLogDir.Text = _settings.Logging.LogDirectory;
        int levelIndex = _cmbMinLevel.FindStringExact(_settings.Logging.MinimumLevel);
        _cmbMinLevel.SelectedIndex = levelIndex >= 0 ? levelIndex : 2; // default Information
        int heartbeatLevelIndex = _cmbHeartbeatLevel.FindStringExact(_settings.Logging.HeartbeatMinimumLevel);
        _cmbHeartbeatLevel.SelectedIndex = heartbeatLevelIndex >= 0 ? heartbeatLevelIndex : 1; // default Debug
        _txtAppLogSize.Text = _settings.Logging.AppLogFileSizeLimitMb.ToString();
        _txtAppLogRetain.Text = _settings.Logging.AppLogRetainedFileCount.ToString();
        _txtReqLogSize.Text = _settings.Logging.RequestLogFileSizeLimitMb.ToString();
        _txtRequestDbPath.Text = _settings.Logging.GetApplicationDatabasePath();
        _txtLogRetention.Text = _settings.Logging.LogRetentionHours.ToString();

        UpdateApiExplorerUrlLabel();
        }
        finally
        {
            _loadingSettings = false;
        }
    }

    /// <summary>
    /// Adds a mapping to the grid. Display columns show only summary values; the full
    /// per-model configuration is carried on the row Tag and edited via the Configure dialog.
    /// </summary>
    private int AddMappingRow(ModelMapping mapping)
    {
        int idx = _dgvMappings.Rows.Add(
            mapping.IsEnabled ? "Yes" : "No",
            mapping.ProxyName,
            mapping.ModelName,
            mapping.InstructionSetName ?? string.Empty,
            mapping.ReasoningEffort ?? string.Empty,
            // "Off" is discovery's own disable, which the operator can distinguish from a model they
            // switched off themselves — the ToolTip carries the reason.
            FormatMappingAutoCell(mapping));

        _dgvMappings.Rows[idx].Tag = mapping;
        return idx;
    }

    /// <summary>
    /// Display text for the Auto column: "Yes" while discovery watches the model, "Off" when
    /// discovery itself disabled it, and blank when the operator manages the model.
    /// </summary>
    private static string FormatMappingAutoCell(ModelMapping mapping) =>
        mapping.AutoManaged ? (mapping.AutoDisabledUtc is null ? "Yes" : "Off") : string.Empty;

    /// <summary>Placeholder shown in the Global Copilot Compaction Model dropdown for "no target".</summary>
    private const string NoCopilotCompactionModelLabel = "(None)";

    /// <summary>Instruction-set submenu entry that clears a mapping's instruction set.</summary>
    private const string NoInstructionSetLabel = "(None)";

    /// <summary>
    /// Fills the Global Copilot Compaction Model dropdown with "(None)" plus every configured
    /// mapping's proxy name, then selects the stored selection. Names are addressed by proxy name,
    /// the same convention the mapping dialog uses for its compaction target.
    /// </summary>
    private void PopulateCopilotCompactionModels()
    {
        string? current = _settings.CopilotCompactionModelName;

        _cmbCopilotCompactionModel.Items.Clear();
        _cmbCopilotCompactionModel.Items.Add(NoCopilotCompactionModelLabel);
        foreach (ModelMapping mapping in _settings.ModelMappings)
        {
            if (mapping.IsEnabled && !string.IsNullOrWhiteSpace(mapping.ProxyName))
                _cmbCopilotCompactionModel.Items.Add(mapping.ProxyName);
        }

        // A stored name whose mapping no longer exists still appears so the selection is visible
        // rather than silently collapsing to "(None)".
        if (!string.IsNullOrWhiteSpace(current) && !_cmbCopilotCompactionModel.Items.Contains(current))
            _cmbCopilotCompactionModel.Items.Add(current);

        string target = string.IsNullOrWhiteSpace(current) ? NoCopilotCompactionModelLabel : current;
        int idx = _cmbCopilotCompactionModel.FindStringExact(target);
        _cmbCopilotCompactionModel.SelectedIndex = idx >= 0 ? idx : 0;
    }

    /// <summary>
    /// The Global Copilot Compaction Model dropdown value as a proxy name, or null when "(None)".
    /// </summary>
    private string? CopilotCompactionModelName
    {
        get
        {
            string? value = _cmbCopilotCompactionModel.SelectedItem?.ToString();
            return string.Equals(value, NoCopilotCompactionModelLabel, StringComparison.OrdinalIgnoreCase)
                ? null
                : value;
        }
    }

    /// <summary>Placeholder shown in the Compaction Instructions dropdown for "use the built-in prompt".</summary>
    private const string NoCompactionInstructionSetLabel = "(Built-in default)";

    /// <summary>
    /// Fills the Compaction Instructions dropdown with the built-in default plus every configured
    /// instruction set, then selects the stored choice.
    /// </summary>
    /// <remarks>
    /// The default option is deliberately labelled rather than blank: an empty dropdown would be
    /// indistinguishable from "the feature is not wired up", and the built-in prompt is a real,
    /// working choice, not an absence of one.
    /// </remarks>
    private void PopulateCompactionInstructionSets()
    {
        string? current = _settings.CompactionInstructionSetName;

        _cmbCompactionInstructionSet.Items.Clear();
        _cmbCompactionInstructionSet.Items.Add(NoCompactionInstructionSetLabel);
        foreach (InstructionSet instructionSet in _settings.InstructionSets.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(instructionSet.Name))
                _cmbCompactionInstructionSet.Items.Add(instructionSet.Name);
        }

        // A stored name whose set no longer exists still appears, so a deleted-then-renamed set is
        // visible rather than silently collapsing to the built-in default.
        if (!string.IsNullOrWhiteSpace(current) && !_cmbCompactionInstructionSet.Items.Contains(current))
            _cmbCompactionInstructionSet.Items.Add(current);

        string target = string.IsNullOrWhiteSpace(current) ? NoCompactionInstructionSetLabel : current;
        int idx = _cmbCompactionInstructionSet.FindStringExact(target);
        _cmbCompactionInstructionSet.SelectedIndex = idx >= 0 ? idx : 0;
    }

    /// <summary>
    /// The Compaction Instructions dropdown value as an instruction-set name, or null when the
    /// built-in default is selected.
    /// </summary>
    private string? CompactionInstructionSetName
    {
        get
        {
            string? value = _cmbCompactionInstructionSet.SelectedItem?.ToString();
            return string.Equals(value, NoCompactionInstructionSetLabel, StringComparison.OrdinalIgnoreCase)
                ? null
                : value;
        }
    }

    /// <summary>
    /// Saves the Listener group (port/address). These settings need an explicit save because a
    /// proxy restart is required for them to take effect; everything else on the Settings tab
    /// persists immediately when changed.
    /// </summary>
    private void BtnSaveListener_Click(object? sender, EventArgs e) =>
        RunOnceWhileDisabled(_btnSaveListener, () =>
        {
            if (!int.TryParse(_txtListenPort.Text, out int port) || port < 1 || port > 65535)
            {
                MessageBox.Show("Listen port must be a number between 1 and 65535.", "Validation",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            int previousPort = _settings.ListenPort;
            string previousAddress = _settings.ListenAddress;
            _settings.ListenPort = port;
            _settings.ListenAddress = string.IsNullOrWhiteSpace(_cmbListenAddress.Text) ? "localhost" : _cmbListenAddress.Text.Trim();

            if (!TryPersist("Listener settings", PersistSettingsCore, () =>
            {
                _settings.ListenPort = previousPort;
                _settings.ListenAddress = previousAddress;
            }))
                return;

            MessageBox.Show("Listener settings saved. Restart the proxy for the changes to take effect.",
                "Saved", MessageBoxButtons.OK, MessageBoxIcon.Information);

            RefreshStatus();
            UpdateApiExplorerUrlLabel();
        });

    private void BtnSaveWebDashboard_Click(object? sender, EventArgs e) =>
        RunOnceWhileDisabled(_btnSaveWebDashboard, () =>
        {
            if (!int.TryParse(_txtWebDashboardPort.Text, out int port) || port < 0 || port > 65535)
            {
                MessageBox.Show("Dashboard port must be a number between 0 and 65535 (0 = proxy port + 1).", "Validation", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            string address = _txtWebDashboardAddress.Text.Trim();
            if (address.Length == 0)
            {
                MessageBox.Show("Dashboard listen address is required (use localhost for loopback-only).", "Validation", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            bool https = _cmbWebDashboardScheme.SelectedIndex == 1;
            string certCredential = _cmbWebDashboardCertCredential.SelectedItem as string ?? string.Empty;
            if (https && certCredential.Length == 0)
            {
                MessageBox.Show("HTTPS requires a certificate credential. Add the PFX or PEM certificate to the Credentials tab, then select it here. Use Http when TLS is terminated at a load balancer.",
                    "Validation", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            WebDashboardSettings webDashboard = _settings.WebDashboard;
            bool prevEnabled = webDashboard.Enabled;
            int prevPort = webDashboard.Port;
            string prevAddress = webDashboard.ListenAddress;
            bool prevRequireLogin = webDashboard.RequireLogin;
            string prevScheme = webDashboard.Scheme;
            string? prevCertCredential = webDashboard.CertificateCredentialName;

            webDashboard.Enabled = _chkWebDashboardEnabled.Checked;
            webDashboard.Port = port;
            webDashboard.ListenAddress = address;
            webDashboard.RequireLogin = _chkWebDashboardRequireLogin.Checked;
            webDashboard.Scheme = https ? "Https" : "Http";
            webDashboard.CertificateCredentialName = certCredential.Length == 0 ? null : certCredential;

            if (!TryPersist("Web dashboard settings", PersistSettingsCore, () =>
            {
                webDashboard.Enabled = prevEnabled;
                webDashboard.Port = prevPort;
                webDashboard.ListenAddress = prevAddress;
                webDashboard.RequireLogin = prevRequireLogin;
                webDashboard.Scheme = prevScheme;
                webDashboard.CertificateCredentialName = prevCertCredential;
            }))
                return;

            MessageBox.Show("Web dashboard settings saved. Restart the application for the changes to take effect.",
                "Saved", MessageBoxButtons.OK, MessageBoxIcon.Information);
            UpdateWebDashboardUrlLabel();
        });

    private void UpdateWebDashboardUrlLabel()
    {
        if (!_chkWebDashboardEnabled.Checked)
        {
            _lblWebDashboardUrl.Text = "Web dashboard is disabled.";
            return;
        }

        int port = int.TryParse(_txtWebDashboardPort.Text, out int parsed) && parsed > 0
            ? parsed
            : _settings.ListenPort + 1;
        string address = _txtWebDashboardAddress.Text.Trim();
        // Wildcard binds are not browsable addresses; show loopback like the tray log does.
        string host = NetworkingHelpers.ResolveBrowsableHost(address);
        string scheme = _cmbWebDashboardScheme.SelectedIndex == 1 ? "https" : "http";
        _lblWebDashboardUrl.Text = $"Configured URL: {scheme}://{host}:{port}";
    }

    /// <summary>
    /// Fills the HTTPS certificate picker with the stored credential names. The first entry is the
    /// empty "no certificate" option so the selection can be cleared or left blank for Http.
    /// </summary>
    private void LoadWebDashboardCertificateCredentials(string? selected)
    {
        _cmbWebDashboardCertCredential.BeginUpdate();
        try
        {
            _cmbWebDashboardCertCredential.Items.Clear();
            _cmbWebDashboardCertCredential.Items.Add(string.Empty);

            List<string> names;
            lock (_settings.CredentialsSyncRoot)
            {
                names = [.. _settings.Credentials
                    .Select(c => c.Name)
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)];
            }

            foreach (string name in names)
                _cmbWebDashboardCertCredential.Items.Add(name);

            int index = string.IsNullOrWhiteSpace(selected)
                ? 0
                : _cmbWebDashboardCertCredential.Items.IndexOf(selected);
            _cmbWebDashboardCertCredential.SelectedIndex = index < 0 ? 0 : index;
        }
        finally
        {
            _cmbWebDashboardCertCredential.EndUpdate();
        }
    }

    private bool SaveProxyApiKeyRequirement(bool requireApiKey)
    {
        bool previous = _settings.ProxySecurity.RequireApiKey;
        _settings.ProxySecurity.RequireApiKey = requireApiKey;
        return TryPersist("Proxy access security", PersistSettingsCore,
            () => _settings.ProxySecurity.RequireApiKey = previous);
    }

    /// <summary>
    /// Persists the immediately-saved general Settings tab options (everything except the
    /// listener group, model mappings, and logging group, which are saved separately).
    /// </summary>
    private void SaveGeneralSettings()
    {
        if (_loadingSettings)
            return;

        if (!int.TryParse(_txtMaxLogs.Text, out int maxLogs) || maxLogs < 1)
        {
            _inputErrors.SetError(_txtMaxLogs, "Enter a whole number of at least 1.");
            return;
        }
        _inputErrors.SetError(_txtMaxLogs, string.Empty);

        if (!int.TryParse(_txtCompactionFallback.Text, out int compactionFallback) || compactionFallback < 1)
        {
            _inputErrors.SetError(_txtCompactionFallback, "Enter a whole number of at least 1.");
            return;
        }
        _inputErrors.SetError(_txtCompactionFallback, string.Empty);

        // 0 is meaningful here (no ceiling), so only a value outside the accepted range is rejected.
        // An empty or non-numeric box means "leave it alone", not "zero it out".
        int compactionTargetTokens = _settings.CompactionTargetTokens;
        if (!string.IsNullOrWhiteSpace(_txtCompactionTarget.Text))
        {
            if (!int.TryParse(_txtCompactionTarget.Text, out compactionTargetTokens)
                || compactionTargetTokens < AppSettings.MinCompactionTargetTokens
                || compactionTargetTokens > AppSettings.MaxCompactionTargetTokens)
            {
                _inputErrors.SetError(_txtCompactionTarget,
                    $"Enter a whole number between {AppSettings.MinCompactionTargetTokens} and {AppSettings.MaxCompactionTargetTokens}.");
                return;
            }
        }
        _inputErrors.SetError(_txtCompactionTarget, string.Empty);

        // Same convention: an empty box leaves the current value alone rather than forcing a default.
        int maxConcurrentCompactions = _settings.MaxConcurrentCompactions;
        if (!string.IsNullOrWhiteSpace(_txtMaxConcurrentCompactions.Text))
        {
            if (!int.TryParse(_txtMaxConcurrentCompactions.Text, out maxConcurrentCompactions)
                || maxConcurrentCompactions < AppSettings.MinMaxConcurrentCompactions
                || maxConcurrentCompactions > AppSettings.MaxMaxConcurrentCompactions)
            {
                _inputErrors.SetError(_txtMaxConcurrentCompactions,
                    $"Enter a whole number between {AppSettings.MinMaxConcurrentCompactions} and {AppSettings.MaxMaxConcurrentCompactions}.");
                return;
            }
        }
        _inputErrors.SetError(_txtMaxConcurrentCompactions, string.Empty);

        _settings.MaxLogEntries = maxLogs;
        _settings.CompactionFallbackContextTokens = compactionFallback;
        _settings.CopilotCompactionModelName = CopilotCompactionModelName;
        _settings.EnableCopilotCompactionRouting = _chkCopilotCompactionRouting.Checked;
        _settings.CompactionInstructionSetName = CompactionInstructionSetName;
        _settings.CompactionTargetTokens = compactionTargetTokens;
        _settings.MaxConcurrentCompactions = maxConcurrentCompactions;
        _settings.AutoStartProxy = _chkAutoStart.Checked;
        _settings.StartWithDashboardOpen = _chkStartWithDashboard.Checked;
        _settings.RunAsAdministrator = _chkRunAsAdmin.Checked;
        _settings.AllowMultipleInstances = _chkAllowMultipleInstances.Checked;
        _settings.CollectRequestDetails = _chkCollectDetails.Checked;
        _settings.CollectResponseDetails = _chkCollectResponseDetails.Checked;
        _settings.HideHeartbeatLogs = _chkSysLogHideHeartbeats.Checked;
        _settings.DebugMode = _chkDebugMode.Checked;
        _settings.UseIrTranslation = _chkIrTranslation.Checked;
        _settings.EnableIncludeUsage = _chkIncludeUsage.Checked;
        // Free text with no validation: blank or whitespace clears the label, which is stored as null.
        _settings.TeamCityVersion = string.IsNullOrWhiteSpace(_txtTeamCityVersion.Text)
            ? null
            : _txtTeamCityVersion.Text.Trim();
        _settings.OctopusVersion = string.IsNullOrWhiteSpace(_txtOctopusVersion.Text)
            ? null
            : _txtOctopusVersion.Text.Trim();
        // One toggle per category. Rejected requests are deliberately affected by their own toggle
        // rather than forced on, so the user can silence them if they want a quiet log.
        HashSet<NonProxiedCategory> capture = [];
        if (_chkCollectLocalStubs.Checked) capture.Add(NonProxiedCategory.LocalStubs);
        if (_chkCollectRejectedRequests.Checked) capture.Add(NonProxiedCategory.RejectedRequests);
        if (_chkCollectHealthProbes.Checked) capture.Add(NonProxiedCategory.HealthProbes);
        if (_chkCollectVersionExplorer.Checked) capture.Add(NonProxiedCategory.VersionAndExplorer);
        if (_chkCollectCorsPreflight.Checked) capture.Add(NonProxiedCategory.CorsPreflight);
        _settings.CollectNonProxiedCategories = capture;
        _settings.EnablePerformanceSampling = _chkPerformanceSampling.Checked;
        _settings.EnableApiExplorer = _chkApiExplorer.Checked;
        _settings.EnableSseKeepAlive = _chkSseKeepAlive.Checked;

        _stats.UpdateMaxEntries(maxLogs);
        _mcpStats.UpdateMaxEntries(maxLogs);
        _nonProxiedStats.UpdateMaxEntries(maxLogs);
        _webStats.UpdateMaxEntries(maxLogs);
        // Re-clamp the body-retention window against the new maximum for every log source.
        _stats.UpdateMaxEntriesWithBodies(_settings.Logging.MaxLogEntriesWithBodies);
        _mcpStats.UpdateMaxEntriesWithBodies(_settings.Logging.MaxLogEntriesWithBodies);
        _nonProxiedStats.UpdateMaxEntriesWithBodies(_settings.Logging.MaxLogEntriesWithBodies);
        _webStats.UpdateMaxEntriesWithBodies(_settings.Logging.MaxLogEntriesWithBodies);
        _perfService.SetEnabled(_settings.EnablePerformanceSampling);

        TryPersist("Settings", PersistSettingsCore);
    }

    /// <summary>
    /// Persists the logging group values immediately when they change. Invalid or incomplete
    /// input is ignored (the control also keeps focus after a failed validation) so a partially
    /// typed value is never persisted.
    /// </summary>
    private void SaveLoggingSettings()
    {
        if (_loadingSettings)
            return;

        if (string.IsNullOrWhiteSpace(_txtLogDir.Text))
        {
            _inputErrors.SetError(_txtLogDir, "A log directory is required.");
            return;
        }
        _inputErrors.SetError(_txtLogDir, string.Empty);

        string requestDbPath = _txtRequestDbPath.Text.Trim();
        if (string.IsNullOrWhiteSpace(requestDbPath)
            || string.IsNullOrWhiteSpace(Path.GetDirectoryName(requestDbPath)))
        {
            _inputErrors.SetError(_txtRequestDbPath, "Enter a full database file path including a directory.");
            return;
        }
        _inputErrors.SetError(_txtRequestDbPath, string.Empty);

        if (!int.TryParse(_txtAppLogSize.Text, out int appLogSize) || appLogSize < 1)
        {
            _inputErrors.SetError(_txtAppLogSize, "Enter a whole number of at least 1.");
            return;
        }
        _inputErrors.SetError(_txtAppLogSize, string.Empty);

        if (!int.TryParse(_txtAppLogRetain.Text, out int appLogRetain) || appLogRetain < 1)
        {
            _inputErrors.SetError(_txtAppLogRetain, "Enter a whole number of at least 1.");
            return;
        }
        _inputErrors.SetError(_txtAppLogRetain, string.Empty);

        if (!int.TryParse(_txtReqLogSize.Text, out int reqLogSize) || reqLogSize < 1)
        {
            _inputErrors.SetError(_txtReqLogSize, "Enter a whole number of at least 1.");
            return;
        }
        _inputErrors.SetError(_txtReqLogSize, string.Empty);

        if (!int.TryParse(_txtLogRetention.Text, out int logRetentionHours) || logRetentionHours < 0)
        {
            _inputErrors.SetError(_txtLogRetention, "Enter a whole number of 0 or more.");
            return;
        }
        _inputErrors.SetError(_txtLogRetention, string.Empty);

        _settings.Logging.LogDirectory = _txtLogDir.Text.Trim();
        _settings.Logging.MinimumLevel = _cmbMinLevel.SelectedItem?.ToString() ?? "Information";
        _settings.Logging.HeartbeatMinimumLevel = _cmbHeartbeatLevel.SelectedItem?.ToString() ?? "Debug";
        _settings.Logging.AppLogFileSizeLimitMb = appLogSize;
        _settings.Logging.AppLogRetainedFileCount = appLogRetain;
        _settings.Logging.RequestLogFileSizeLimitMb = reqLogSize;
        _settings.Logging.ApplicationDatabasePath = requestDbPath;
        _settings.Logging.LogRetentionHours = logRetentionHours;

        _stats.UpdateRetentionHours(logRetentionHours);
        _mcpStats.UpdateRetentionHours(logRetentionHours);
        _nonProxiedStats.UpdateRetentionHours(logRetentionHours);
        _webStats.UpdateRetentionHours(logRetentionHours);

        // Re-apply logging config immediately so the new level/size/dir is active.
        AppLogger.Initialize(_settings.Logging);

        TryPersist("Logging settings", PersistSettingsCore);
    }

    /// <summary>
    /// Runs a persistence action with the multi-instance failure policy: catch I/O failures
    /// (another instance may hold the database or settings file), log a warning, inform the user
    /// non-fatally, and run <paramref name="revert"/> so in-memory state matches what is on disk.
    /// Returns true when the save completed.
    /// </summary>
    private bool TryPersist(string what, Func<bool> persist, Action? revert = null)
    {
        bool saved;
        try
        {
            saved = persist();
        }
        catch (Exception ex)
        {
            saved = false;
            Log.Warning(ex, "Could not persist {What}; another instance may hold the file", what);
            MessageBox.Show(
                $"{what} could not be saved.\n\n{ex.Message}\n\n" +
                "Another instance may be holding the file. The change was not applied to disk.",
                "Save Failed", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        if (!saved)
            revert?.Invoke();

        return saved;
    }

    /// <summary>
    /// Writes the current in-memory settings, credentials, mappings, and instruction sets to
    /// their stores. Shared by the immediate-save paths and the listener save button.
    /// </summary>
    private bool PersistSettingsCore()
    {
        // Encrypt credential secrets for persistence while keeping plaintext in memory for the
        // running proxy. Model mappings only reference credentials by name and carry no secrets.
        if (!TryEncryptCredentialsForSave(out List<StoredCredential> persistedCredentials))
            return false;

        _database.SaveModelMappings(_settings.ModelMappings);
        _database.SaveCredentials(persistedCredentials);
        _database.SaveInstructionSets(_settings.InstructionSets);
        _database.SaveRuntimeSettings(_settings.CreateRuntimeSettings());
        _settings.Save();
        _handler.UpdateSettings(_settings);
        return true;
    }

    /// <summary>
    /// Calls <see cref="PersistSettingsCore"/>, logs and shows a message box on failure, and
    /// runs <paramref name="revert"/> when the save does not complete (passphrase cancelled,
    /// database error, etc.). Returns true when the settings were persisted.
    /// </summary>
    /// <param name="credentialName">Name used in the error log message.</param>
    /// <param name="revert">Action that restores the in-memory credential state to what it was before the save attempt.</param>
    /// <param name="action">Describes what was being attempted, for the log message (e.g. "new", "edited").</param>
    private bool TryPersistCredentialChange(string credentialName, Action revert, string action)
    {
        bool saved;
        try
        {
            saved = PersistSettingsCore();
        }
        catch (Exception ex)
        {
            saved = false;
            Log.Error(ex, "Failed to persist {Action} credential '{CredentialName}'", action, credentialName);
            MessageBox.Show(
                $"The credential could not be saved to the database.\n\n{ex.Message}",
                "Save Failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        if (!saved)
            revert();

        return saved;
    }

    /// <summary>
    /// Rebuilds the mappings grid from <see cref="AppSettings.ModelMappings"/> when the two have
    /// diverged. The web dashboard edits that list in place, while
    /// <see cref="CommitMappingsFromGrid"/> rebuilds it from the grid rows — so without this
    /// re-sync the next Windows-GUI mapping edit would silently drop every dashboard-added model.
    /// </summary>
    private void SyncMappingsGridFromSettings()
    {
        if (_loadingSettings || _dgvMappings.IsDisposed)
            return;

        List<ModelMapping> mappings = _settings.ModelMappings;
        if (string.Equals(GridMappingSignature(), MappingSignature(mappings), StringComparison.Ordinal))
            return;

        // Keep the selected mapping selected across the rebuild.
        int? selectedId = _dgvMappings.SelectedRows.Count > 0
            ? (_dgvMappings.SelectedRows[0].Tag as ModelMapping)?.Id
            : null;

        _loadingSettings = true;
        try
        {
            _dgvMappings.Rows.Clear();
            foreach (ModelMapping mapping in mappings)
            {
                int row = AddMappingRow(mapping.Clone());
                if (selectedId is not null && mapping.Id == selectedId.Value)
                    _dgvMappings.Rows[row].Selected = true;
            }
        }
        finally
        {
            _loadingSettings = false;
        }

        RefreshMappingInstructionCells();
    }

    /// <summary>Identity and editable names of the rows currently in the mappings grid.</summary>
    private string GridMappingSignature() =>
        string.Join('\u001f', _dgvMappings.Rows.Cast<DataGridViewRow>()
            .Where(row => row.Tag is ModelMapping)
            .Select(row => (row.Tag as ModelMapping)!.Id + "\u001e" +
                (row.Cells[_colProxyName.Name].Value?.ToString() ?? string.Empty) + "\u001e" +
                (row.Cells[_colModelName.Name].Value?.ToString() ?? string.Empty)));

    /// <summary>Identity and editable names of the committed mappings, in list order.</summary>
    private static string MappingSignature(IEnumerable<ModelMapping> mappings) =>
        string.Join('\u001f', mappings.Select(m =>
            m.Id + "\u001e" + (m.ProxyName ?? string.Empty) + "\u001e" + (m.ModelName ?? string.Empty)));

    /// <summary>
    /// Rebuilds <see cref="AppSettings.ModelMappings"/> from the mappings grid and persists the
    /// change immediately. Called whenever a mapping row is added, removed, duplicated, or
    /// edited. Shows a warning and leaves the previous mappings in place when the grid is invalid.
    /// </summary>
    private void CommitMappingsFromGrid()
    {
        if (_loadingSettings)
            return;

        List<ModelMapping> previous = _settings.ModelMappings;

        if (!TryCommitMappings(out string? error))
        {
            MessageBox.Show(error, "Model Mappings", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        // On a failed save, restore the previous mappings so memory and disk do not diverge
        // (the grid keeps the user's edits, but the warning makes clear they were not applied).
        TryPersist("Model mappings", PersistSettingsCore, () =>
        {
            _settings.ModelMappings = previous;
            _settings.RefreshCompactionTargetNames();
            PopulateCopilotCompactionModels();
        });
    }

    /// <summary>
    /// Validates the mappings grid and, when valid, rebuilds
    /// <see cref="AppSettings.ModelMappings"/> from the rows. Returns false with an error message
    /// when a proxy name is duplicated or a mapping lacks a valid upstream URL.
    /// </summary>
    private bool TryCommitMappings(out string? error)
    {
        error = null;
        List<ModelMapping> committed = [];
        HashSet<string> seenProxyNames = new(StringComparer.OrdinalIgnoreCase);

        foreach (DataGridViewRow row in _dgvMappings.Rows)
        {
            string? proxyName  = row.Cells[_colProxyName.Name].Value?.ToString();
            string? modelName  = row.Cells[_colModelName.Name].Value?.ToString();

            // Advanced per-model settings (including the upstream URL and type) live on the
            // row Tag and are edited via the Configure dialog.
            ModelMapping? advanced = row.Tag as ModelMapping;

            if (string.IsNullOrWhiteSpace(proxyName) || string.IsNullOrWhiteSpace(modelName))
                continue;

            string trimmedProxy = proxyName.Trim();

            if (!seenProxyNames.Add(trimmedProxy))
            {
                error = $"Duplicate proxy model name '{trimmedProxy}'. Proxy names must be unique.";
                return false;
            }

            // Validate upstream URL is required (carried on the row Tag; the grid no longer
            // displays the URL column).
            string upstreamUrl = advanced?.UpstreamUrl ?? string.Empty;
            if (string.IsNullOrWhiteSpace(upstreamUrl) ||
                !Uri.TryCreate(upstreamUrl, UriKind.Absolute, out _))
            {
                error = $"Model mapping '{trimmedProxy}' requires a valid upstream URL.";
                return false;
            }

            // Clone the advanced configuration carried on the row Tag so every per-model
            // property survives the commit; only the grid-editable fields are overridden.
            ModelMapping committedMapping = advanced?.Clone() ?? new ModelMapping();
            committedMapping.ProxyName = trimmedProxy;
            committedMapping.ModelName = modelName.Trim();

            committed.Add(committedMapping);
        }

        _settings.ModelMappings = committed;

        // Renaming a model leaves the compaction targets that point at it referring to the old
        // name, which would silently disable their redirect. Re-point those references at the
        // renamed model, which the still-stable ID identifies.
        _settings.RefreshCompactionTargetNames();

        // The global Copilot compaction dropdown is populated from the committed names, so a rename,
        // add, remove, or enable change has to rebuild it or it would offer a stale name.
        PopulateCopilotCompactionModels();
        return true;
    }

    /// <summary>
    /// Ensures a session passphrase is available, prompting the user when necessary. The passphrase
    /// is persisted to settings only when the user opts in via the "remember" checkbox; otherwise
    /// any previously stored value is cleared. Returns false when the user cancels the prompt.
    /// </summary>
    private bool EnsurePassphrase()
    {
        if (!string.IsNullOrEmpty(_settings.RuntimePassphrase))
            return true;

        if (!PassphraseDialog.Prompt(
                this,
                "One or more secrets need to be encrypted.\nEnter a passphrase to encrypt them before saving.",
                out string passphrase,
                out bool remember))
        {
            return false;
        }

        // Mirror Program.ResolvePassphrase exactly: the encryption key is the SHA-256 hash of
        // the raw passphrase, and only the hashed form is ever persisted. Storing the raw
        // passphrase here would mix encryption keys across sessions and lose stored secrets.
        string hashed = SecretProtector.HashPassphrase(passphrase);
        _settings.RuntimePassphrase = SecretProtector.StripHashPrefix(hashed);

        // Persist the passphrase only when the user opted in; otherwise clear any stored value.
        _settings.SecurityPassphrase = remember ? hashed : null;
        return true;
    }

    /// <summary>
    /// Ensures a session passphrase is available (prompting when necessary) and returns a copy of
    /// the stored credentials with secret material encrypted for persistence. The in-memory
    /// <see cref="AppSettings.Credentials"/> keep plaintext secrets so the running proxy can resolve
    /// them. Returns false — aborting the save — when the user cancels the passphrase prompt.
    /// </summary>
    private bool TryEncryptCredentialsForSave(out List<StoredCredential> persistedCredentials)
    {
        bool anySecret = _settings.Credentials.Any(c => c.HasSecretMaterial);

        if (anySecret && string.IsNullOrEmpty(_settings.RuntimePassphrase))
        {
            if (!EnsurePassphrase())
            {
                MessageBox.Show(
                    "A passphrase is required to encrypt stored credentials. Settings were not saved.",
                    "Save Cancelled",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);

                persistedCredentials = [];
                return false;
            }
        }

        // Any already-encrypted material must be decryptable with the current session key.
        // Passing foreign-key ciphertext through would persist a store encrypted under two
        // different keys, which the all-or-nothing startup decryption can never unlock.
        if (!string.IsNullOrEmpty(_settings.RuntimePassphrase))
        {
            foreach (StoredCredential credential in _settings.Credentials)
            {
                foreach (string? value in SecretProtector.EnumerateSecretMaterial(credential))
                {
                    if (value is not null && SecretProtector.IsEncrypted(value)
                        && !SecretProtector.TryDecrypt(value, _settings.RuntimePassphrase, out _))
                    {
                        MessageBox.Show(
                            $"Credential '{credential.Name}' contains a secret encrypted with a different passphrase.\n\n" +
                            "Restart the app and enter the original passphrase so the secret can be decrypted " +
                            "before saving with a new one. Settings were not saved.",
                            "Passphrase Mismatch", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        persistedCredentials = [];
                        return false;
                    }
                }
            }
        }

        persistedCredentials = [.. _settings.Credentials.Select(credential =>
        {
            if (!credential.HasSecretMaterial || string.IsNullOrEmpty(_settings.RuntimePassphrase))
            {
                return credential;
            }

            return new StoredCredential
            {
                Name = credential.Name,
                Description = credential.Description,
                Username = credential.Username,
                Secret = EncryptForSave(credential.Secret, _settings.RuntimePassphrase) ?? string.Empty,
                PrivateKey = EncryptForSave(credential.PrivateKey, _settings.RuntimePassphrase),
                Certificate = EncryptForSave(credential.Certificate, _settings.RuntimePassphrase),
            };
        })];

        return true;
    }

    /// <summary>
    /// Encrypts a secret-material value for persistence. Already-encrypted values pass through
    /// unchanged; null or whitespace-only values return null.
    /// </summary>
    private static string? EncryptForSave(string? value, string passphrase)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        return SecretProtector.IsEncrypted(value)
            ? value
            : SecretProtector.Encrypt(value, passphrase);
    }

    private void BtnBrowseRequestDb_Click(object? sender, EventArgs e)
    {
        using SaveFileDialog dialog = new()
        {
            AddExtension = true,
            CheckPathExists = true,
            DefaultExt = "db",
            Filter = "LiteDB database (*.db)|*.db|All files (*.*)|*.*",
            FileName = Path.GetFileName(_txtRequestDbPath.Text),
            InitialDirectory = Directory.Exists(Path.GetDirectoryName(_txtRequestDbPath.Text))
                ? Path.GetDirectoryName(_txtRequestDbPath.Text)
                : _settings.Logging.LogDirectory,
            OverwritePrompt = false,
            Title = "Choose Application Database File",
        };

        if (dialog.ShowDialog(this) == DialogResult.OK)
            _txtRequestDbPath.Text = dialog.FileName;
    }

    private void BtnAddMapping_Click(object? sender, EventArgs e)
    {
        // All editing happens in the modal. Create a fresh mapping, let the user
        // configure it, and only add a grid row on OK.
        ModelMapping mapping = new();
        mapping.EnsureId();

        if (!ModelMappingDialog.ShowConfigureDialog(this, mapping, _settings.InstructionSets, _settings.Credentials, [], CollectUpstreamUrls(), _settings, _stats, out _))
            return;

        int idx = AddMappingRow(mapping);
        DataGridViewRow row = _dgvMappings.Rows[idx];

        _dgvMappings.ClearSelection();
        row.Selected = true;

        CommitMappingsFromGrid();
    }

    private void BtnConfigureMapping_Click(object? sender, EventArgs e)
    {
        DataGridViewRow? row = GetSelectedMappingRow();
        if (row is null)
        {
            MessageBox.Show("Select a model mapping row to configure.", "Configure Model",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        ConfigureMappingRow(row);
    }

    private void DgvMappings_CellDoubleClick(object? sender, DataGridViewCellEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _dgvMappings.Rows.Count)
            return;

        ConfigureMappingRow(_dgvMappings.Rows[e.RowIndex]);
    }

    private void ConfigureMappingRow(DataGridViewRow row)
    {
        if (row.Tag is not ModelMapping mapping)
        {
            mapping = new ModelMapping();
            mapping.EnsureId();
            row.Tag = mapping;
        }

        // Reflect the current row values in the dialog so it can edit and fetch
        // models for this specific upstream. The upstream URL stays on the mapping
        // itself (the grid no longer displays it).
        mapping.ProxyName = row.Cells[_colProxyName.Name].Value?.ToString() ?? string.Empty;
        mapping.ModelName = row.Cells[_colModelName.Name].Value?.ToString() ?? string.Empty;

        List<string> existingItems = string.IsNullOrWhiteSpace(mapping.ModelName)
            ? []
            : [mapping.ModelName];

        if (ModelMappingDialog.ShowConfigureDialog(this, mapping, _settings.InstructionSets, _settings.Credentials, existingItems, CollectUpstreamUrls(), _settings, _stats, out _))
        {
            // Write user-edited values back into the grid cells. The grid is read-only;
            // these values come exclusively from the modal.
            row.Cells[_colMappingEnabled.Name].Value = mapping.IsEnabled ? "Yes" : "No";
            row.Cells[_colProxyName.Name].Value = mapping.ProxyName;
            row.Cells[_colModelName.Name].Value = mapping.ModelName;
            row.Cells[_colInstructionSet.Name].Value = mapping.InstructionSetName ?? string.Empty;
            row.Cells[_colReasoningEffort.Name].Value = mapping.ReasoningEffort ?? string.Empty;

            CommitMappingsFromGrid();
        }
    }

    private DataGridViewRow? GetSelectedMappingRow()
    {
        foreach (DataGridViewRow row in _dgvMappings.SelectedRows)
        {
            if (!row.IsNewRow)
                return row;
        }

        if (_dgvMappings.CurrentRow is { IsNewRow: false } current)
            return current;

        return null;
    }

    /// <summary>
    /// Collects distinct upstream URLs from all model mappings in the grid for reuse in the dialog.
    /// </summary>
    private List<string> CollectUpstreamUrls()
    {
        var urls = new List<string>();
        foreach (DataGridViewRow row in _dgvMappings.Rows)
        {
            if (row.IsNewRow || row.Tag is not ModelMapping mapping)
                continue;

            if (!string.IsNullOrWhiteSpace(mapping.UpstreamUrl))
                urls.Add(mapping.UpstreamUrl);
        }

        return urls;
    }

    private void BtnRemoveMapping_Click(object? sender, EventArgs e)
    {
        foreach (DataGridViewRow row in _dgvMappings.SelectedRows)
        {
            if (!row.IsNewRow)
                _dgvMappings.Rows.Remove(row);
        }

        CommitMappingsFromGrid();
    }

    private void BtnToggleEnabled_Click(object? sender, EventArgs e)
    {
        DataGridViewRow? row = GetSelectedMappingRow();
        if (row is null)
        {
            MessageBox.Show("Select a model mapping row to toggle.", "Toggle Enabled",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (row.Tag is not ModelMapping mapping)
            return;

        mapping.IsEnabled = !mapping.IsEnabled;
        row.Cells[_colMappingEnabled.Name].Value = mapping.IsEnabled ? "Yes" : "No";

        CommitMappingsFromGrid();
    }

    // ── Mapping grid context menu ─────────────────────────────────────────────

    /// <summary>
    /// Builds the Models grid right-click menu. The menu is created once; checked states and
    /// the instruction-set submenu are refreshed on every Opening so they always describe the
    /// row under the cursor.
    /// </summary>
    private void BuildMappingsContextMenu()
    {
        _mnuMappingEnabled.Click += (_, _) => ToggleSelectedMappingEnabled();
        _mnuMappingHidden.Click += (_, _) => ToggleSelectedMappingHidden();
        _mnuMappingAuto.Click += (_, _) => ToggleSelectedMappingAuto();
        _mnuMappingCopy.Click += (_, _) => CopySelectedMappingRowsToClipboard();

        _mappingsContextMenu.Items.Add(_mnuMappingEnabled);
        _mappingsContextMenu.Items.Add(_mnuMappingInstructionSet);
        _mappingsContextMenu.Items.Add(_mnuMappingHidden);
        _mappingsContextMenu.Items.Add(_mnuMappingAuto);
        _mappingsContextMenu.Items.Add(new ToolStripSeparator());
        _mappingsContextMenu.Items.Add(_mnuMappingCopy);
        _mappingsContextMenu.Opening += MappingsContextMenu_Opening;

        _dgvMappings.ContextMenuStrip = _mappingsContextMenu;
        components?.Add(_mappingsContextMenu);
    }

    private void MappingsContextMenu_Opening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        DataGridViewRow? row = GetMappingRowUnderCursor();
        if (row?.Tag is not ModelMapping mapping)
        {
            e.Cancel = true;
            return;
        }

        // Right-clicking a row selects it first so every command (and Copy) operates on the
        // row under the cursor, matching Explorer-style grid behavior.
        if (!row.Selected)
        {
            _dgvMappings.ClearSelection();
            row.Selected = true;
        }

        _mnuMappingEnabled.Checked = mapping.IsEnabled;
        _mnuMappingHidden.Checked = mapping.Hidden;
        _mnuMappingAuto.Checked = mapping.AutoManaged;
        PopulateMappingInstructionSubmenu(mapping);
    }

    /// <summary>The non-header mapping row under the mouse cursor, or null when over empty space.</summary>
    private DataGridViewRow? GetMappingRowUnderCursor()
    {
        Point point = _dgvMappings.PointToClient(Cursor.Position);
        DataGridView.HitTestInfo hit = _dgvMappings.HitTest(point.X, point.Y);
        if (hit.RowIndex < 0 || hit.RowIndex >= _dgvMappings.Rows.Count)
            return null;

        DataGridViewRow row = _dgvMappings.Rows[hit.RowIndex];
        return row.IsNewRow ? null : row;
    }

    /// <summary>Rebuilds the instruction-set submenu so it lists every configured set plus "(None)".</summary>
    private void PopulateMappingInstructionSubmenu(ModelMapping mapping)
    {
        _mnuMappingInstructionSet.DropDownItems.Clear();

        ToolStripMenuItem noneItem = new(NoInstructionSetLabel)
        {
            Checked = string.IsNullOrWhiteSpace(mapping.InstructionSetName)
        };
        noneItem.Click += (_, _) => SetSelectedMappingInstructionSet(null);
        _mnuMappingInstructionSet.DropDownItems.Add(noneItem);

        foreach (InstructionSet set in _settings.InstructionSets.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(set.Name))
                continue;

            ToolStripMenuItem item = new(set.Name)
            {
                Checked = string.Equals(mapping.InstructionSetName, set.Name, StringComparison.OrdinalIgnoreCase)
            };
            item.Click += (_, _) => SetSelectedMappingInstructionSet(set.Name);
            _mnuMappingInstructionSet.DropDownItems.Add(item);
        }
    }

    private void ToggleSelectedMappingEnabled()
    {
        if (GetSelectedMappingRow() is not { } row || row.Tag is not ModelMapping mapping)
            return;

        mapping.IsEnabled = !mapping.IsEnabled;
        row.Cells[_colMappingEnabled.Name].Value = mapping.IsEnabled ? "Yes" : "No";

        CommitMappingsFromGrid();
    }

    private void ToggleSelectedMappingHidden()
    {
        if (GetSelectedMappingRow() is not { } row || row.Tag is not ModelMapping mapping)
            return;

        // Hidden has no grid column; the flag lives on the row Tag and is persisted on commit.
        mapping.Hidden = !mapping.Hidden;

        CommitMappingsFromGrid();
    }

    private void ToggleSelectedMappingAuto()
    {
        if (GetSelectedMappingRow() is not { } row || row.Tag is not ModelMapping mapping)
            return;

        mapping.AutoManaged = !mapping.AutoManaged;
        // An operator decision outranks discovery's bookkeeping (the rule the Configure dialog
        // applies), so stale "missing" / "disabled by discovery" markers are dropped.
        mapping.AutoMissingSinceUtc = null;
        mapping.AutoDisabledUtc = null;
        mapping.AutoDisabledReason = null;
        row.Cells[_colMappingAuto.Name].Value = FormatMappingAutoCell(mapping);

        CommitMappingsFromGrid();
    }

    private void SetSelectedMappingInstructionSet(string? instructionSetName)
    {
        if (GetSelectedMappingRow() is not { } row || row.Tag is not ModelMapping mapping)
            return;

        mapping.InstructionSetName = instructionSetName;
        row.Cells[_colInstructionSet.Name].Value = instructionSetName ?? string.Empty;

        CommitMappingsFromGrid();
    }

    private void CopySelectedMappingRowsToClipboard()
    {
        // One tab-separated line per selected row so a paste into a spreadsheet keeps columns.
        string text = string.Join(Environment.NewLine, _dgvMappings.SelectedRows
            .Cast<DataGridViewRow>()
            .Where(row => !row.IsNewRow)
            .Select(row => string.Join('\t', row.Cells
                .Cast<DataGridViewCell>()
                .Select(cell => cell.Value?.ToString() ?? string.Empty))));

        if (text.Length > 0)
            Clipboard.SetText(text);
    }

    // ── Instruction Sets ──────────────────────────────────────────────────────

    private void BtnDuplicateMapping_Click(object? sender, EventArgs e)
    {
        DataGridViewRow? row = GetSelectedMappingRow();
        if (row is null)
        {
            MessageBox.Show("Select a model mapping row to duplicate.", "Duplicate Model",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (row.Tag is not ModelMapping originalMapping)
        {
            MessageBox.Show("The selected row does not contain a valid mapping.", "Duplicate Model",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        ModelMapping duplicatedMapping = originalMapping.Clone();
        duplicatedMapping.AssignNewId();
        duplicatedMapping.ProxyName = GenerateUniqueProxyName(originalMapping.ProxyName);

        // A duplicate is a full copy: it keeps the source's entire configuration, including the
        // compaction target and redirect setting, so the copy behaves exactly like the model it
        // was cloned from. Clone() deep-copies every collection and AssignNewId() gives the copy
        // its own identity, so every relation is the copy's own — editing or clearing a setting
        // on either mapping afterwards affects only that mapping. The grid shows the inherited
        // compaction state (Compaction Model / Redirect /compact columns) so it is never hidden.
        int idx = AddMappingRow(duplicatedMapping);
        DataGridViewRow newRow = _dgvMappings.Rows[idx];

        _dgvMappings.ClearSelection();
        newRow.Selected = true;

        CommitMappingsFromGrid();
    }

    private string GenerateUniqueProxyName(string baseName)
    {
        HashSet<string> existingNames = new(StringComparer.OrdinalIgnoreCase);
        foreach (DataGridViewRow row in _dgvMappings.Rows)
        {
            if (row.IsNewRow)
                continue;

            string? proxyName = row.Cells[_colProxyName.Name].Value?.ToString();
            if (!string.IsNullOrWhiteSpace(proxyName))
                existingNames.Add(proxyName);
        }

        string candidateName = $"{baseName} - Copy";
        if (!existingNames.Contains(candidateName))
            return candidateName;

        int counter = 2;
        while (existingNames.Contains($"{baseName} - Copy {counter}"))
            counter++;

        return $"{baseName} - Copy {counter}";
    }

    private void RefreshInstructionsList()
    {
        _lstInstructions.BeginUpdate();
        _lstInstructions.Items.Clear();

        foreach (InstructionSet instructionSet in _settings.InstructionSets)
        {
            var item = new ListViewItem(instructionSet.Name);
            item.SubItems.Add(instructionSet.Description ?? string.Empty);
            item.Tag = instructionSet;
            _lstInstructions.Items.Add(item);
        }

        _lstInstructions.EndUpdate();
        RefreshInstructionPreview();

        // The compaction dropdown lists instruction sets, so adding, renaming, editing, or removing
        // one can change it. Refreshing here keeps a stale entry from lingering until restart.
        // Guarded because RefreshInstructionsList also runs while settings load, and repopulating the
        // dropdown mid-load would overwrite the stored selection before it has been read.
        if (!_loadingSettings)
            PopulateCompactionInstructionSets();
    }

    private void RefreshInstructionPreview()
    {
        if (_lstInstructions.SelectedItems.Count > 0 && _lstInstructions.SelectedItems[0].Tag is InstructionSet selected)
        {
            _txtInstructionPreview.Text = selected.Instructions;
        }
        else
        {
            _txtInstructionPreview.Text = string.Empty;
        }
    }

    private static void RefreshInstructionDropdowns()
    {
        // Instruction set selection has moved to the modal ModelMappingDialog,
        // which populates its own combo from _settings.InstructionSets each time
        // it is opened. No grid-level dropdown to refresh.
    }

    private void LstInstructions_SelectedIndexChanged(object? sender, EventArgs e)
    {
        RefreshInstructionPreview();
    }

    private void LstInstructions_DoubleClick(object? sender, EventArgs e)
    {
        BtnEditInstruction_Click(sender, e);
    }

    private void BtnAddInstruction_Click(object? sender, EventArgs e)
    {
        InstructionSet? newSet = InstructionSetDialog.ShowAddEditDialog(this,
            existingNames: [.. _settings.InstructionSets.Select(i => i.Name)]);
        if (newSet is null)
            return;

        // Check for duplicate name
        if (_settings.InstructionSets.Any(i => string.Equals(i.Name, newSet.Name, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show($"An instruction set named '{newSet.Name}' already exists.", "Duplicate Name",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _settings.InstructionSets.Add(newSet);
        TryPersist("Instruction sets", () =>
        {
            _database.SaveInstructionSets(_settings.InstructionSets);
            _settings.Save();
            // Republish so the running proxy picks the change up immediately, without a restart.
            _handler.UpdateSettings(_settings);
            return true;
        }, () => _settings.InstructionSets.Remove(newSet));
        RefreshInstructionsList();
        RefreshInstructionDropdowns();
    }

    private void BtnEditInstruction_Click(object? sender, EventArgs e)
    {
        if (_lstInstructions.SelectedItems.Count == 0)
            return;

        if (_lstInstructions.SelectedItems[0].Tag is not InstructionSet existing)
            return;

        InstructionSet? edited = InstructionSetDialog.ShowAddEditDialog(this, existing,
            [.. _settings.InstructionSets.Select(i => i.Name)]);
        if (edited is null)
            return;

        string oldName = existing.Name;

        // Check for duplicate name (excluding the one being edited)
        if (_settings.InstructionSets.Any(i => i != existing && 
            string.Equals(i.Name, edited.Name, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show($"An instruction set named '{edited.Name}' already exists.", "Duplicate Name",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        // Update in place, keeping the old values so a failed save can be reverted.
        string? oldDescription = existing.Description;
        string oldInstructions = existing.Instructions;
        existing.Name = edited.Name;
        existing.Description = edited.Description;
        existing.Instructions = edited.Instructions;

        bool renamed = !string.Equals(oldName, edited.Name, StringComparison.OrdinalIgnoreCase);
        if (renamed)
        {
            foreach (ModelMapping mapping in _settings.ModelMappings)
            {
                if (string.Equals(mapping.InstructionSetName, oldName, StringComparison.OrdinalIgnoreCase))
                    mapping.InstructionSetName = edited.Name;
            }
        }

        TryPersist("Instruction sets", () =>
        {
            _settings.Save();
            _database.SaveInstructionSets(_settings.InstructionSets);
            _database.SaveModelMappings(_settings.ModelMappings);
            // Republish so the running proxy picks the edit (or rename) up immediately.
            _handler.UpdateSettings(_settings);
            return true;
        }, () =>
        {
            existing.Name = oldName;
            existing.Description = oldDescription;
            existing.Instructions = oldInstructions;
            if (renamed)
            {
                foreach (ModelMapping mapping in _settings.ModelMappings)
                {
                    if (string.Equals(mapping.InstructionSetName, edited.Name, StringComparison.OrdinalIgnoreCase))
                        mapping.InstructionSetName = oldName;
                }
            }
        });

        // Refresh only what changed; a full LoadSettingsToForm would reset unsaved listener edits.
        RefreshInstructionsList();
        RefreshInstructionDropdowns();
        RefreshMappingInstructionCells();
        PopulateCompactionInstructionSets();
    }

    /// <summary>
    /// Syncs each mapping row's instruction set from the live settings (row Tags are clones) and
    /// re-reads the display cell, so renames and removals show up — and survive the next grid
    /// commit — without rebuilding the whole form.
    /// </summary>
    private void RefreshMappingInstructionCells()
    {
        foreach (DataGridViewRow row in _dgvMappings.Rows)
        {
            if (row.Tag is not ModelMapping mapping)
                continue;

            ModelMapping? live = _settings.ModelMappings.FirstOrDefault(m =>
                string.Equals(m.ProxyName, mapping.ProxyName, StringComparison.OrdinalIgnoreCase));
            if (live is not null)
                mapping.InstructionSetName = live.InstructionSetName;

            row.Cells[3].Value = mapping.InstructionSetName ?? string.Empty;
        }
    }

    private void BtnRemoveInstruction_Click(object? sender, EventArgs e)
    {
        if (_lstInstructions.SelectedItems.Count == 0)
            return;

        if (_lstInstructions.SelectedItems[0].Tag is not InstructionSet toRemove)
            return;

        DialogResult result = MessageBox.Show(
            $"Are you sure you want to remove the instruction set '{toRemove.Name}'?",
            "Confirm Removal", MessageBoxButtons.YesNo, MessageBoxIcon.Question);

        if (result != DialogResult.Yes)
            return;

        List<ModelMapping> cleared = [];
        foreach (ModelMapping mapping in _settings.ModelMappings)
        {
            if (string.Equals(mapping.InstructionSetName, toRemove.Name, StringComparison.OrdinalIgnoreCase))
            {
                mapping.InstructionSetName = null;
                cleared.Add(mapping);
            }
        }

        int removedIndex = _settings.InstructionSets.IndexOf(toRemove);
        _settings.InstructionSets.Remove(toRemove);
        bool saved = TryPersist("Instruction sets", () =>
        {
            _database.SaveInstructionSets(_settings.InstructionSets);
            _database.SaveModelMappings(_settings.ModelMappings);
            _settings.Save();
            // Republish so the running proxy stops injecting the removed set immediately.
            _handler.UpdateSettings(_settings);
            return true;
        }, () =>
        {
            _settings.InstructionSets.Insert(Math.Clamp(removedIndex, 0, _settings.InstructionSets.Count), toRemove);
            foreach (ModelMapping mapping in cleared)
                mapping.InstructionSetName = toRemove.Name;
        });

        // Refresh only what changed; a full LoadSettingsToForm would reset unsaved listener edits.
        RefreshInstructionsList();
        RefreshInstructionDropdowns();
        RefreshMappingInstructionCells();
        PopulateCompactionInstructionSets();

        if (saved && cleared.Count > 0)
        {
            MessageBox.Show($"Removed instruction set and cleared it from {cleared.Count} model mapping(s).",
                "Instruction Set Removed", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    // ── Credentials ─────────────────────────────────────────────────────────

    private void RefreshCredentials()
    {
        _lstCredentials.BeginUpdate();
        _lstCredentials.Items.Clear();

        foreach (StoredCredential credential in _settings.Credentials)
        {
            // The secret is intentionally never displayed in the list.
            ListViewItem item = new(credential.Name);
            item.SubItems.Add(credential.Description ?? string.Empty);
            item.Tag = credential;
            _lstCredentials.Items.Add(item);
        }

        _lstCredentials.EndUpdate();

                // The HTTPS certificate picker in the Settings tab references credential names.
                LoadWebDashboardCertificateCredentials(_settings.WebDashboard.CertificateCredentialName);
            }

    private void BtnAddCredential_Click(object? sender, EventArgs e)
    {
        StoredCredential? newCredential = CredentialDialog.ShowAddEditDialog(this,
            existingNames: [.. _settings.Credentials.Select(c => c.Name)]);
        if (newCredential is null)
            return;

        if (_settings.Credentials.Any(c => string.Equals(c.Name, newCredential.Name, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show($"A credential named '{newCredential.Name}' already exists.", "Duplicate Name",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        lock (_settings.CredentialsSyncRoot)
        {
            _settings.Credentials.Add(newCredential);
        }

                if (!TryPersistCredentialChange(newCredential.Name, () =>
                {
                    lock (_settings.CredentialsSyncRoot)
                    {
                        _settings.Credentials.Remove(newCredential);
                    }
                }, "new"))
                    return;

                RefreshCredentials();
    }

    private void BtnEditCredential_Click(object? sender, EventArgs e)
    {
        if (_lstCredentials.SelectedItems.Count == 0)
        {
            MessageBox.Show("Select a credential to edit.", "No selection",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (_lstCredentials.SelectedItems[0].Tag is not StoredCredential existing)
            return;

        StoredCredential? edited = CredentialDialog.ShowAddEditDialog(this, existing,
            [.. _settings.Credentials.Select(c => c.Name)]);
        if (edited is null)
            return;

        string oldName = existing.Name;

                if (!string.Equals(oldName, edited.Name, StringComparison.OrdinalIgnoreCase)
                    && _settings.Credentials.Any(c => c != existing
                        && string.Equals(c.Name, edited.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    MessageBox.Show($"A credential named '{edited.Name}' already exists.", "Duplicate Name",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                // Save old values so we can revert if the persist step fails (e.g. passphrase cancelled).
                string oldSecret = existing.Secret;
                string? oldDescription = existing.Description;
                string? oldUsername = existing.Username;
                string? oldPrivateKey = existing.PrivateKey;
                string? oldCertificate = existing.Certificate;

                existing.Name = edited.Name;
                existing.Secret = edited.Secret;
                existing.Description = edited.Description;
                existing.Username = edited.Username;
                existing.PrivateKey = edited.PrivateKey;
                existing.Certificate = edited.Certificate;

                bool renamed = !string.Equals(oldName, edited.Name, StringComparison.OrdinalIgnoreCase);
                if (renamed)
                    PropagateCredentialReferenceChange(oldName, edited.Name);

                if (!TryPersistCredentialChange(oldName, () =>
                {
                    existing.Name = oldName;
                    existing.Secret = oldSecret;
                    existing.Description = oldDescription;
                    existing.Username = oldUsername;
                    existing.PrivateKey = oldPrivateKey;
                    existing.Certificate = oldCertificate;

                    if (renamed)
                        PropagateCredentialReferenceChange(edited.Name, oldName);
                }, "edited"))
                {
                    RefreshCredentials();
                    return;
                }

                RefreshCredentials();
    }

    private void BtnRemoveCredential_Click(object? sender, EventArgs e)
    {
        if (_lstCredentials.SelectedItems.Count == 0)
        {
            MessageBox.Show("Select a credential to remove.", "No selection",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (_lstCredentials.SelectedItems[0].Tag is not StoredCredential toRemove)
            return;

        DialogResult result = MessageBox.Show(
            $"Are you sure you want to remove the credential '{toRemove.Name}'?\n"
            + "Model mappings that reference it will fall back to their own API key.",
            "Confirm Removal", MessageBoxButtons.YesNo, MessageBoxIcon.Question);

        if (result != DialogResult.Yes)
            return;

        // Capture every referencing mapping (grid tags and live settings are distinct instances)
        // so a failed save can restore the exact references that were cleared.
        List<ModelMapping> affected = [];
        foreach (DataGridViewRow row in _dgvMappings.Rows)
        {
            if (row.Tag is ModelMapping m && string.Equals(m.CredentialName, toRemove.Name, StringComparison.OrdinalIgnoreCase))
                affected.Add(m);
        }
        foreach (ModelMapping m in _settings.ModelMappings)
        {
            if (string.Equals(m.CredentialName, toRemove.Name, StringComparison.OrdinalIgnoreCase))
                affected.Add(m);
        }

        int removedIndex;
        lock (_settings.CredentialsSyncRoot)
        {
            removedIndex = _settings.Credentials.IndexOf(toRemove);
            _settings.Credentials.Remove(toRemove);
        }
        PropagateCredentialReferenceChange(toRemove.Name, null);
        RefreshCredentials();

        // Removal has to be written too, or the credential reappears on the next launch.
        TryPersistCredentialChange(toRemove.Name, () =>
        {
            lock (_settings.CredentialsSyncRoot)
            {
                _settings.Credentials.Insert(Math.Clamp(removedIndex, 0, _settings.Credentials.Count), toRemove);
            }
            foreach (ModelMapping m in affected)
                m.CredentialName = toRemove.Name;
            RefreshCredentials();
        }, "removed");
    }

    private void LstCredentials_DoubleClick(object? sender, EventArgs e)
    {
        BtnEditCredential_Click(sender, e);
    }

    // ── Credentials context menu ──────────────────────────────────────────────

    /// <summary>
    /// Builds the Credentials list right-click menu. Double-click already opens the edit dialog
    /// (see <see cref="LstCredentials_DoubleClick"/>); the menu exposes the same edit command
    /// plus Copy.
    /// </summary>
    private void BuildCredentialsContextMenu()
    {
        _mnuCredentialEdit.Click += BtnEditCredential_Click;
        _mnuCredentialCopy.Click += (_, _) => CopySelectedCredentialToClipboard();

        _credentialsContextMenu.Items.Add(_mnuCredentialEdit);
        _credentialsContextMenu.Items.Add(new ToolStripSeparator());
        _credentialsContextMenu.Items.Add(_mnuCredentialCopy);
        _credentialsContextMenu.Opening += CredentialsContextMenu_Opening;

        _lstCredentials.ContextMenuStrip = _credentialsContextMenu;
        components?.Add(_credentialsContextMenu);
    }

    private void CredentialsContextMenu_Opening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        Point point = _lstCredentials.PointToClient(Cursor.Position);
        ListViewItem? item = _lstCredentials.GetItemAt(point.X, point.Y);
        if (item is null)
        {
            e.Cancel = true;
            return;
        }

        // Right-clicking an item selects it first so Edit and Copy operate on the row under
        // the cursor, matching Explorer-style list behavior.
        item.Selected = true;
        _lstCredentials.FocusedItem = item;
    }

    private void CopySelectedCredentialToClipboard()
    {
        if (_lstCredentials.SelectedItems.Count == 0)
            return;

        // The secret is never displayed in the list, so copying the visible row text cannot
        // leak it.
        ListViewItem item = _lstCredentials.SelectedItems[0];
        string text = string.Join('\t', item.SubItems
            .Cast<ListViewItem.ListViewSubItem>()
            .Select(subItem => subItem.Text));

        if (text.Length > 0)
            Clipboard.SetText(text);
    }

    /// <summary>
    /// Updates every model mapping that references a credential named <paramref name="oldName"/>
    /// so it references <paramref name="newName"/> instead (null clears the reference). Applies to
    /// both the in-memory mappings used by the running proxy and the grid row tags that are read
    /// back on save.
    /// </summary>
    private void PropagateCredentialReferenceChange(string oldName, string? newName)
    {
        foreach (DataGridViewRow row in _dgvMappings.Rows)
        {
            if (row.Tag is ModelMapping mapping
                && string.Equals(mapping.CredentialName, oldName, StringComparison.OrdinalIgnoreCase))
            {
                mapping.CredentialName = newName;
            }
        }

        foreach (ModelMapping mapping in _settings.ModelMappings)
        {
            if (string.Equals(mapping.CredentialName, oldName, StringComparison.OrdinalIgnoreCase))
                mapping.CredentialName = newName;
        }
    }

    // ── Modules ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Keeps the module list and injected module tabs in sync with the module registry after
    /// any import, enable, disable, or remove operation.
    /// </summary>
    private void OnModulesChanged(object? sender, EventArgs e)
    {
        if (IsDisposed || !IsHandleCreated)
            return;

        // ModuleHost raises ModulesChanged after ConfigureAwait(false) continuations, i.e. on a
        // threadpool thread; the tab/list mutations below must run on the UI thread.
        if (InvokeRequired)
        {
            SafeBeginInvoke(() => OnModulesChanged(sender, e));
            return;
        }

        RefreshModules();
        AddModuleTabs();
        RemoveStaleModuleTabs();
        AddModuleHelpPages();
        RemoveStaleModuleHelpPages();
    }

    /// <summary>
    /// Appends the configuration tab of every loaded module that does not have one yet.
    /// Modules build and own their entire tab page; the host only appends it.
    /// </summary>
    private void AddModuleTabs()
    {
        foreach (LoadedModule loaded in _moduleHost.LoadedModules)
        {
            string moduleId = loaded.Entry.ModuleId ?? loaded.Entry.AssemblyPath;
            if (_moduleTabs.ContainsKey(moduleId))
                continue;

            if (loaded.Module is not IModuleUi ui)
                continue;

            TabPage page;
            try
            {
                page = (TabPage)ui.CreateConfigPage();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Module {Name} failed to build its configuration page", loaded.Entry.Name);
                continue;
            }

            page.Tag = moduleId;
            _mcpSubTabs.TabPages.Add(page);
            _moduleTabs[moduleId] = page;
        }
    }

    /// <summary>Removes tabs belonging to modules that are no longer loaded.</summary>
    private void RemoveStaleModuleTabs()
    {
        HashSet<string> loadedIds = [.. _moduleHost.LoadedModules
            .Select(m => m.Entry.ModuleId ?? m.Entry.AssemblyPath)];

        foreach ((string moduleId, TabPage page) in _moduleTabs
            .Where(kvp => !loadedIds.Contains(kvp.Key))
            .ToList())
        {
            _mcpSubTabs.TabPages.Remove(page);
            page.Dispose();
            _moduleTabs.Remove(moduleId);
        }
    }

    private void RefreshModules()
    {
        _lstModules.BeginUpdate();

        try
        {
            _lstModules.Items.Clear();

            foreach (ModuleRegistryEntry entry in _moduleHost.GetRegistryEntries())
            {
                string state;
                if (!entry.IsEnabled)
                {
                    state = "Disabled";
                }
                else if (!string.IsNullOrWhiteSpace(entry.LastError))
                {
                    state = "Error";
                }
                else
                {
                    state = _moduleHost.LoadedModules.Any(m => m.Entry.Id == entry.Id)
                        ? "Loaded"
                        : "Enabled";
                }

                ListViewItem item = new(entry.Name ?? Path.GetFileName(entry.AssemblyPath));
                item.SubItems.Add(entry.Version ?? string.Empty);
                item.SubItems.Add(state);
                item.SubItems.Add(entry.AssemblyPath);
                item.Tag = entry;
                _lstModules.Items.Add(item);
            }
        }
        finally
        {
            _lstModules.EndUpdate();
        }

        UpdateModuleStatusLabel();
        UpdateModuleButtons();
    }

    private void UpdateModuleStatusLabel()
    {
        if (_lstModules.SelectedItems.Count == 0
            || _lstModules.SelectedItems[0].Tag is not ModuleRegistryEntry entry)
        {
            _lblModuleStatus.Text = string.Empty;
            _lblModuleStatus.ForeColor = SystemColors.GrayText;
            return;
        }

        if (!string.IsNullOrWhiteSpace(entry.LastError))
        {
            _lblModuleStatus.ForeColor = Color.Red;
            _lblModuleStatus.Text = $"Last error: {entry.LastError}";
            return;
        }

        _lblModuleStatus.ForeColor = SystemColors.GrayText;
        _lblModuleStatus.Text = entry.AssemblyPath;
    }

    private void UpdateModuleButtons()
    {
        bool selected = _lstModules.SelectedItems.Count > 0;
        _btnToggleModule.Enabled = selected;
        _btnRemoveModule.Enabled = selected;
    }

    private void LstModules_SelectedIndexChanged(object? sender, EventArgs e)
    {
        UpdateModuleStatusLabel();
        UpdateModuleButtons();
    }

    /// <summary>
    /// Shows the configured Modules folder. Only called on load and after a scan so it never
    /// overwrites a path the operator is still typing.
    /// </summary>
    private void RefreshModuleFolderBox()
    {
        _txtModuleDirectory.Text = ModuleSeeder.ResolveScanDirectory(_settings.ModuleDirectory) ?? string.Empty;
    }

    private void BtnBrowseModuleDirectory_Click(object? sender, EventArgs e)
    {
        string? current = _txtModuleDirectory.Text.Trim();
        using FolderBrowserDialog dialog = new()
        {
            Description = "Folder holding module folders and .kaeomod packages",
            SelectedPath = !string.IsNullOrWhiteSpace(current) && Directory.Exists(current) ? current : string.Empty,
            ShowNewFolderButton = false,
        };

        if (dialog.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
            _txtModuleDirectory.Text = dialog.SelectedPath;
    }

    private async void BtnScanModuleDirectory_Click(object? sender, EventArgs e)
    {
        string directory = _txtModuleDirectory.Text.Trim();

        if (directory.Length > 0 && !Path.IsPathRooted(directory))
        {
            MessageBox.Show(this,
                "The Modules folder must be an absolute path. Leave it blank to disable folder scanning.",
                "Modules Folder", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        if (directory.Length > 0 && !Directory.Exists(directory))
        {
            MessageBox.Show(this,
                $"The folder '{directory}' does not exist.",
                "Modules Folder", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        // Persist before scanning so the same folder is picked up on the next start. The setting
        // lives in the runtime_settings row, so both stores have to be written or the next load
        // would restore the old value.
        _settings.ModuleDirectory = directory.Length == 0 ? null : directory;
        try
        {
            _settings.Save();
            _database.SaveRuntimeSettings(_settings.CreateRuntimeSettings());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Data.Common.DbException)
        {
            Log.Warning(ex, "Could not persist the Modules folder; the scan applies for this session only");
        }

        if (directory.Length == 0)
        {
            _lblModuleStatus.Text = "Folder scanning disabled.";
            _lblModuleStatus.ForeColor = SystemColors.GrayText;
            return;
        }

        _btnScanModuleDirectory.Enabled = false;
        try
        {
            ModuleScanResult result = await ModuleSeeder.SeedAsync(_moduleHost, directory);
            RefreshModules();

            _lblModuleStatus.ForeColor = result.Failed > 0 ? Color.DarkOrange : SystemColors.GrayText;
            _lblModuleStatus.Text = result.Failed > 0
                ? $"Scanned {directory}: {result.Imported} imported, {result.Failed} failed. {string.Join(" ", result.Errors.Take(3))}"
                : $"Scanned {directory}: {result.Imported} imported, {result.Found - result.Imported} already registered.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or System.Data.Common.DbException or InvalidOperationException)
        {
            Log.Warning(ex, "Module folder scan of {Directory} failed", directory);
            _lblModuleStatus.ForeColor = Color.Red;
            _lblModuleStatus.Text = $"Scan failed: {ex.Message}";
        }
        finally
        {
            _btnScanModuleDirectory.Enabled = true;
        }
    }

    private async void BtnImportModule_Click(object? sender, EventArgs e)
    {
        // Open in the app's own Modules/ subdirectory — where the build copies the freshly
        // built module DLLs — so the user sees the current modules first instead of whatever
        // folder was last browsed.
        string modulesDir = Path.Combine(AppContext.BaseDirectory, "Modules");
        using OpenFileDialog dialog = new()
        {
            Title = "Import Kaeo LLM Proxy Module",
            Filter = "Kaeo LLM Proxy modules (*.dll)|*.dll",
            Multiselect = false,
            InitialDirectory = Directory.Exists(modulesDir) ? modulesDir : AppContext.BaseDirectory,
        };

        if (dialog.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(dialog.FileName))
            return;

        try
        {
            await _moduleHost.ImportAsync(dialog.FileName);
            RefreshModules();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to import module {Path}", dialog.FileName);
            MessageBox.Show(this,
                $"Failed to import module:\n\n{ex.Message}",
                "Import Module", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private async void BtnToggleModule_Click(object? sender, EventArgs e)
    {
        if (_lstModules.SelectedItems.Count == 0
            || _lstModules.SelectedItems[0].Tag is not ModuleRegistryEntry entry)
        {
            return;
        }

        try
        {
            await _moduleHost.SetEnabledAsync(entry, !entry.IsEnabled);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to change enabled state for module {Path}", entry.AssemblyPath);
            MessageBox.Show(this,
                $"Failed to change module state:\n\n{ex.Message}",
                "Module", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        RefreshModules();
    }

    private async void BtnRemoveModule_Click(object? sender, EventArgs e)
    {
        if (_lstModules.SelectedItems.Count == 0
            || _lstModules.SelectedItems[0].Tag is not ModuleRegistryEntry entry)
        {
            return;
        }

        DialogResult result = MessageBox.Show(this,
            $"Remove module '{entry.Name ?? entry.AssemblyPath}' from the registry?\n\n" +
            "The module file itself is not deleted.",
            "Remove Module", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);

        if (result != DialogResult.OK)
            return;

        try
        {
            await _moduleHost.RemoveAsync(entry);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to remove module {Path}", entry.AssemblyPath);
            MessageBox.Show(this,
                $"Failed to remove module:\n\n{ex.Message}",
                "Remove Module", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        RefreshModules();
    }

    // ── Help ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// Builds the host-owned Help pages: one blurb per dashboard tab, an MCP page with
    /// Server/Modules sub-pages, and the Modules page that receives injected module help.
    /// </summary>
    private void BuildHelpContent()
    {
        _helpTabs.TabPages.Add(HelpPages.TextPage("Dashboard", HelpPages.Dashboard));
        _helpTabs.TabPages.Add(HelpPages.TextPage("Logs", HelpPages.Logs));
        _helpTabs.TabPages.Add(HelpPages.TextPage("Settings", HelpPages.Settings));
        _helpTabs.TabPages.Add(HelpPages.TextPage("Instructions", HelpPages.Instructions));
        _helpTabs.TabPages.Add(HelpPages.TextPage("Credentials", HelpPages.Credentials));

        TabPage mcpPage = new() { Text = "MCP", Padding = new Padding(8) };
        TabControl mcpSub = new() { Dock = DockStyle.Fill };
        mcpSub.TabPages.Add(HelpPages.TextPage("Server", HelpPages.McpServer));
        mcpSub.TabPages.Add(HelpPages.TextPage("Modules", HelpPages.McpModules));
        mcpPage.Controls.Add(mcpSub);
        _helpTabs.TabPages.Add(mcpPage);

        _helpTabs.TabPages.Add(HelpPages.TextPage("Test", HelpPages.Test));
        _helpTabs.TabPages.Add(HelpPages.TextPage("Heartbeats", HelpPages.Heartbeats));

        _helpModulesPlaceholder = HelpPages.TextPage("Modules", HelpPages.ModulesPlaceholder);
        _helpModulesTabs = new TabControl { Dock = DockStyle.Fill };
        _helpModulesTabs.TabPages.Add(_helpModulesPlaceholder);

        TabPage modulesPage = new() { Text = "Modules", Padding = new Padding(8) };
        modulesPage.Controls.Add(_helpModulesTabs);
        _helpTabs.TabPages.Add(modulesPage);
    }

    /// <summary>Appends the help page of every loaded module that provides one and lacks a tab.</summary>
    private void AddModuleHelpPages()
    {
        foreach (LoadedModule loaded in _moduleHost.LoadedModules)
        {
            string moduleId = loaded.Entry.ModuleId ?? loaded.Entry.AssemblyPath;
            if (_moduleHelpPages.ContainsKey(moduleId))
                continue;

            if (loaded.Module is not IModuleUi ui)
                continue;

            TabPage page;
            try
            {
                if (ui.CreateHelpPage() is not TabPage helpPage)
                    continue;
                page = helpPage;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Module {Name} failed to build its help page", loaded.Entry.Name);
                continue;
            }

            page.Tag = moduleId;
            _helpModulesTabs.TabPages.Remove(_helpModulesPlaceholder);
            _helpModulesTabs.TabPages.Add(page);
            _moduleHelpPages[moduleId] = page;
        }
    }

    /// <summary>Removes help pages belonging to modules that are no longer loaded.</summary>
    private void RemoveStaleModuleHelpPages()
    {
        HashSet<string> loadedIds = [.. _moduleHost.LoadedModules
            .Select(m => m.Entry.ModuleId ?? m.Entry.AssemblyPath)];

        foreach ((string moduleId, TabPage page) in _moduleHelpPages
            .Where(kvp => !loadedIds.Contains(kvp.Key))
            .ToList())
        {
            _helpModulesTabs.TabPages.Remove(page);
            page.Dispose();
            _moduleHelpPages.Remove(moduleId);
        }

        if (_moduleHelpPages.Count == 0 && !_helpModulesTabs.TabPages.Contains(_helpModulesPlaceholder))
            _helpModulesTabs.TabPages.Add(_helpModulesPlaceholder);
    }

    // ── Test Console ──────────────────────────────────────────────────────────

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);

        // Now that the split container has its real width, give the raw-upstream pane a sensible
        // starting width without violating the panel minimums on small windows.
        int maxDistance = _splitStreams.Width - _splitStreams.Panel2MinSize - _splitStreams.SplitterWidth;
        if (maxDistance > _splitStreams.Panel1MinSize)
            _splitStreams.SplitterDistance = Math.Clamp(400, _splitStreams.Panel1MinSize, maxDistance);

        LoadTestModels();
    }

    private void TabControl_SelectedIndexChanged(object? sender, EventArgs e)
    {
        if (_tabControl.SelectedTab == _tabSettings)
            SyncMappingsGridFromSettings();
        if (_tabControl.SelectedTab == _tabTest)
            LoadTestModels();
    }

    /// <summary>Populates the test console model combo from configured proxy mappings.</summary>
    private readonly Dictionary<string, ModelMapping> _testProxyNameToMapping = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _testSendCts;

    private void LoadTestModels()
    {
        _lblTestStatus.Text = "Loading models…";

        try
        {
            _cmbTestModel.Items.Clear();
            _testProxyNameToMapping.Clear();

            List<ModelMapping> mappings = [.. _settings.ModelMappings
                .Where(m => m.IsEnabled && !string.IsNullOrWhiteSpace(m.ProxyName))
                .OrderBy(m => m.ProxyName, StringComparer.OrdinalIgnoreCase)];

            if (mappings.Count == 0)
            {
                _cmbTestModel.Items.Add("(No model mappings configured)");
                if (_cmbTestModel.Items.Count > 0)
                    _cmbTestModel.SelectedIndex = 0;
                _lblTestStatus.Text = "Configure model mappings in Settings first.";
                return;
            }

            foreach (ModelMapping mapping in mappings)
            {
                string proxyName = mapping.ProxyName.Trim();
                _cmbTestModel.Items.Add(proxyName);
                _testProxyNameToMapping[proxyName] = mapping;
            }

            _cmbTestModel.SelectedIndex = 0;
            ApplySelectedTestModelDefaults();
            _lblTestStatus.Text = $"Loaded {mappings.Count} configured proxy model(s). Ready.";
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Test console model load failed");
            _lblTestStatus.Text = $"Model load failed: {ex.GetType().Name}: {ex.Message}";
        }
    }

    private async void BtnTestSend_Click(object? sender, EventArgs e)
    {
        string prompt = _txtTestPrompt.Text.Trim();

        if (string.IsNullOrEmpty(prompt))
        {
            _lblTestStatus.Text = "Enter a prompt first.";
            return;
        }

        string proxyName = _cmbTestModel.SelectedItem?.ToString() ?? string.Empty;

        if (string.IsNullOrEmpty(proxyName))
        {
            _lblTestStatus.Text = "Select a model first.";
            return;
        }

        if (!_testProxyNameToMapping.TryGetValue(proxyName, out ModelMapping? mapping))
        {
            _lblTestStatus.Text = "Selected proxy model is no longer configured. Reload the Test Console.";
            return;
        }

        _btnTestSend.Enabled = false;
        _btnTestCancel.Enabled = true;
        _lblTestStatus.Text = "Sending\u2026";
        _txtTestResponse.Clear();

        _testSendCts?.Dispose();
        _testSendCts = new CancellationTokenSource();
        CancellationToken ct = _testSendCts.Token;

        string? upstreamUrl = mapping.UpstreamUrl;
        string upstreamModel = string.IsNullOrWhiteSpace(mapping.ModelName)
            ? proxyName
            : mapping.ModelName;

        // Everything up to the streaming loop is guarded, not just the loop. The payload build and
        // normalization run before the try below, and a throw there would leave the Send button
        // disabled forever — its re-enable lives in that block's finally — while the faulting
        // async void handler had nowhere to report to.
        string clientBody;
        string requestBody;
        RequestLog log;
        try
        {
            // The Test Console acts as a regular client app: it sends the proxy model name and its
            // own sampling values, then runs the body through the same normalization pipeline the
            // /v1 passthrough uses, so model rewriting, instruction injection and the per-model
            // sampling priorities (including reasoning_effort) apply identically.
            var messages = new List<object>
            {
                new { role = "user", content = prompt },
            };

            JsonArray messagesArray = [];
            foreach (object message in messages)
                messagesArray.Add(JsonSerializer.SerializeToNode(message));

            JsonObject payload = new()
            {
                ["model"] = proxyName,
                ["stream"] = true,
                ["messages"] = messagesArray,
                ["temperature"] = (double)_nudTestTemp.Value,
                ["repeat_penalty"] = (double)_nudTestRepeatPenalty.Value,
                // Ask OpenAI-compatible upstreams to include a usage block in the terminal stream
                // chunk so the request log can report prompt/completion/reasoning/cached tokens.
                ["stream_options"] = new JsonObject
                {
                    ["include_usage"] = true,
                },
            };
            clientBody = payload.ToJsonString(_indentedJsonOptions);

            log = new RequestLog
            {
                Method = "POST",
                OllamaPath = "(test console)",
                UpstreamPath = "/v1/chat/completions",
                Model = proxyName,
                Streaming = true,
                Status = RequestStatus.Success,
                RequestBytes = Encoding.UTF8.GetByteCount(clientBody),
            };

            requestBody = OllamaProxyHandler.NormalizeRequestBody(
                clientBody,
                _settings,
                log,
                modelName => OllamaProxyHandler.ShouldApplyThinkingCompatibility(_settings, modelName));

            // Capture the client's original body and the upstream-bound (rewritten) body side by
            // side, mirroring the passthrough path, so proxy-injected values are visible in the log.
            if (_settings.CollectRequestDetails)
            {
                log.RequestBody = OllamaProxyHandler.RedactRequestBodyForLog(_settings, clientBody, proxyName);
                log.UpstreamRequestBody = OllamaProxyHandler.RedactRequestBodyForLog(_settings, requestBody, proxyName);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Test Console could not build or normalize the request for model {Model}", proxyName);
            HandleTestConsoleException(ex);
            _btnTestSend.Enabled = true;
            _btnTestCancel.Enabled = false;
            _lblTestStatus.Text = "Failed before sending. See the System Logs tab for details.";
            return;
        }

        var responseBuilder = new StringBuilder();
        bool hasThinkingOutput = false;
        Exception? capturedException = null;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int tokenCount = 0;
        int keepAliveCount = 0;
        var streamDiagnostics = new TestConsoleStreamDiagnostics();

        try
        {
            await foreach (TestConsoleToken token in StreamChatAsync(upstreamModel, upstreamUrl, mapping, requestBody, streamDiagnostics, ct))
            {
                if (token.Text == TestConsoleKeepAliveMarker)
                {
                    keepAliveCount++;
                    _stats.IncrementSseKeepAlive(mapping.ProxyName);
                    continue;
                }

                tokenCount++;
                AppendTestConsoleToken(token, responseBuilder, ref hasThinkingOutput);
            }

            sw.Stop();
            if (tokenCount == 0 && streamDiagnostics.HasDiagnostics)
            {
                string diagnosticText = streamDiagnostics.BuildEmptyResponseMessage(keepAliveCount);
                _txtTestResponse.AppendText(diagnosticText);
                responseBuilder.Append(diagnosticText);
            }

            _lblTestStatus.Text = tokenCount == 0
                ? $"Done in {sw.Elapsed.TotalSeconds:F2}s but no visible tokens were received from the upstream."
                : $"Done in {sw.Elapsed.TotalSeconds:F2}s ({tokenCount} chunks).";
        }
        catch (OperationCanceledException ocEx)
        {
            sw.Stop();
            log.Status = RequestStatus.Cancelled;
            log.ErrorMessage = "Cancelled by user.";
            capturedException = ocEx;
            _lblTestStatus.Text = "Cancelled.";
        }
        catch (Exception ex)
        {
            sw.Stop();
            log.Status = RequestStatus.Error;
            log.ErrorMessage = $"{ex.GetType().Name}: {ex.Message}";
            capturedException = ex;
            HandleTestConsoleException(ex);
        }
        finally
        {
            log.DurationMs = sw.Elapsed.TotalMilliseconds;
            // Prefer the upstream usage block (prompt/completion/reasoning/cached) when the
            // provider reports it; otherwise fall back to the streamed chunk count so the
            // completion column still reflects activity.
            if (streamDiagnostics.HasUsage)
            {
                log.PromptTokens = streamDiagnostics.PromptTokens;
                log.CompletionTokens = streamDiagnostics.CompletionTokens;
                log.ReasoningTokens = streamDiagnostics.ReasoningTokens;
                log.CachedPromptTokens = streamDiagnostics.CachedPromptTokens;
            }
            else
            {
                log.CompletionTokens = tokenCount;
            }
            string responseText = responseBuilder.ToString();
            log.ResponseBytes = Encoding.UTF8.GetByteCount(responseText);
            if (_settings.CollectResponseDetails)
                log.ResponseBody = responseText;
            if (log.DurationMs > 0)
                log.TokensPerSecond = tokenCount / (log.DurationMs / 1000.0);

            // AddLog is thread-safe and may hit SQLite; keep the UI thread free of disk I/O.
            RequestLog logToStore = log;
            Exception? exceptionToStore = capturedException;
            _ = Task.Run(() => _stats.AddLog(logToStore, exceptionToStore));

            _btnTestSend.Enabled = true;
            _btnTestCancel.Enabled = false;
            _testSendCts?.Dispose();
            _testSendCts = null;
        }
    }

    private void TxtTestPrompt_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode != Keys.Enter || e.Shift)
            return;

        e.SuppressKeyPress = true;

        if (_btnTestSend.Enabled)
            BtnTestSend_Click(_btnTestSend, EventArgs.Empty);
    }

    private void CmbTestModel_SelectedIndexChanged(object? sender, EventArgs e)
    {
        ApplySelectedTestModelDefaults();
    }

    private void ApplySelectedTestModelDefaults()
    {
        string model = _cmbTestModel.SelectedItem?.ToString() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(model))
            return;

        if (!_testProxyNameToMapping.TryGetValue(model, out ModelMapping? mapping))
            return;

        _nudTestTemp.Value = ClampDecimal(mapping.Temperature, _nudTestTemp.Minimum, _nudTestTemp.Maximum, _nudTestTemp.Value);
        _nudTestTemp.Enabled = mapping.TemperaturePriority != SamplingPriority.Provider;
        _nudTestRepeatPenalty.Value = ClampDecimal(
            mapping.RepeatPenalty,
            _nudTestRepeatPenalty.Minimum,
            _nudTestRepeatPenalty.Maximum,
            _nudTestRepeatPenalty.Value);
        _nudTestRepeatPenalty.Enabled = mapping.RepeatPenaltyPriority != SamplingPriority.Provider;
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

    private void AppendTestConsoleToken(
        TestConsoleToken token,
        StringBuilder responseBuilder,
        ref bool hasThinkingOutput)
    {
        if (token.IsThinking)
        {
            if (!hasThinkingOutput)
            {
                AppendTestConsoleText("[Thinking]\r\n");
                responseBuilder.Append("[Thinking]\r\n");
                hasThinkingOutput = true;
            }

            AppendTestConsoleText(token.Text);
            responseBuilder.Append(token.Text);
            return;
        }

        AppendTestConsoleText(token.Text);
        responseBuilder.Append(token.Text);
    }

    private void AppendTestConsoleText(string text)
    {
        _txtTestResponse.AppendText(text);
    }

    private void BtnTestCancel_Click(object? sender, EventArgs e)
    {
        if (_testSendCts is { IsCancellationRequested: false })
        {
            _lblTestStatus.Text = "Cancelling\u2026";
            _testSendCts.Cancel();
        }
    }

    private void HandleTestConsoleException(Exception ex)
    {
        if (System.Diagnostics.Debugger.IsAttached)
            System.Diagnostics.Debugger.BreakForUserUnhandledException(ex);

        System.Diagnostics.Debug.WriteLine($"[TestConsole] {ex}");

        _lblTestStatus.Text = $"Error: {ex.GetType().Name}: {ex.Message}";
        _txtTestResponse.AppendText($"\r\n\r\n[ERROR] {ex.GetType().FullName}: {ex.Message}\r\n{ex}");

        MessageBox.Show(
            $"{ex.GetType().FullName}: {ex.Message}\r\n\r\n{ex.StackTrace}",
            "Test Console Error",
            MessageBoxButtons.OK,
            MessageBoxIcon.Error);
    }

    /// <summary>
    /// Streams tokens from the upstream /v1/chat/completions endpoint using SSE,
    /// yielding each content delta as it arrives.
    /// </summary>
    private async IAsyncEnumerable<TestConsoleToken> StreamChatAsync(
        string model,
        string? upstreamUrl,
        ModelMapping? mapping,
        string requestBodyJson,
        TestConsoleStreamDiagnostics diagnostics,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(upstreamUrl))
        {
            yield return new TestConsoleToken("[ERROR: No upstream URL configured for this model]", IsThinking: false);
            yield break;
        }

        int timeout = mapping is { UpstreamTimeoutSeconds: > 0 } ? mapping.UpstreamTimeoutSeconds : 300;

        // Build the absolute request URI via the shared helper rather than HttpClient.BaseAddress.
        // A root-relative request URI ("/v1/chat/completions") combined with BaseAddress would
        // discard any path segment already present in upstreamUrl (e.g. ".../compatible-mode/v1"),
        // and naive concatenation can duplicate a trailing "/v1" segment - both cause a 404.
        Uri requestUri = UpstreamUriHelper.BuildRequestUri(upstreamUrl, "v1/chat/completions");

        using var reqMsg = new HttpRequestMessage(HttpMethod.Post, requestUri)
        {
            Content = new StringContent(requestBodyJson, Encoding.UTF8, "application/json"),
        };
        reqMsg.Headers.Accept.ParseAdd("text/event-stream");
        string? effectiveApiKey = mapping is null ? null : _settings.ResolveApiKey(mapping);
        if (!string.IsNullOrWhiteSpace(effectiveApiKey))
            reqMsg.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", effectiveApiKey.Trim());

        // Overall request-level timeout so a stalled upstream cannot hang the UI forever.
        using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        requestCts.CancelAfter(TimeSpan.FromSeconds(timeout));

        System.Diagnostics.Debug.WriteLine(
            $"[TestConsole] POST {requestUri} model={model}");

        HttpResponseMessage resp = await SendTestConsoleRequestAsync(_testConsoleClient, reqMsg, timeout, ct, requestCts.Token);

        using (resp)
        {
            string? contentType = resp.Content.Headers.ContentType?.MediaType;
            System.Diagnostics.Debug.WriteLine(
                $"[TestConsole] <- HTTP {(int)resp.StatusCode} {resp.ReasonPhrase} content-type={contentType}");

            if (!resp.IsSuccessStatusCode)
            {
                string body = await resp.Content.ReadAsStringAsync(requestCts.Token);
                throw new InvalidOperationException(
                    $"Upstream returned {(int)resp.StatusCode} {resp.ReasonPhrase}: {body}");
            }

            bool isSse = contentType != null
                && contentType.Contains("event-stream", StringComparison.OrdinalIgnoreCase);

            if (!isSse)
            {
                // Upstream ignored stream=true (or returned an error/JSON body).
                // Parse it as a non-streaming chat completion if possible so the
                // visible response box shows the assistant message instead of raw JSON.
                string body = await resp.Content.ReadAsStringAsync(requestCts.Token);

                // The non-streaming body carries the same usage block as the terminal stream
                // chunk; capture it so token stats are populated on this path too.
                bool parsedNonStream = TryParseJsonDocument(body, out JsonDocument? nonStreamDoc);
                if (parsedNonStream && nonStreamDoc is not null)
                    using (nonStreamDoc)
                        diagnostics.RecordUsage(nonStreamDoc.RootElement);

                List<TestConsoleToken>? extracted = TryExtractNonStreamingTokens(body);
                if (extracted is { Count: > 0 })
                {
                    foreach (TestConsoleToken token in extracted)
                        yield return token;

                    yield break;
                }

                yield return new TestConsoleToken(
                    $"[Upstream returned non-streaming {contentType ?? "response"}]\r\n{body}",
                    IsThinking: false);
                yield break;
            }

            using var responseStream = await resp.Content.ReadAsStreamAsync(requestCts.Token);
            using var reader = new System.IO.StreamReader(responseStream);

            // Per-read inactivity timeout: if no bytes arrive for this long, fail.
            TimeSpan inactivityTimeout = TimeSpan.FromSeconds(Math.Max(30, timeout / 4));
            bool enableKeepAlive = _settings.EnableSseKeepAlive && (mapping?.EnableSseKeepAlive ?? true);
            TimeSpan keepAliveInterval = AppSettings.SseKeepAliveInterval(_settings.SseKeepAliveIntervalSeconds);

            while (true)
            {
                ct.ThrowIfCancellationRequested();

                Task<string?> readTask = reader.ReadLineAsync(requestCts.Token).AsTask();
                DateTime readStartedUtc = DateTime.UtcNow;
                DateTime nextKeepAliveUtc = readStartedUtc.Add(keepAliveInterval);

                while (!readTask.IsCompleted)
                {
                    TimeSpan elapsed = DateTime.UtcNow - readStartedUtc;
                    TimeSpan untilTimeout = inactivityTimeout - elapsed;
                    if (untilTimeout <= TimeSpan.Zero)
                    {
                        throw new TimeoutException(
                            $"No data received from upstream for {inactivityTimeout.TotalSeconds:F0}s. Aborting.");
                    }

                    TimeSpan delay = untilTimeout;
                    if (enableKeepAlive)
                    {
                        TimeSpan untilKeepAlive = nextKeepAliveUtc - DateTime.UtcNow;
                        if (untilKeepAlive < TimeSpan.Zero)
                            untilKeepAlive = TimeSpan.Zero;

                        delay = untilKeepAlive < delay ? untilKeepAlive : delay;
                    }

                    // Cancel the delay timer as soon as the read wins; otherwise every keep-alive
                    // tick leaves a live timer rooted until the request ends.
                    using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(requestCts.Token);
                    Task delayTask = Task.Delay(delay, delayCts.Token);
                    Task completed = await Task.WhenAny(readTask, delayTask);
                    await delayCts.CancelAsync();
                    if (completed == readTask)
                        break;

                    if (enableKeepAlive && DateTime.UtcNow >= nextKeepAliveUtc)
                    {
                        yield return new TestConsoleToken(TestConsoleKeepAliveMarker, IsThinking: false);
                        nextKeepAliveUtc = DateTime.UtcNow.Add(keepAliveInterval);
                    }
                }

                string? line = await readTask;

                if (line is null)
                {
                    System.Diagnostics.Debug.WriteLine("[TestConsole] stream ended without [DONE]");
                    yield break;
                }

                if (string.IsNullOrWhiteSpace(line))
                    continue;

                if (!line.StartsWith("data:", StringComparison.Ordinal))
                    continue;

                string data = line["data:".Length..].Trim();
                diagnostics.RecordData(data);

                if (data == "[DONE]")
                {
                    diagnostics.MarkDone();
                    yield break;
                }

                if (!TryParseJsonDocument(data, out JsonDocument? doc))
                {
                    diagnostics.RecordParseFailure(data);
                    continue;
                }

                if (doc is null)
                    continue;

                using JsonDocument parsed = doc;
                JsonElement root = parsed.RootElement;

                diagnostics.RecordUsage(root);

                if (TryExtractSseError(root, out string errorMessage))
                {
                    yield return new TestConsoleToken(
                        $"[Upstream stream error]\r\n{errorMessage}",
                        IsThinking: false);
                    yield break;
                }

                if (!root.TryGetProperty("choices", out JsonElement choices))
                {
                    foreach (TestConsoleToken token in ExtractTokensFromElement(root))
                        yield return token;

                    continue;
                }

                bool yieldedAnyChoiceToken = false;

                foreach (JsonElement choice in choices.EnumerateArray())
                {
                    if (choice.TryGetProperty("delta", out JsonElement delta))
                    {
                        foreach (TestConsoleToken token in ExtractTokensFromElement(delta))
                        {
                            yieldedAnyChoiceToken = true;
                            yield return token;
                        }
                    }

                    if (choice.TryGetProperty("message", out JsonElement message))
                    {
                        foreach (TestConsoleToken token in ExtractTokensFromElement(message))
                        {
                            yieldedAnyChoiceToken = true;
                            yield return token;
                        }
                    }

                    foreach (TestConsoleToken token in ExtractTokensFromElement(choice))
                    {
                        yieldedAnyChoiceToken = true;
                        yield return token;
                    }
                }

                if (!yieldedAnyChoiceToken)
                    diagnostics.RecordIgnoredChunk(data);
            }
        }
    }

    private static IEnumerable<TestConsoleToken> ExtractTokensFromElement(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            yield break;

        foreach (string propertyName in new[] { "reasoning_content", "reasoning", "reasoning_text" })
        {
            if (TryGetStringProperty(element, propertyName, out string? thinking))
                yield return new TestConsoleToken(thinking, IsThinking: true);
        }

        foreach (string propertyName in new[] { "content", "text", "response", "output_text" })
        {
            if (TryGetStringProperty(element, propertyName, out string? answer))
                yield return new TestConsoleToken(answer, IsThinking: false);
        }
    }

    private static bool TryGetStringProperty(JsonElement element, string propertyName, out string value)
    {
        value = string.Empty;
        if (!element.TryGetProperty(propertyName, out JsonElement property))
            return false;

        if (property.ValueKind != JsonValueKind.String)
            return false;

        string? text = property.GetString();
        if (string.IsNullOrEmpty(text))
            return false;

        value = text;
        return true;
    }

    private static async Task<HttpResponseMessage> SendTestConsoleRequestAsync(
        HttpClient client,
        HttpRequestMessage request,
        int timeoutSeconds,
        CancellationToken userCancellationToken,
        CancellationToken requestCancellationToken)
    {
        try
        {
            return await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                requestCancellationToken);
        }
        catch (TaskCanceledException) when (!userCancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Upstream did not respond within {timeoutSeconds}s while sending the request.");
        }
    }

    private static bool TryParseJsonDocument(string json, out JsonDocument? document)
    {
        try
        {
            document = JsonDocument.Parse(json);
            return true;
        }
        catch (JsonException)
        {
            document = null;
            return false;
        }
    }

    private static bool TryExtractSseError(JsonElement root, out string message)
    {
        message = string.Empty;

        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("error", out JsonElement error))
            return false;

        if (error.ValueKind == JsonValueKind.String)
        {
            message = error.GetString() ?? string.Empty;
            return !string.IsNullOrWhiteSpace(message);
        }

        if (error.ValueKind != JsonValueKind.Object)
        {
            message = error.ToString();
            return !string.IsNullOrWhiteSpace(message);
        }

        string? code = error.TryGetProperty("code", out JsonElement codeElement)
            ? codeElement.ToString()
            : null;
        string? type = error.TryGetProperty("type", out JsonElement typeElement)
            ? typeElement.ToString()
            : null;
        string? detail = error.TryGetProperty("message", out JsonElement messageElement)
            ? messageElement.GetString()
            : error.ToString();

        List<string> parts = [];
        if (!string.IsNullOrWhiteSpace(code))
            parts.Add($"code={code}");
        if (!string.IsNullOrWhiteSpace(type))
            parts.Add($"type={type}");
        if (!string.IsNullOrWhiteSpace(detail))
            parts.Add(detail);

        message = parts.Count == 0 ? error.ToString() : string.Join("; ", parts);
        return !string.IsNullOrWhiteSpace(message);
    }

    private void BtnTestClear_Click(object? sender, EventArgs e)
    {
        _txtTestPrompt.Clear();
        _txtTestResponse.Clear();
        _lblTestStatus.Text = "Ready.";
    }

    /// <summary>
    /// Attempts to extract assistant thinking and answer text from a non-streaming
    /// /v1/chat/completions response body. Returns null if the JSON doesn't match that shape.
    /// </summary>
    private static List<TestConsoleToken>? TryExtractNonStreamingTokens(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;

        JsonDocument doc;
        try { doc = JsonDocument.Parse(body); }
        catch (JsonException) { return null; }

        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("choices", out JsonElement choices)
                || choices.ValueKind != JsonValueKind.Array
                || choices.GetArrayLength() == 0)
            {
                return null;
            }

            List<TestConsoleToken> tokens = [];
            foreach (JsonElement choice in choices.EnumerateArray())
            {
                if (choice.TryGetProperty("message", out JsonElement message))
                    tokens.AddRange(ExtractTokensFromElement(message));

                tokens.AddRange(ExtractTokensFromElement(choice));
            }

            return tokens.Count > 0 ? tokens : null;
        }
    }

    private readonly record struct TestConsoleToken(string Text, bool IsThinking);

    private sealed class TestConsoleStreamDiagnostics
    {
        private const int MaxSampleLength = 1200;

        private string? _firstData;
        private string? _lastData;
        private string? _firstParseFailure;
        private string? _firstIgnoredChunk;

        public int DataLineCount { get; private set; }
        public bool SawDone { get; private set; }
        public bool HasDiagnostics => DataLineCount > 0 || _firstParseFailure is not null || _firstIgnoredChunk is not null;

        /// <summary>True once a usage block was observed in the stream (token counts are valid).</summary>
        public bool HasUsage { get; private set; }
        public int PromptTokens { get; private set; }
        public int CompletionTokens { get; private set; }
        public int ReasoningTokens { get; private set; }
        public int CachedPromptTokens { get; private set; }

        public void RecordData(string data)
        {
            DataLineCount++;
            _firstData ??= TrimSample(data);
            _lastData = TrimSample(data);
        }

        /// <summary>
        /// Reads the OpenAI <c>usage</c> block from a stream chunk (when present) so token
        /// stats can be surfaced in the request log. Updates the last non-zero values seen,
        /// since usage is reported on the terminal chunk.
        /// </summary>
        public void RecordUsage(JsonElement root)
        {
            if (!root.TryGetProperty("usage", out JsonElement usage) || usage.ValueKind != JsonValueKind.Object)
                return;

            if (usage.TryGetProperty("prompt_tokens", out JsonElement pt) && pt.ValueKind == JsonValueKind.Number)
                PromptTokens = pt.GetInt32();
            if (usage.TryGetProperty("completion_tokens", out JsonElement ct) && ct.ValueKind == JsonValueKind.Number)
                CompletionTokens = ct.GetInt32();

            if (usage.TryGetProperty("completion_tokens_details", out JsonElement details)
                && details.ValueKind == JsonValueKind.Object
                && details.TryGetProperty("reasoning_tokens", out JsonElement rt)
                && rt.ValueKind == JsonValueKind.Number)
            {
                ReasoningTokens = rt.GetInt32();
            }

            if (usage.TryGetProperty("prompt_tokens_details", out JsonElement promptDetails)
                && promptDetails.ValueKind == JsonValueKind.Object
                && promptDetails.TryGetProperty("cached_tokens", out JsonElement cached)
                && cached.ValueKind == JsonValueKind.Number)
            {
                CachedPromptTokens = cached.GetInt32();
            }

            HasUsage = true;
        }

        public void MarkDone() => SawDone = true;

        public void RecordParseFailure(string data) => _firstParseFailure ??= TrimSample(data);

        public void RecordIgnoredChunk(string data) => _firstIgnoredChunk ??= TrimSample(data);

        public string BuildEmptyResponseMessage(int keepAliveCount)
        {
            var sb = new StringBuilder();
            sb.AppendLine("[No visible assistant text was extracted from the upstream stream.]");
            sb.AppendLine($"SSE data lines: {DataLineCount:N0}; keep-alives while waiting: {keepAliveCount:N0}; saw [DONE]: {SawDone}");

            if (_firstParseFailure is not null)
                sb.AppendLine($"First unparsable data line: {_firstParseFailure}");

            if (_firstIgnoredChunk is not null)
                sb.AppendLine($"First parsed chunk without text fields: {_firstIgnoredChunk}");

            if (_firstData is not null)
                sb.AppendLine($"First data line: {_firstData}");

            if (_lastData is not null && !string.Equals(_lastData, _firstData, StringComparison.Ordinal))
                sb.AppendLine($"Last data line: {_lastData}");

            return sb.ToString();
        }

        private static string TrimSample(string value)
        {
            if (value.Length <= MaxSampleLength)
                return value;

            return value[..MaxSampleLength] + "…";
        }
    }
}
