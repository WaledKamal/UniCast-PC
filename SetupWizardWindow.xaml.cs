using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using UniCastPC.Models;
using UniCastPC.Services;
using Brush = System.Windows.Media.Brush;

namespace UniCastPC;

public partial class SetupWizardWindow : Window
{
    private readonly AppConfig _config;
    private readonly SystemDiagnosticsService _diagnostics;
    private readonly MiracastDiscoveryService _discovery;

    private readonly ObservableCollection<WirelessDisplayDevice> _visibleDevices = new();
    private readonly List<WirelessDisplayDevice> _allDevices = new();

    private SystemReadiness? _lastReadiness;
    private CancellationTokenSource? _scanCts;
    private int _step = 1;
    private bool _hasStartedScan;

    public bool CompletedSuccessfully { get; private set; }
    public bool ConnectOnFinish { get; private set; }

    public SetupWizardWindow(
        AppConfig config,
        SystemDiagnosticsService diagnostics,
        MiracastDiscoveryService discovery)
    {
        InitializeComponent();
        _config = config;
        _diagnostics = diagnostics;
        _discovery = discovery;

        WizardDeviceList.ItemsSource = _visibleDevices;
        ChkStreamAudio.IsChecked = _config.CaptureSystemAudio;
        ChkStartMinimized.IsChecked = _config.StartMinimizedInTray;

        Loaded += async (_, _) => await RunSystemCheckAsync();
        Closed += (_, _) => _scanCts?.Cancel();
    }

    private async Task RunSystemCheckAsync()
    {
        Step1Progress.Visibility = Visibility.Visible;
        RecheckBtn.IsEnabled = false;
        FixAutoBtn.IsEnabled = false;

        try
        {
            var r = await _diagnostics.CheckReadinessAsync();
            _lastReadiness = r;

            // GPU & Encoder
            DotGpu.Fill = MakeBrush(r.Encoder.IsHardware ? "#34D399" : "#38BDF8");
            TxtGpuDetail.Text = $"{r.GpuName}  →  {r.Encoder.DisplayName}";

            // FFmpeg
            DotFfmpeg.Fill = MakeBrush(r.FfmpegAvailable ? "#34D399" : "#F43F5E");
            TxtFfmpegDetail.Text = r.FfmpegAvailable
                ? $"Ready ({r.FfmpegPath})"
                : "Not found. Install via: winget install Gyan.FFmpeg.Essentials";

            // Firewall
            DotFirewall.Fill = MakeBrush(r.FirewallRuleConfigured ? "#34D399" : "#FBBF24");
            TxtFirewallDetail.Text = r.FirewallRuleConfigured
                ? "Inbound local-subnet rule active (UniCast PC LAN Stream)"
                : "Inbound LAN rule not configured yet (required for Smart TVs to connect)";

            // Network Profile & Wi-Fi band
            DotNetwork.Fill = MakeBrush(r.IsPublicNetwork ? "#FBBF24" : "#34D399");
            TxtNetworkDetail.Text = $"{r.NetworkProfileName} • {r.NetworkCategory} profile • {r.WifiBand}";

            // Auto-fix banner
            AutoFixBanner.Visibility = r.NeedsAutoFix ? Visibility.Visible : Visibility.Collapsed;
            if (r.NeedsAutoFix)
            {
                string parts = (!r.FirewallRuleConfigured, r.IsPublicNetwork) switch
                {
                    (true, true) => "Add Windows Firewall LAN rule & switch Wi-Fi profile from Public to Private.",
                    (true, false) => "Add Windows Firewall inbound rule for local Smart TV streaming.",
                    _ => $"Switch \"{r.NetworkProfileName}\" from Public to Private for reliable TV discovery."
                };
                AutoFixText.Text = parts;
            }

            ApplyRecommendedPreset(r);
        }
        finally
        {
            Step1Progress.Visibility = Visibility.Collapsed;
            RecheckBtn.IsEnabled = true;
            FixAutoBtn.IsEnabled = true;
        }
    }

    private void ApplyRecommendedPreset(SystemReadiness r)
    {
        WizardRecommendReason.Text = $"Auto-recommendation: {r.RecommendationReason}";

        BadgeRecUltra.Visibility = r.RecommendedPreset == StreamQualityPreset.UltraFast540p ? Visibility.Visible : Visibility.Collapsed;
        BadgeRecBalanced.Visibility = r.RecommendedPreset == StreamQualityPreset.Balanced720p ? Visibility.Visible : Visibility.Collapsed;
        BadgeRecSharp.Visibility = r.RecommendedPreset == StreamQualityPreset.Sharp1080p ? Visibility.Visible : Visibility.Collapsed;

        // If no saved config yet, auto-select the recommended preset; otherwise honor existing saved preset
        var target = AppConfig.ConfigFileExists() ? _config.QualityPreset : r.RecommendedPreset;
        PresetUltraFastRadio.IsChecked = target == StreamQualityPreset.UltraFast540p;
        PresetBalancedRadio.IsChecked = target == StreamQualityPreset.Balanced720p;
        PresetSharpRadio.IsChecked = target == StreamQualityPreset.Sharp1080p;
    }

