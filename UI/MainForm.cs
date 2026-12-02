using VoiceOnly.Audio;
using VoiceOnly.Localization;

namespace VoiceOnly.UI;

/// <summary>
/// Displays the primary single-button speech isolation interface, Auto Start toggle,
/// live CPU/GPU/status indicators, and concise milestone log box.
/// </summary>
internal sealed class MainForm : Form
{
    const bool IsLogEnabled = true;

    enum UiRunState
    {
        Ready,
        Preparing,
        Running,
        Error
    }

    readonly RealtimeAudioBridgeService _bridge = new();
    readonly HardwareMonitor _hardwareMonitor = new();
    readonly ToggleSwitchControl _autoStartToggle = new();
    readonly NeonFrameButton _mainButton = new();
    readonly Label _cpuLabel = new();
    readonly Label _gpuLabel = new();
    readonly Label _statusLabel = new();
    readonly TextBox _logBox = new();
    readonly System.Windows.Forms.Timer _telemetryTimer = new();

    UiRunState _uiState = UiRunState.Preparing;
    bool _suppressToggleSave;
    bool _isTransitioning;
    string _lastLoggedMessage = string.Empty;
    string _knownEndpointGuid = string.Empty;
    int _deviceCheckCounter;

    /// <summary>Constructs the main window layout and subscribes to localization and telemetry events.</summary>
    public MainForm()
    {
        BackColor = Color.FromArgb(24, 26, 30);
        ForeColor = Color.FromArgb(232, 236, 242);
        Font = new Font("Segoe UI", 9.5f, FontStyle.Regular, GraphicsUnit.Point);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(428, 368);
        MinimumSize = new Size(400, 350);

        TryApplyWindowIcon();
        BuildLayout();

        _suppressToggleSave = true;
        _autoStartToggle.Checked = Settings.AutoStart.Value;
        _suppressToggleSave = false;

        ApplyLocalizedTexts();
        LocManager.LanguageChanged += OnLanguageChanged;

        _telemetryTimer.Interval = 1000;
        _telemetryTimer.Tick += OnTelemetryTick;
        _telemetryTimer.Start();
    }

    void TryApplyWindowIcon()
    {
        try
        {
            if (File.Exists(ThisExePath))
                Icon = Icon.ExtractAssociatedIcon(ThisExePath);
        }
        catch (Exception ex)
        {
            Log($"Window icon extraction skipped; detail={ex.Message}", isRun: IsLogEnabled);
        }
    }

