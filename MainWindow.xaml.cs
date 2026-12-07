using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using UniCastPC.Models;
using UniCastPC.Services;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;

namespace UniCastPC;

public partial class MainWindow : Window
{
    private readonly AppConfig _config;
    private readonly DisplayConfigService _displayConfig;
    private readonly MiracastDiscoveryService _discovery;
    private readonly MiracastConnectionService _connection;
    private readonly SystemDiagnosticsService _diagnostics;
    private readonly Action<TrayIconState, string, bool> _onTrayStateChanged;
    private readonly Action _onOpenWizardRequested;
    private readonly Action _onQuitRequested;

    private readonly ObservableCollection<WirelessDisplayDevice> _visibleDevices = new();
    private readonly List<WirelessDisplayDevice> _allDiscoveredDevices = new();
    private readonly DispatcherTimer _statusPollTimer;

    private CancellationTokenSource? _activeOpCts;
    private CancellationTokenSource? _scanCts;
    private bool _isConnecting;
    private bool _isConnected;
    private bool _allowExit;
    private string _lastAudioName = "System Default";
    private string _readinessHint = "Universal Smart TV Mirroring";

    public MainWindow(
        AppConfig config,
        DisplayConfigService displayConfig,
        MiracastDiscoveryService discovery,
        MiracastConnectionService connection,
        SystemDiagnosticsService diagnostics,
        Action<TrayIconState, string, bool> onTrayStateChanged,
        Action onOpenWizardRequested,
        Action onQuitRequested)
    {
        InitializeComponent();

        _config = config;
        _displayConfig = displayConfig;
        _discovery = discovery;
        _connection = connection;
        _diagnostics = diagnostics;
        _onTrayStateChanged = onTrayStateChanged;
        _onOpenWizardRequested = onOpenWizardRequested;
        _onQuitRequested = onQuitRequested;

        DeviceListBox.ItemsSource = _visibleDevices;

        _statusPollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _statusPollTimer.Tick += async (_, _) => await RefreshLiveConnectionStateAsync();

        _connection.ExternalDisconnectDetected += reason =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                _isConnected = false;
                if (!_isConnecting)
                {
                    StatusDetailText.Text = $"Disconnected ({reason}) — ready";
                    UpdateUiForState();
                }
            });
        };

        SystemEvents.DisplaySettingsChanged += OnSystemDisplaySettingsChanged;
    }

    public async Task InitializeAsync(bool forceScan, bool forceConnect, bool forceDisconnect)
    {
        var readiness = await _diagnostics.CheckReadinessAsync();
        _lastAudioName = readiness.DefaultAudioOutput;
        _readinessHint = readiness.Summary;

        RefreshBadgesAndLabels();
        await RefreshLiveConnectionStateAsync();
        _statusPollTimer.Start();

        if (forceDisconnect)
        {
            ShowControlView();
            await DisconnectNowAsync();
            return;
        }

        if (forceScan || !_config.HasSavedDevice)
        {
            OpenScanView();
            return;
        }

        ShowControlView();

        if (!_isConnected && (forceConnect || _config.AutoConnectOnLaunch))
        {
            await ConnectNowAsync();
        }
    }

    public async Task ReloadConfigAndConnectAsync(bool connectImmediately)
    {
        RefreshBadgesAndLabels();
        ShowControlView();
        await RefreshLiveConnectionStateAsync();
        if (connectImmediately && !_isConnected && !_isConnecting && _config.HasSavedDevice)
        {
            await ConnectNowAsync();
        }
    }

    public void ShowNearTray()
    {
        var workArea = SystemParameters.WorkArea;
        if (!IsVisible)
        {
            Left = workArea.Right - Width - 8;
            Top = workArea.Bottom - 310;
            Show();
            UpdateLayout();
            Left = Math.Max(workArea.Left + 8, workArea.Right - ActualWidth - 8);
            Top = Math.Max(workArea.Top + 8, workArea.Bottom - ActualHeight - 8);
        }

        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    public void HandleSecondLaunchWake()
    {
        if (!_config.HasSavedDevice)
        {
            OpenScanView();
            return;
        }

        ShowControlView();
        if (!_isConnected && !_isConnecting && _config.AutoConnectOnLaunch)
        {
            _ = ConnectNowAsync();
        }
    }

    public void TriggerPrimaryActionFromTray()
    {
        if (!_config.HasSavedDevice)
        {
            ShowNearTray();
            OpenScanView();
            return;
        }

        if (_isConnecting) { _activeOpCts?.Cancel(); return; }
        if (_isConnected) _ = DisconnectNowAsync();
        else _ = ConnectNowAsync();
    }

    public void SetQualityPreset(StreamQualityPreset preset)
    {
        _config.QualityPreset = preset;
        _config.Save();
        RefreshBadgesAndLabels();

        if (_isConnected && _connection.IsGoogleCastActive)
        {
            StatusDetailText.Text = $"Preset updated to {QualityPresets.Get(preset).ShortLabel} — reconnect to apply";
        }
        else if (!_isConnecting)
        {
            _ = RefreshLiveConnectionStateAsync();
        }
    }

    public void SwitchProtocol(DeviceTransport transport)
    {
        if (_config.Transport == transport) return;
        _config.Transport = transport;
        _config.Save();
        RefreshBadgesAndLabels();
        if (!_isConnecting && !_isConnected)
        {
            _ = RefreshLiveConnectionStateAsync();
        }
    }

    public void SetDisplayMode(PreferredDisplayMode mode)
    {
        _config.DisplayMode = mode;
        _config.Save();
        RefreshBadgesAndLabels();

        if (_isConnected && _config.Transport == DeviceTransport.Miracast)
        {
            _displayConfig.ApplyDisplayMode(mode);
            _ = RefreshLiveConnectionStateAsync();
        }
    }

    public void RefreshBadgesAndLabels()
    {
        TransportBadgeText.Text = _config.Transport switch
        {
            DeviceTransport.GoogleCast => "GOOGLE CAST",
            DeviceTransport.Dial => "DIAL",
            _ => "MIRACAST"
        };

        string brand = string.IsNullOrWhiteSpace(_config.Brand)
            ? WirelessDisplayDevice.DetectBrand(_config.DeviceName, null, _config.ModelName, null)
            : _config.Brand;
        SavedBrandText.Text = brand.ToUpperInvariant();
        TvNameText.Text = FormatSavedTvTitle();

        DualProtocolSwitchBar.Visibility = _config.SupportsBothProtocols ? Visibility.Visible : Visibility.Collapsed;
        if (_config.SupportsBothProtocols)
        {
            HighlightPillButton(SwitchToCastBtn, _config.Transport == DeviceTransport.GoogleCast);
            HighlightPillButton(SwitchToMiracastBtn, _config.Transport == DeviceTransport.Miracast);
        }

        QuickPresetBar.Visibility = _config.Transport == DeviceTransport.GoogleCast ? Visibility.Visible : Visibility.Collapsed;
        HighlightPillButton(BtnPreset540, _config.QualityPreset == StreamQualityPreset.UltraFast540p);
        HighlightPillButton(BtnPreset720, _config.QualityPreset == StreamQualityPreset.Balanced720p);
        HighlightPillButton(BtnPreset1080, _config.QualityPreset == StreamQualityPreset.Sharp1080p);

        if (_config.Transport == DeviceTransport.GoogleCast)
        {
            ModeCycleBtn.Content = _config.CaptureSystemAudio ? "Audio: On" : "Audio: Muted";
            ModeCycleBtn.ToolTip = "Toggle PC system audio streaming over Google Cast";
        }
        else
        {
            ModeCycleBtn.Content = $"Mode: {FormatMode(_config.DisplayMode)}";
            ModeCycleBtn.ToolTip = "Cycle Miracast mode (Duplicate / Extend / TV Only)";
        }
    }

    public void OpenScanView()
    {
        ControlView.Visibility = Visibility.Collapsed;
        ScanView.Visibility = Visibility.Visible;
        BackToControlBtn.Visibility = _config.HasSavedDevice ? Visibility.Visible : Visibility.Collapsed;
        ManualEntryPanel.Visibility = Visibility.Collapsed;
        ManualNameBox.Text = _config.DeviceIp ?? _config.DeviceName ?? "";
        _ = RunDiscoveryScanAsync();
    }

    public void PrepareForExit()
    {
        _allowExit = true;
        _statusPollTimer.Stop();
        SystemEvents.DisplaySettingsChanged -= OnSystemDisplaySettingsChanged;
        _scanCts?.Cancel();
        _activeOpCts?.Cancel();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowExit && _config.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        SystemEvents.DisplaySettingsChanged -= OnSystemDisplaySettingsChanged;
        _statusPollTimer.Stop();
        base.OnClosing(e);
    }

    private void ShowControlView()
    {
        _scanCts?.Cancel();
        ScanView.Visibility = Visibility.Collapsed;
        ControlView.Visibility = Visibility.Visible;
        RefreshBadgesAndLabels();
        UpdateUiForState();
    }

    private void OnSystemDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(async () => await RefreshLiveConnectionStateAsync());
    }

    private async Task RefreshLiveConnectionStateAsync()
    {
        bool castActive = _connection.IsGoogleCastActive;
        var miraState = await Task.Run(() => _displayConfig.GetMiracastDisplayStatus());

        bool wasConnected = _isConnected;
        _isConnected = castActive || miraState.IsMiracastActive;

        if (_isConnected && miraState.IsMiracastActive)
        {
            _lastAudioName = await _diagnostics.GetDefaultAudioOutputNameAsync();
        }

        if (!_isConnecting)
        {
            var preset = QualityPresets.Get(_config.QualityPreset);
            if (castActive)
            {
                TvNameText.Text = FormatSavedTvTitle();
                StatusDetailText.Text = _connection.ActiveCastSummary ?? $"Mirroring • {preset.ShortLabel}";
                MetaInfoText.Text = $"{_connection.ActiveEncoderUsed ?? "Low-Latency"} • {_config.DeviceIp}:{_config.DevicePort}";
            }
            else if (miraState.IsMiracastActive)
            {
                TvNameText.Text = miraState.MiracastMonitorName ?? FormatSavedTvTitle();
                StatusDetailText.Text = $"Mirroring active ({miraState.TopologyName} mode)";
                MetaInfoText.Text = $"Miracast • Audio: {_lastAudioName}";
            }
            else if (wasConnected || ControlView.Visibility == Visibility.Visible)
            {
                TvNameText.Text = FormatSavedTvTitle();
                if (wasConnected)
                {
                    StatusDetailText.Text = "Disconnected — ready to mirror";
                }
                else if (string.IsNullOrWhiteSpace(StatusDetailText.Text) || StatusDetailText.Text.StartsWith("Mirroring"))
                {
                    StatusDetailText.Text = "Ready — one click to mirror screen & audio";
                }

                MetaInfoText.Text = _config.Transport == DeviceTransport.GoogleCast && !string.IsNullOrWhiteSpace(_config.DeviceIp)
                    ? $"{preset.ShortLabel} • {_config.DeviceIp}:{_config.DevicePort} • {(_config.CaptureSystemAudio ? "Video + Audio" : "Video")}"
                    : $"{_readinessHint} • {FormatMode(_config.DisplayMode)}";
            }

            UpdateUiForState();
        }
    }

    private void UpdateUiForState()
    {
        if (_isConnecting)
        {
            SetStatusDot("#FBBF24");
            ConnectProgress.Visibility = Visibility.Visible;
            PrimaryActionBtn.Content = "Cancel";
            PrimaryActionBtn.Background = new SolidColorBrush(Color.FromRgb(51, 65, 85));
            _onTrayStateChanged(TrayIconState.Connecting, "Connecting...", false);
        }
        else if (_isConnected)
        {
            SetStatusDot("#34D399");
            ConnectProgress.Visibility = Visibility.Collapsed;
            PrimaryActionBtn.Content = "Disconnect";
            PrimaryActionBtn.Background = (Brush)FindResource("AccentRed");
            _onTrayStateChanged(TrayIconState.Connected, $"Mirroring ({_config.DeviceName})", true);
        }
        else
        {
            SetStatusDot("#64748B");
            ConnectProgress.Visibility = Visibility.Collapsed;
            PrimaryActionBtn.Content = "Connect & Mirror";
            PrimaryActionBtn.Background = (Brush)FindResource("AccentBlue");
            _onTrayStateChanged(TrayIconState.Idle, "Ready", false);
        }
    }

    private string FormatSavedTvTitle()
    {
        if (string.IsNullOrWhiteSpace(_config.DeviceName)) return "No TV Selected";
        string brand = _config.Brand ?? "";
        if (!string.IsNullOrWhiteSpace(brand) &&
            !brand.Equals("Smart TV", StringComparison.OrdinalIgnoreCase) &&
            !brand.Equals("Google TV", StringComparison.OrdinalIgnoreCase) &&
            !_config.DeviceName.Contains(brand, StringComparison.OrdinalIgnoreCase))
        {
            return $"{brand} {_config.DeviceName}";
        }
        return _config.DeviceName;
    }

    private static void HighlightPillButton(System.Windows.Controls.Button btn, bool active)
    {
        btn.Background = (SolidColorBrush)new BrushConverter().ConvertFromString(active ? "#172D4A" : "#162136")!;
        btn.BorderBrush = (SolidColorBrush)new BrushConverter().ConvertFromString(active ? "#38BDF8" : "#2B3C59")!;
        btn.Foreground = (SolidColorBrush)new BrushConverter().ConvertFromString(active ? "#F8FAFC" : "#94A3B8")!;
    }

    private void SetStatusDot(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        StatusDot.Fill = brush;
        StatusDotGlow.Fill = brush;
        StatusDotGlow.Opacity = _isConnected || _isConnecting ? 0.30 : 0.14;
    }

    private async Task ConnectNowAsync()
    {
        if (_isConnecting || !_config.HasSavedDevice) return;

        _activeOpCts?.Cancel();
        _activeOpCts = new CancellationTokenSource();
        var ct = _activeOpCts.Token;

        _isConnecting = true;
        StatusDetailText.Text = $"Connecting to {FormatSavedTvTitle()}...";
        UpdateUiForState();

        var result = await Task.Run(
            () => _connection.ConnectAsync(
                _config,
                msg => Dispatcher.Invoke(() => StatusDetailText.Text = msg),
                ct),
            ct).ContinueWith(t => t.IsCanceled
                ? new ConnectionResult(false, "Connection cancelled.")
                : t.Result);

        _isConnecting = false;

        if (result.Success)
        {
            _isConnected = true;
            StatusDetailText.Text = result.Message;
            if (_connection.IsGoogleCastActive)
            {
                MetaInfoText.Text = $"{_connection.ActiveEncoderUsed ?? "Low-Latency"} • {_config.DeviceIp}:{_config.DevicePort}";
            }
            else
            {
                _lastAudioName = await _diagnostics.GetDefaultAudioOutputNameAsync();
                MetaInfoText.Text = $"Miracast • Audio: {_lastAudioName}";
            }
        }
        else
        {
            await RefreshLiveConnectionStateAsync();
            if (!_isConnected) StatusDetailText.Text = result.Message;
        }

        UpdateUiForState();
    }

    private async Task DisconnectNowAsync()
    {
        if (_isConnecting) return;

        _activeOpCts?.Cancel();
        _activeOpCts = new CancellationTokenSource();
        var ct = _activeOpCts.Token;

        _isConnecting = true;
        StatusDetailText.Text = "Disconnecting...";
        UpdateUiForState();

        var result = await Task.Run(
            () => _connection.DisconnectAsync(
                msg => Dispatcher.Invoke(() => StatusDetailText.Text = msg),
                ct),
            ct).ContinueWith(t => t.IsCanceled
                ? new ConnectionResult(false, "Disconnect cancelled.")
                : t.Result);

        _isConnecting = false;
        await RefreshLiveConnectionStateAsync();
        if (!_isConnected) StatusDetailText.Text = result.Message;
        UpdateUiForState();
    }

    private async Task RunDiscoveryScanAsync()
    {
        _scanCts?.Cancel();
        _scanCts = new CancellationTokenSource();
        var ct = _scanCts.Token;

        _allDiscoveredDevices.Clear();
        _visibleDevices.Clear();
        SaveAndConnectBtn.IsEnabled = false;
        EmptyScanHint.Visibility = Visibility.Collapsed;
        ScanProgress.Visibility = Visibility.Visible;
        RescanNowBtn.IsEnabled = false;
        ScanStatusText.Text = "Scanning Google Cast, Miracast & DIAL...";

        try
        {
            var discovered = await _discovery.DiscoverAsync(
                TimeSpan.FromSeconds(5),
                dev => Dispatcher.Invoke(() => UpsertDiscoveredDevice(dev)),
                ct);

            if (!ct.IsCancellationRequested)
            {
                foreach (var d in discovered) UpsertDiscoveredDevice(d);
                ScanStatusText.Text = _visibleDevices.Count > 0
                    ? $"Found {_visibleDevices.Count} Smart TV{(_visibleDevices.Count == 1 ? "" : "s")} — pick yours"
                    : "No Smart TVs found yet";
                EmptyScanHint.Visibility = _visibleDevices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            ScanProgress.Visibility = Visibility.Collapsed;
            RescanNowBtn.IsEnabled = true;
        }
    }

    private void UpsertDiscoveredDevice(WirelessDisplayDevice device)
    {
        int existingIdx = _allDiscoveredDevices.FindIndex(d =>
            (!string.IsNullOrWhiteSpace(device.IpAddress) && d.IpAddress.Equals(device.IpAddress, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrWhiteSpace(device.DeviceAddress) && d.DeviceAddress.Equals(device.DeviceAddress, StringComparison.OrdinalIgnoreCase)) ||
            d.Name.Equals(device.Name, StringComparison.OrdinalIgnoreCase));

        if (existingIdx >= 0) _allDiscoveredDevices[existingIdx] = device;
        else _allDiscoveredDevices.Add(device);

        RebuildVisibleDeviceList();
    }

    private void RebuildVisibleDeviceList()
    {
        bool showAll = ShowAllCheck.IsChecked == true;
        var selectedId = (DeviceListBox.SelectedItem as WirelessDisplayDevice)?.Id;

        var filtered = _allDiscoveredDevices
            .Where(d => showAll || !d.IsPrinterOrOther)
            .OrderByDescending(d => d.SortPriority)
            .ThenBy(d => d.DisplayTitle, StringComparer.OrdinalIgnoreCase)
            .ToList();

        _visibleDevices.Clear();
        foreach (var d in filtered) _visibleDevices.Add(d);

        EmptyScanHint.Visibility = _visibleDevices.Count == 0 && ScanProgress.Visibility != Visibility.Visible
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (!string.IsNullOrWhiteSpace(selectedId))
        {
            DeviceListBox.SelectedItem = _visibleDevices.FirstOrDefault(d => d.Id == selectedId);
        }
        else if (_visibleDevices.Count > 0)
        {
            DeviceListBox.SelectedItem =
                _visibleDevices.FirstOrDefault(d => !string.IsNullOrWhiteSpace(_config.DeviceId) && d.Id.Equals(_config.DeviceId, StringComparison.OrdinalIgnoreCase))
                ?? _visibleDevices.FirstOrDefault(d => d.SupportsGoogleCast)
                ?? _visibleDevices[0];
        }

        SaveAndConnectBtn.IsEnabled = DeviceListBox.SelectedItem != null;
    }

    private void SaveDeviceAndConnect(WirelessDisplayDevice dev)
    {
        _config.DeviceId = dev.Id;
        _config.DeviceName = dev.Name;
        _config.Brand = dev.Brand;
        _config.DeviceAddress = string.IsNullOrWhiteSpace(dev.DeviceAddress) ? null : dev.DeviceAddress;
        _config.DeviceIp = string.IsNullOrWhiteSpace(dev.IpAddress) ? null : dev.IpAddress;
        _config.DevicePort = dev.Port > 0 ? dev.Port : 8009;
        _config.MiracastDeviceName = string.IsNullOrWhiteSpace(dev.MiracastName) ? dev.Name : dev.MiracastName;
        _config.ModelName = string.IsNullOrWhiteSpace(dev.ModelName) ? null : dev.ModelName;
        _config.SupportsGoogleCast = dev.SupportsGoogleCast;
        _config.SupportsMiracast = dev.SupportsMiracast;
        _config.Transport = dev.Transport;
        _config.Protocol = dev.ProtocolTag;
        _config.Save();

        ShowControlView();
        _ = ConnectNowAsync();
    }

    private static string FormatMode(PreferredDisplayMode mode) => mode switch
    {
        PreferredDisplayMode.Duplicate => "Duplicate",
        PreferredDisplayMode.Extend => "Extend",
        PreferredDisplayMode.ExternalOnly => "TV Only",
        _ => "Duplicate"
    };

    // ==================== UI EVENT HANDLERS ====================

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left) DragMove();
    }

    private void HideToTray_Click(object sender, RoutedEventArgs e) => Hide();

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_config.MinimizeToTrayOnClose) Hide();
        else _onQuitRequested();
    }

    private void PrimaryAction_Click(object sender, RoutedEventArgs e)
    {
        if (_isConnecting) { _activeOpCts?.Cancel(); return; }
        if (_isConnected) _ = DisconnectNowAsync();
        else _ = ConnectNowAsync();
    }

    private void OpenRescan_Click(object sender, RoutedEventArgs e) => OpenScanView();
    private void OpenWizard_Click(object sender, RoutedEventArgs e) => _onOpenWizardRequested();
    private void SelectPreset540_Click(object sender, RoutedEventArgs e) => SetQualityPreset(StreamQualityPreset.UltraFast540p);
    private void SelectPreset720_Click(object sender, RoutedEventArgs e) => SetQualityPreset(StreamQualityPreset.Balanced720p);
    private void SelectPreset1080_Click(object sender, RoutedEventArgs e) => SetQualityPreset(StreamQualityPreset.Sharp1080p);
    private void QuickSwitchCast_Click(object sender, RoutedEventArgs e) => SwitchProtocol(DeviceTransport.GoogleCast);
    private void QuickSwitchMiracast_Click(object sender, RoutedEventArgs e) => SwitchProtocol(DeviceTransport.Miracast);

    private void CycleDisplayMode_Click(object sender, RoutedEventArgs e)
    {
        if (_config.Transport == DeviceTransport.GoogleCast)
        {
            _config.CaptureSystemAudio = !_config.CaptureSystemAudio;
            _config.Save();
            RefreshBadgesAndLabels();
            if (!_isConnected) _ = RefreshLiveConnectionStateAsync();
            return;
        }

        var next = _config.DisplayMode switch
        {
            PreferredDisplayMode.Duplicate => PreferredDisplayMode.Extend,
            PreferredDisplayMode.Extend => PreferredDisplayMode.ExternalOnly,
            _ => PreferredDisplayMode.Duplicate
        };
        SetDisplayMode(next);
    }

    private void RescanNow_Click(object sender, RoutedEventArgs e) => _ = RunDiscoveryScanAsync();

    private async void SyncFromWindowsCast_Click(object sender, RoutedEventArgs e)
    {
        _scanCts?.Cancel();
        _scanCts = new CancellationTokenSource();
        var ct = _scanCts.Token;

        SyncCastBtn.IsEnabled = false;
        RescanNowBtn.IsEnabled = false;
        ScanProgress.Visibility = Visibility.Visible;
        ScanStatusText.Text = "Syncing Miracast displays from Windows Cast...";

        try
        {
            var castDevices = await Task.Run(() => _connection.ScanCastFlyoutDevicesAsync(ct), ct);
            foreach (var d in castDevices) UpsertDiscoveredDevice(d);
            ScanStatusText.Text = _visibleDevices.Count > 0
                ? $"Found {_visibleDevices.Count} Smart TV{(_visibleDevices.Count == 1 ? "" : "s")}"
                : "No Miracast displays found in Windows Cast";
        }
        catch (OperationCanceledException) { }
        finally
        {
            ScanProgress.Visibility = Visibility.Collapsed;
            SyncCastBtn.IsEnabled = true;
            RescanNowBtn.IsEnabled = true;
            Activate();
        }
    }

    private void ShowAllCheck_Changed(object sender, RoutedEventArgs e) => RebuildVisibleDeviceList();

    private void DeviceListBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        SaveAndConnectBtn.IsEnabled = DeviceListBox.SelectedItem != null;
    }

    private void DeviceListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DeviceListBox.SelectedItem is WirelessDisplayDevice dev) SaveDeviceAndConnect(dev);
    }

    private void SaveAndConnect_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceListBox.SelectedItem is WirelessDisplayDevice dev) SaveDeviceAndConnect(dev);
    }

    private void BackToControl_Click(object sender, RoutedEventArgs e) => ShowControlView();

    private void ToggleManualEntry_Click(object sender, RoutedEventArgs e)
    {
        ManualEntryPanel.Visibility = ManualEntryPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (ManualEntryPanel.Visibility == Visibility.Visible)
        {
            ManualNameBox.Focus();
            ManualNameBox.SelectAll();
        }
    }

    private void SaveManualName_Click(object sender, RoutedEventArgs e)
    {
        string entered = ManualNameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(entered)) return;

        bool isIp = System.Net.IPAddress.TryParse(entered, out _);
        SaveDeviceAndConnect(new WirelessDisplayDevice
        {
            Id = isIp ? $"GoogleCast#{entered}:8009" : $"Manual#{entered}",
            Name = entered,
            Brand = WirelessDisplayDevice.DetectBrand(entered, null, null, null),
            IpAddress = isIp ? entered : "",
            Port = 8009,
            MiracastName = isIp ? "" : entered,
            Transport = DeviceTransport.GoogleCast,
            SupportsGoogleCast = true,
            SupportsMiracast = !isIp,
            Protocol = "Google Cast",
            Source = "Manual"
        });
    }
}