    private async Task RunTvScanAsync()
    {
        _scanCts?.Cancel();
        _scanCts = new CancellationTokenSource();
        var ct = _scanCts.Token;

        _allDevices.Clear();
        _visibleDevices.Clear();
        WizardEmptyHint.Visibility = Visibility.Collapsed;
        WizardScanProgress.Visibility = Visibility.Visible;
        WizardRefreshBtn.IsEnabled = false;
        WizardScanStatus.Text = "Scanning Google Cast, SSDP/DIAL & Miracast displays...";
        UpdateNavigationState();

        try
        {
            var found = await _discovery.DiscoverAsync(
                TimeSpan.FromSeconds(5),
                dev => Dispatcher.Invoke(() => UpsertDevice(dev)),
                ct);

            if (!ct.IsCancellationRequested)
            {
                foreach (var d in found) UpsertDevice(d);
                WizardScanStatus.Text = _visibleDevices.Count > 0
                    ? $"Found {_visibleDevices.Count} Smart TV{(_visibleDevices.Count == 1 ? "" : "s")} — select your default TV"
                    : "No Smart TVs detected yet";
                WizardEmptyHint.Visibility = _visibleDevices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            WizardScanProgress.Visibility = Visibility.Collapsed;
            WizardRefreshBtn.IsEnabled = true;
            UpdateNavigationState();
        }
    }

    private void UpsertDevice(WirelessDisplayDevice device)
    {
        int idx = _allDevices.FindIndex(d =>
            (!string.IsNullOrWhiteSpace(device.IpAddress) && d.IpAddress.Equals(device.IpAddress, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrWhiteSpace(device.DeviceAddress) && d.DeviceAddress.Equals(device.DeviceAddress, StringComparison.OrdinalIgnoreCase)) ||
            d.Name.Equals(device.Name, StringComparison.OrdinalIgnoreCase));

        if (idx >= 0) _allDevices[idx] = device;
        else _allDevices.Add(device);

        RebuildDeviceList();
    }

    private void RebuildDeviceList()
    {
        bool showAll = WizardShowAllCheck.IsChecked == true;
        string? prevSelectedId = (WizardDeviceList.SelectedItem as WirelessDisplayDevice)?.Id;

        var filtered = _allDevices
            .Where(d => showAll || !d.IsPrinterOrOther)
            .OrderByDescending(d => d.SortPriority)
            .ThenBy(d => d.DisplayTitle, StringComparer.OrdinalIgnoreCase)
            .ToList();

        _visibleDevices.Clear();
        foreach (var d in filtered) _visibleDevices.Add(d);

        WizardEmptyHint.Visibility = _visibleDevices.Count == 0 && WizardScanProgress.Visibility != Visibility.Visible
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (!string.IsNullOrWhiteSpace(prevSelectedId))
        {
            WizardDeviceList.SelectedItem = _visibleDevices.FirstOrDefault(d => d.Id == prevSelectedId);
        }
        else if (_visibleDevices.Count > 0)
        {
            WizardDeviceList.SelectedItem =
                _visibleDevices.FirstOrDefault(d => !string.IsNullOrWhiteSpace(_config.DeviceId) && d.Id.Equals(_config.DeviceId, StringComparison.OrdinalIgnoreCase))
                ?? _visibleDevices.FirstOrDefault(d => d.SupportsGoogleCast)
                ?? _visibleDevices[0];
        }

        UpdateNavigationState();
    }

    private void GoToStep(int step)
    {
        _step = step;

        Step1Panel.Visibility = step == 1 ? Visibility.Visible : Visibility.Collapsed;
        Step2Panel.Visibility = step == 2 ? Visibility.Visible : Visibility.Collapsed;
        Step3Panel.Visibility = step == 3 ? Visibility.Visible : Visibility.Collapsed;

        SetPillState(PillStep1, PillStep1Text, step == 1, step > 1);
        SetPillState(PillStep2, PillStep2Text, step == 2, step > 2);
        SetPillState(PillStep3, PillStep3Text, step == 3, false);

        RecheckBtn.Visibility = step == 1 ? Visibility.Visible : Visibility.Collapsed;
        BackBtn.Visibility = step > 1 ? Visibility.Visible : Visibility.Collapsed;

        if (step == 2 && !_hasStartedScan)
        {
            _hasStartedScan = true;
            _ = RunTvScanAsync();
        }

        UpdateNavigationState();
    }

    private void UpdateNavigationState()
    {
        if (_step == 1)
        {
            NextFinishBtn.Content = "Next: Find TV →";
            NextFinishBtn.IsEnabled = true;
        }
        else if (_step == 2)
        {
            NextFinishBtn.Content = "Next: Performance →";
            NextFinishBtn.IsEnabled = WizardDeviceList.SelectedItem is WirelessDisplayDevice;
        }
        else
        {
            NextFinishBtn.Content = "Finish & Connect";
            NextFinishBtn.IsEnabled = WizardDeviceList.SelectedItem is WirelessDisplayDevice || _config.HasSavedDevice;
        }
    }

    private static void SetPillState(System.Windows.Controls.Border pill, System.Windows.Controls.TextBlock text, bool active, bool completed)
    {
        if (active)
        {
            pill.Background = MakeBrush("#172D4A");
            pill.BorderBrush = MakeBrush("#38BDF8");
            text.Foreground = MakeBrush("#F8FAFC");
        }
        else if (completed)
        {
            pill.Background = MakeBrush("#0F2A26");
            pill.BorderBrush = MakeBrush("#34D399");
            text.Foreground = MakeBrush("#6EE7B7");
        }
        else
        {
            pill.Background = MakeBrush("#141F33");
            pill.BorderBrush = MakeBrush("#243451");
            text.Foreground = MakeBrush("#94A3B8");
        }
    }

    private static Brush MakeBrush(string hex) => (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;

    // ==================== EVENT HANDLERS ====================

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left) DragMove();
    }

    private void CloseWizard_Click(object sender, RoutedEventArgs e)
    {
        CompletedSuccessfully = false;
        Close();
    }

    private async void Recheck_Click(object sender, RoutedEventArgs e) => await RunSystemCheckAsync();

    private async void FixAutomatically_Click(object sender, RoutedEventArgs e)
    {
        FixAutoBtn.IsEnabled = false;
        FixAutoBtn.Content = "Fixing...";
        var (ok, msg) = await _diagnostics.FixFirewallAndNetworkAsync();
        FixAutoBtn.Content = "Fix Automatically";
        if (!ok)
        {
            AutoFixText.Text = msg;
        }
        await RunSystemCheckAsync();
    }

    private void WizardRefreshScan_Click(object sender, RoutedEventArgs e) => _ = RunTvScanAsync();

    private void WizardShowAll_Changed(object sender, RoutedEventArgs e) => RebuildDeviceList();

    private void WizardDeviceList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (WizardDeviceList.SelectedItem is WirelessDisplayDevice dev && dev.SupportsBothProtocols)
        {
            WizardDualProtoPanel.Visibility = Visibility.Visible;
            RadioProtoCast.IsChecked = dev.Transport == DeviceTransport.GoogleCast;
            RadioProtoMiracast.IsChecked = dev.Transport == DeviceTransport.Miracast;
        }
        else
        {
            WizardDualProtoPanel.Visibility = Visibility.Collapsed;
        }
        UpdateNavigationState();
    }