    void BuildLayout()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            Padding = new Padding(18, 14, 18, 16),
            BackColor = BackColor
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 34f));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 58f));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 34f));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 42f));

        // Row 0: Auto Start toggle
        var topBar = new Panel { Dock = DockStyle.Fill, BackColor = BackColor };
        _autoStartToggle.Dock = DockStyle.Left;
        _autoStartToggle.Width = 220;
        _autoStartToggle.CheckedChanged += OnAutoStartCheckedChanged;
        topBar.Controls.Add(_autoStartToggle);
        root.Controls.Add(topBar, 0, 0);

        // Row 1: Large Neon Inner-Frame Action Button
        _mainButton.Dock = DockStyle.Fill;
        _mainButton.Margin = new Padding(0, 6, 0, 8);
        _mainButton.Click += OnMainButtonClick;
        root.Controls.Add(_mainButton, 0, 1);

        // Row 2: CPU, GPU, and State telemetry bar
        var metricsBar = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 1,
            Margin = new Padding(2, 0, 2, 6),
            BackColor = BackColor
        };
        metricsBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 28f));
        metricsBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 26f));
        metricsBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46f));

        ConfigureMetricLabel(_cpuLabel, ContentAlignment.MiddleLeft);
        ConfigureMetricLabel(_gpuLabel, ContentAlignment.MiddleCenter);
        ConfigureMetricLabel(_statusLabel, ContentAlignment.MiddleRight);
        _statusLabel.Font = new Font("Segoe UI Semibold", 9.5f, FontStyle.Bold, GraphicsUnit.Point);

        metricsBar.Controls.Add(_cpuLabel, 0, 0);
        metricsBar.Controls.Add(_gpuLabel, 1, 0);
        metricsBar.Controls.Add(_statusLabel, 2, 0);
        root.Controls.Add(metricsBar, 0, 2);

        // Row 3: Compact user-facing status log textbox
        var logContainer = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(8, 6, 8, 6),
            BackColor = Color.FromArgb(17, 19, 23)
        };
        logContainer.Paint += (_, pe) =>
        {
            using var pen = new Pen(Color.FromArgb(52, 57, 66), 1f);
            pe.Graphics.DrawRectangle(pen, 0, 0, logContainer.Width - 1, logContainer.Height - 1);
        };

        _logBox.Multiline = true;
        _logBox.ReadOnly = true;
        _logBox.BorderStyle = BorderStyle.None;
        _logBox.ScrollBars = ScrollBars.Vertical;
        _logBox.BackColor = Color.FromArgb(17, 19, 23);
        _logBox.ForeColor = Color.FromArgb(186, 194, 206);
        _logBox.Font = new Font("Consolas", 9f, FontStyle.Regular, GraphicsUnit.Point);
        _logBox.Dock = DockStyle.Fill;
        _logBox.TabStop = false;

        logContainer.Controls.Add(_logBox);
        root.Controls.Add(logContainer, 0, 3);

        Controls.Add(root);
    }

    static void ConfigureMetricLabel(Label label, ContentAlignment alignment)
    {
        label.Dock = DockStyle.Fill;
        label.TextAlign = alignment;
        label.ForeColor = Color.FromArgb(195, 202, 214);
        label.AutoEllipsis = true;
    }

    /// <inheritdoc />
    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);

        if (Settings.AutoStart.Value)
        {
            await StartEngineFlowAsync();
        }
        else
        {
            ApplyUiState(UiRunState.Ready);
        }
    }

    async void OnMainButtonClick(object? sender, EventArgs e)
    {
        if (_isTransitioning)
            return;

        if (_bridge.IsRunning)
        {
            var stopResult = RunSafely(() => _bridge.StopFiltering(), operationName: "UserStopFiltering");
            if (!stopResult.Succeeded)
                return;

            if (_autoStartToggle.Checked)
            {
                Close();
                return;
            }

            AppendUserStatus(Strings.LogStoppedReady);
            ApplyUiState(UiRunState.Ready);
            return;
        }

        await StartEngineFlowAsync();
    }

    void OnAutoStartCheckedChanged(object? sender, EventArgs e)
    {
        if (_suppressToggleSave)
            return;

        Settings.AutoStart.Value = _autoStartToggle.Checked;
        ApplicationServices.SaveSettings();
    }

    async Task StartEngineFlowAsync()
    {
        if (_isTransitioning)
            return;

        _isTransitioning = true;
        ApplyUiState(UiRunState.Preparing);

        try
        {
            var startOutcome = await RunSafelyAsync(
                async token =>
                {
                    await _bridge.StartFilteringAsync(AppendUserStatusThreadSafe, token).ConfigureAwait(false);
                    var ep = EndpointSetupService.GetDefaultRenderEndpoint();
                    _knownEndpointGuid = ep.EndpointGuid;
                },
                operationName: "StartSpeechIsolationFlow");

            if (IsDisposed)
                return;

            if (startOutcome.Succeeded)
            {
                ApplyUiState(UiRunState.Running);
            }
            else
            {
                string detail = startOutcome.Error is InvalidOperationException ioe && !string.IsNullOrWhiteSpace(ioe.Message)
                    ? ioe.Message
                    : Strings.LogErrorStartupFailed;
                AppendUserStatus(detail);
                ApplyUiState(UiRunState.Error);
            }
        }
        finally
        {
            _isTransitioning = false;
        }
    }

    async void OnTelemetryTick(object? sender, EventArgs e)
    {
        var (cpu, gpu) = _hardwareMonitor.SampleUsage(_bridge.IsRunning && _bridge.IsUsingGpu);
        _cpuLabel.Text = string.Format(Strings.CpuFormat, cpu);
        _gpuLabel.Text = string.Format(Strings.GpuFormat, gpu);

        if (!_bridge.IsRunning || _isTransitioning)
            return;

        if (++_deviceCheckCounter < 3)
            return;
        _deviceCheckCounter = 0;

        try
        {
            var currentEp = EndpointSetupService.GetDefaultRenderEndpoint();
            if (!string.IsNullOrEmpty(_knownEndpointGuid) &&
                !string.Equals(currentEp.EndpointGuid, _knownEndpointGuid, StringComparison.OrdinalIgnoreCase))
            {
                _knownEndpointGuid = currentEp.EndpointGuid;
                AppendUserStatus(string.Format(Strings.LogDeviceSwitched, currentEp.FriendlyName));
                await StartEngineFlowAsync();
            }
        }
        catch (Exception ex)
        {
            Log($"Default endpoint poll notice: {ex.Message}", isRun: IsLogEnabled);
        }
    }

    void ApplyUiState(UiRunState state)
    {
        _uiState = state;

        switch (state)
        {
            case UiRunState.Preparing:
                _mainButton.Enabled = false;
                _mainButton.NeonActive = false;
                _mainButton.Text = Strings.ButtonStarting;
                _statusLabel.Text = string.Format(Strings.StatusPrefix, Strings.StatePreparing);
                _statusLabel.ForeColor = Color.FromArgb(228, 195, 98);
                break;

            case UiRunState.Running:
                _mainButton.Enabled = true;
                _mainButton.NeonActive = true;
                _mainButton.Text = Strings.ButtonStop;
                _statusLabel.Text = string.Format(Strings.StatusPrefix, Strings.StateRunning);
                _statusLabel.ForeColor = Color.FromArgb(78, 255, 136);
                break;

            case UiRunState.Error:
                _mainButton.Enabled = true;
                _mainButton.NeonActive = true;
                _mainButton.Text = Strings.ButtonStart;
                _statusLabel.Text = string.Format(Strings.StatusPrefix, Strings.StateError);
                _statusLabel.ForeColor = Color.FromArgb(255, 108, 108);
                break;

            case UiRunState.Ready:
            default:
                _mainButton.Enabled = true;
                _mainButton.NeonActive = true;
                _mainButton.Text = Strings.ButtonStart;
                _statusLabel.Text = string.Format(Strings.StatusPrefix, Strings.StateReady);
                _statusLabel.ForeColor = Color.FromArgb(165, 215, 185);
                break;
        }
    }

    void ApplyLocalizedTexts()
    {
        Text = Strings.AppTitle;
        _autoStartToggle.Text = Strings.ToggleAutoStart;
        var (cpu, gpu) = _hardwareMonitor.SampleUsage(_bridge.IsRunning && _bridge.IsUsingGpu);
        _cpuLabel.Text = string.Format(Strings.CpuFormat, cpu);
        _gpuLabel.Text = string.Format(Strings.GpuFormat, gpu);
        ApplyUiState(_uiState);
    }

    void OnLanguageChanged()
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            BeginInvoke(ApplyLocalizedTexts);
            return;
        }
        ApplyLocalizedTexts();
    }

    void AppendUserStatusThreadSafe(string message)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            BeginInvoke(() => AppendUserStatus(message));
            return;
        }
        AppendUserStatus(message);
    }

    void AppendUserStatus(string message)
    {
        if (string.IsNullOrWhiteSpace(message) || string.Equals(message, _lastLoggedMessage, StringComparison.Ordinal))
            return;

        _lastLoggedMessage = message;
        string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        if (_logBox.TextLength == 0)
            _logBox.Text = line;
        else
            _logBox.AppendText(Environment.NewLine + line);

        _logBox.SelectionStart = _logBox.TextLength;
        _logBox.ScrollToCaret();
    }

    /// <inheritdoc />
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _telemetryTimer.Stop();
        LocManager.LanguageChanged -= OnLanguageChanged;
        RunSafely(() => _bridge.Dispose(), operationName: "MainFormDisposeBridge");
        base.OnFormClosing(e);
    }
}