    private void WizardToggleManual_Click(object sender, RoutedEventArgs e)
    {
        WizardManualRow.Visibility = WizardManualRow.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (WizardManualRow.Visibility == Visibility.Visible)
        {
            WizardManualInput.Focus();
        }
    }

    private void WizardAddManual_Click(object sender, RoutedEventArgs e)
    {
        string entered = WizardManualInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(entered)) return;

        bool isIp = System.Net.IPAddress.TryParse(entered, out _);
        var manual = new WirelessDisplayDevice
        {
            Id = isIp ? $"GoogleCast#{entered}:8009" : $"Manual#{entered}",
            Name = entered,
            Brand = WirelessDisplayDevice.DetectBrand(entered, null, null, null),
            IpAddress = isIp ? entered : "",
            Port = 8009,
            MiracastName = isIp ? "" : entered,
            Transport = isIp ? DeviceTransport.GoogleCast : DeviceTransport.GoogleCast,
            SupportsGoogleCast = true,
            SupportsMiracast = !isIp,
            Protocol = "Google Cast",
            Source = "Manual"
        };

        UpsertDevice(manual);
        WizardDeviceList.SelectedItem = _visibleDevices.FirstOrDefault(d => d.Id == manual.Id);
        WizardManualRow.Visibility = Visibility.Collapsed;
        UpdateNavigationState();
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_step > 1) GoToStep(_step - 1);
    }

    private void NextOrFinish_Click(object sender, RoutedEventArgs e)
    {
        if (_step < 3)
        {
            GoToStep(_step + 1);
            return;
        }

        // Save selected TV, protocol, quality preset, and preferences
        if (WizardDeviceList.SelectedItem is WirelessDisplayDevice dev)
        {
            var chosenTransport = dev.SupportsBothProtocols
                ? (RadioProtoMiracast.IsChecked == true ? DeviceTransport.Miracast : DeviceTransport.GoogleCast)
                : dev.Transport;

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
            _config.Transport = chosenTransport;
            _config.Protocol = dev.ProtocolTag;
        }

        _config.QualityPreset = PresetUltraFastRadio.IsChecked == true
            ? StreamQualityPreset.UltraFast540p
            : (PresetSharpRadio.IsChecked == true ? StreamQualityPreset.Sharp1080p : StreamQualityPreset.Balanced720p);

        _config.CaptureSystemAudio = ChkStreamAudio.IsChecked == true;
        _config.StartMinimizedInTray = ChkStartMinimized.IsChecked == true;
        _config.Save();

        if (ChkDesktopShortcut.IsChecked == true)
        {
            SystemDiagnosticsService.CreateDesktopShortcut();
        }

        CompletedSuccessfully = true;
        ConnectOnFinish = true;
        Close();
    }
}
