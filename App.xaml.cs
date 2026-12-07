using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using UniCastPC.Models;
using UniCastPC.Services;
using Forms = System.Windows.Forms;

namespace UniCastPC;

public partial class App : System.Windows.Application
{
    private const string MutexName = @"Local\UniCastPC_SingleInstance_Mutex";
    private const string WakeEventName = @"Local\UniCastPC_WakeEvent";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _wakeEvent;
    private CancellationTokenSource? _wakeListenerCts;

    private Forms.NotifyIcon? _trayIcon;
    private System.Drawing.Icon? _currentTrayDrawingIcon;
    private Forms.ToolStripMenuItem? _connectDisconnectMenuItem;
    private Forms.ToolStripMenuItem? _presetUltraItem;
    private Forms.ToolStripMenuItem? _presetBalancedItem;
    private Forms.ToolStripMenuItem? _presetSharpItem;
    private Forms.ToolStripMenuItem? _protoCastItem;
    private Forms.ToolStripMenuItem? _protoMiracastItem;
    private Forms.ToolStripMenuItem? _modeDuplicateItem;
    private Forms.ToolStripMenuItem? _modeExtendItem;
    private Forms.ToolStripMenuItem? _modeExternalItem;
    private Forms.ToolStripMenuItem? _audioCaptureItem;
    private Forms.ToolStripMenuItem? _autoConnectItem;

    private MainWindow? _mainWindow;
    private AppConfig _config = new();
    private DisplayConfigService _displayConfig = null!;
    private LanCastDiscoveryService _lanDiscovery = null!;
    private MiracastDiscoveryService _discovery = null!;
    private MiracastConnectionService _connection = null!;
    private SystemDiagnosticsService _diagnostics = null!;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Any(a => a.Equals("--self-test", StringComparison.OrdinalIgnoreCase)))
        {
            int code = await RunSelfTestAsync();
            Shutdown(code);
            return;
        }

        _singleInstanceMutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            try
            {
                using var existingWake = EventWaitHandle.OpenExisting(WakeEventName);
                existingWake.Set();
            }
            catch { }
            Shutdown(0);
            return;
        }

        _wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, WakeEventName);
        _wakeListenerCts = new CancellationTokenSource();
        _ = ListenForWakeAsync(_wakeListenerCts.Token);

        bool isFirstRun = !AppConfig.ConfigFileExists();
        _config = AppConfig.Load();
        _displayConfig = new DisplayConfigService();
        _lanDiscovery = new LanCastDiscoveryService();
        _discovery = new MiracastDiscoveryService(_displayConfig, _lanDiscovery);
        _connection = new MiracastConnectionService(_displayConfig, _discovery, _lanDiscovery);
        _diagnostics = new SystemDiagnosticsService();

        InitializeTrayIcon();

        bool forceWizard = e.Args.Any(a => a.Equals("--wizard", StringComparison.OrdinalIgnoreCase));
        bool startInTray = e.Args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase));
        bool forceScan = e.Args.Any(a => a.Equals("--scan", StringComparison.OrdinalIgnoreCase));
        bool forceConnect = e.Args.Any(a => a.Equals("--connect", StringComparison.OrdinalIgnoreCase));
        bool forceDisconnect = e.Args.Any(a => a.Equals("--disconnect", StringComparison.OrdinalIgnoreCase));

        _mainWindow = new MainWindow(
            _config,
            _displayConfig,
            _discovery,
            _connection,
            _diagnostics,
            UpdateTrayState,
            OpenSetupWizard,
            RequestQuit);

        MainWindow = _mainWindow;

        // First-run Setup Wizard (auto-launches when config.json does not exist or --wizard passed)
        if (forceWizard || isFirstRun)
        {
            var wizard = new SetupWizardWindow(_config, _diagnostics, _discovery);
            wizard.ShowDialog();
            SyncTrayMenuChecks();

            if (wizard.CompletedSuccessfully)
            {
                _mainWindow.ShowNearTray();
                await _mainWindow.InitializeAsync(forceScan: false, forceConnect: wizard.ConnectOnFinish, forceDisconnect: false);
                return;
            }

            if (!_config.HasSavedDevice)
            {
                // User closed wizard before picking a TV -> still open minimal main window cleanly
                _mainWindow.ShowNearTray();
                await _mainWindow.InitializeAsync(forceScan: true, forceConnect: false, forceDisconnect: false);
                return;
            }
        }

        bool hideOnStart = startInTray || (_config.StartMinimizedInTray && !forceScan);
        if (!hideOnStart)
        {
            _mainWindow.ShowNearTray();
        }

        await _mainWindow.InitializeAsync(forceScan, forceConnect, forceDisconnect);
    }

    private async Task<int> RunSelfTestAsync()
    {
        try
        {
            var ccd = new DisplayConfigService();
            var lan = new LanCastDiscoveryService();
            var disc = new MiracastDiscoveryService(ccd, lan);
            var diag = new SystemDiagnosticsService();

            var readiness = await diag.CheckReadinessAsync();
            var displayState = ccd.GetMiracastDisplayStatus();
            using var wasapi = new WasapiLoopbackCapturer();

            using var discCts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var devices = await disc.DiscoverAsync(TimeSpan.FromSeconds(4), null, discCts.Token);

            Console.WriteLine(
                $"SELFTEST_OK|App=UniCastPC|Gpu={readiness.GpuName}|Encoder={readiness.Encoder.CodecName}({readiness.Encoder.DisplayName})|" +
                $"Ffmpeg={readiness.FfmpegAvailable}|Wasapi={wasapi.IsAvailable}({wasapi.SampleRate}Hz/{wasapi.Channels}ch/{wasapi.FfmpegInputFormat})|" +
                $"Firewall={readiness.FirewallRuleConfigured}|Net={readiness.NetworkProfileName}({readiness.NetworkCategory}/{readiness.WifiBand})|" +
                $"RecommendedPreset={readiness.RecommendedPreset}|Miracast={readiness.MiracastSupported}|Topology={displayState.TopologyName}|" +
                $"ConfigPath={AppConfig.GetConfigPath()}|DiscoveredCount={devices.Count}");

            foreach (var d in devices)
            {
                Console.WriteLine(
                    $"DEVICE|Brand={d.Brand}|Title={d.DisplayTitle}|Protocols={d.ProtocolTag}|Cast={d.SupportsGoogleCast}|Miracast={d.SupportsMiracast}|" +
                    $"Id={d.Id}|Ip={d.IpAddress}:{d.Port}|Model={d.ModelName}|Printer={d.IsPrinterOrOther}");
            }

            var castTv = devices.FirstOrDefault(d => d.SupportsGoogleCast && !string.IsNullOrWhiteSpace(d.IpAddress));
            if (castTv != null)
            {
                using var probeCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                await using var probeClient = new GoogleCastClient();
                await probeClient.ConnectAsync(castTv.IpAddress, castTv.Port > 0 ? castTv.Port : 8009, probeCts.Token);
                string status = await probeClient.ProbeReceiverStatusAsync(probeCts.Token);
                Console.WriteLine($"CASTV2_PROBE_OK|Host={castTv.IpAddress}:{castTv.Port}|ReceiverStatus={status}");
            }

            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"SELFTEST_FAIL|{ex}");
            return 1;
        }
    }

    private void OpenSetupWizard()
    {
        Dispatcher.Invoke(async () =>
        {
            var wizard = new SetupWizardWindow(_config, _diagnostics, _discovery);
            if (_mainWindow is { IsVisible: true })
            {
                wizard.Owner = _mainWindow;
            }
            wizard.ShowDialog();
            SyncTrayMenuChecks();

            if (wizard.CompletedSuccessfully && _mainWindow != null)
            {
                _mainWindow.ShowNearTray();
                await _mainWindow.ReloadConfigAndConnectAsync(wizard.ConnectOnFinish);
            }
        });
    }

    private void InitializeTrayIcon()
    {
        _currentTrayDrawingIcon = IconGenerator.CreateTrayIcon(TrayIconState.Idle);

        var menu = new Forms.ContextMenuStrip();
        _connectDisconnectMenuItem = new Forms.ToolStripMenuItem("Connect", null, (_, _) =>
        {
            Dispatcher.Invoke(() => _mainWindow?.TriggerPrimaryActionFromTray());
        });

        // 3 Performance Presets submenu
        var presetMenu = new Forms.ToolStripMenuItem("Quality Preset");
        _presetUltraItem = new Forms.ToolStripMenuItem(QualityPresets.UltraFast.Label, null, (_, _) => SetQualityPreset(StreamQualityPreset.UltraFast540p));
        _presetBalancedItem = new Forms.ToolStripMenuItem(QualityPresets.Balanced.Label, null, (_, _) => SetQualityPreset(StreamQualityPreset.Balanced720p));
        _presetSharpItem = new Forms.ToolStripMenuItem(QualityPresets.SharpHd.Label, null, (_, _) => SetQualityPreset(StreamQualityPreset.Sharp1080p));
        presetMenu.DropDownItems.AddRange(new Forms.ToolStripItem[] { _presetUltraItem, _presetBalancedItem, _presetSharpItem });

        // Protocol Switcher submenu (for dual-protocol Smart TVs)
        var protoMenu = new Forms.ToolStripMenuItem("Protocol");
        _protoCastItem = new Forms.ToolStripMenuItem("Google Cast (LAN)", null, (_, _) => SetProtocol(DeviceTransport.GoogleCast));
        _protoMiracastItem = new Forms.ToolStripMenuItem("Miracast (Direct)", null, (_, _) => SetProtocol(DeviceTransport.Miracast));
        protoMenu.DropDownItems.AddRange(new Forms.ToolStripItem[] { _protoCastItem, _protoMiracastItem });

        var modeMenu = new Forms.ToolStripMenuItem("Miracast Display Mode");
        _modeDuplicateItem = new Forms.ToolStripMenuItem("Duplicate (Mirror)", null, (_, _) => SetDisplayMode(PreferredDisplayMode.Duplicate));
        _modeExtendItem = new Forms.ToolStripMenuItem("Extend", null, (_, _) => SetDisplayMode(PreferredDisplayMode.Extend));
        _modeExternalItem = new Forms.ToolStripMenuItem("TV Only (Second Screen)", null, (_, _) => SetDisplayMode(PreferredDisplayMode.ExternalOnly));
        modeMenu.DropDownItems.AddRange(new Forms.ToolStripItem[] { _modeDuplicateItem, _modeExtendItem, _modeExternalItem });

        _audioCaptureItem = new Forms.ToolStripMenuItem("Stream System Audio", null, (_, _) =>
        {
            _config.CaptureSystemAudio = !_config.CaptureSystemAudio;
            _config.Save();
            Dispatcher.Invoke(() => _mainWindow?.RefreshBadgesAndLabels());
            SyncTrayMenuChecks();
        });

        var wizardItem = new Forms.ToolStripMenuItem("Setup Wizard...", null, (_, _) => OpenSetupWizard());
        var rescanItem = new Forms.ToolStripMenuItem("Re-scan TVs...", null, (_, _) =>
        {
            Dispatcher.Invoke(() =>
            {
                _mainWindow?.ShowNearTray();
                _mainWindow?.OpenScanView();
            });
        });

        _autoConnectItem = new Forms.ToolStripMenuItem("Auto-connect on launch", null, (_, _) =>
        {
            _config.AutoConnectOnLaunch = !_config.AutoConnectOnLaunch;
            _config.Save();
            SyncTrayMenuChecks();
        });

        var openItem = new Forms.ToolStripMenuItem("Open UniCast PC", null, (_, _) =>
        {
            Dispatcher.Invoke(() => _mainWindow?.ShowNearTray());
        });

        var quitItem = new Forms.ToolStripMenuItem("Quit", null, (_, _) => RequestQuit());

        menu.Items.Add(_connectDisconnectMenuItem);
        menu.Items.Add(presetMenu);
        menu.Items.Add(protoMenu);
        menu.Items.Add(_audioCaptureItem);
        menu.Items.Add(modeMenu);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(wizardItem);
        menu.Items.Add(rescanItem);
        menu.Items.Add(_autoConnectItem);
        menu.Items.Add(openItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(quitItem);

        _trayIcon = new Forms.NotifyIcon
        {
            Icon = _currentTrayDrawingIcon,
            Text = "UniCast PC — Ready",
            ContextMenuStrip = menu,
            Visible = true
        };

        _trayIcon.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left)
            {
                Dispatcher.Invoke(() =>
                {
                    if (_mainWindow == null) return;
                    if (_mainWindow.IsVisible && _mainWindow.WindowState != WindowState.Minimized)
                        _mainWindow.Hide();
                    else
                        _mainWindow.ShowNearTray();
                });
            }
        };

        SyncTrayMenuChecks();
    }

    private void SetQualityPreset(StreamQualityPreset preset)
    {
        Dispatcher.Invoke(() =>
        {
            _mainWindow?.SetQualityPreset(preset);
            SyncTrayMenuChecks();
        });
    }

    private void SetProtocol(DeviceTransport transport)
    {
        Dispatcher.Invoke(() =>
        {
            _mainWindow?.SwitchProtocol(transport);
            SyncTrayMenuChecks();
        });
    }

    private void SetDisplayMode(PreferredDisplayMode mode)
    {
        Dispatcher.Invoke(() =>
        {
            _mainWindow?.SetDisplayMode(mode);
            SyncTrayMenuChecks();
        });
    }

    private void SyncTrayMenuChecks()
    {
        if (_presetUltraItem != null) _presetUltraItem.Checked = _config.QualityPreset == StreamQualityPreset.UltraFast540p;
        if (_presetBalancedItem != null) _presetBalancedItem.Checked = _config.QualityPreset == StreamQualityPreset.Balanced720p;
        if (_presetSharpItem != null) _presetSharpItem.Checked = _config.QualityPreset == StreamQualityPreset.Sharp1080p;
        if (_protoCastItem != null) _protoCastItem.Checked = _config.Transport == DeviceTransport.GoogleCast;
        if (_protoMiracastItem != null) _protoMiracastItem.Checked = _config.Transport == DeviceTransport.Miracast;
        if (_modeDuplicateItem != null) _modeDuplicateItem.Checked = _config.DisplayMode == PreferredDisplayMode.Duplicate;
        if (_modeExtendItem != null) _modeExtendItem.Checked = _config.DisplayMode == PreferredDisplayMode.Extend;
        if (_modeExternalItem != null) _modeExternalItem.Checked = _config.DisplayMode == PreferredDisplayMode.ExternalOnly;
        if (_audioCaptureItem != null) _audioCaptureItem.Checked = _config.CaptureSystemAudio;
        if (_autoConnectItem != null) _autoConnectItem.Checked = _config.AutoConnectOnLaunch;
    }

    private void UpdateTrayState(TrayIconState state, string statusText, bool isConnected)
    {
        if (_trayIcon == null) return;

        var oldIcon = _currentTrayDrawingIcon;
        _currentTrayDrawingIcon = IconGenerator.CreateTrayIcon(state);
        _trayIcon.Icon = _currentTrayDrawingIcon;
        oldIcon?.Dispose();

        string tip = $"UniCast PC — {statusText}";
        _trayIcon.Text = tip.Length > 63 ? tip[..63] : tip;

        if (_connectDisconnectMenuItem != null)
        {
            if (state == TrayIconState.Connecting) _connectDisconnectMenuItem.Text = "Connecting... (Cancel)";
            else if (isConnected) _connectDisconnectMenuItem.Text = "Disconnect";
            else _connectDisconnectMenuItem.Text = _config.HasSavedDevice ? $"Connect to {_config.DeviceName}" : "Find & Connect TV";
        }

        SyncTrayMenuChecks();
    }

    private async Task ListenForWakeAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _wakeEvent != null)
        {
            bool signaled = await Task.Run(() => _wakeEvent.WaitOne(500), ct).ConfigureAwait(false);
            if (signaled && !ct.IsCancellationRequested)
            {
                Dispatcher.Invoke(() =>
                {
                    if (_mainWindow == null) return;
                    _mainWindow.ShowNearTray();
                    _mainWindow.HandleSecondLaunchWake();
                });
            }
        }
    }

    private async void RequestQuit()
    {
        _mainWindow?.PrepareForExit();
        try { await _connection.ShutdownAsync(); } catch { }
        CleanupAndShutdown();
    }

    private void CleanupAndShutdown()
    {
        try { _wakeListenerCts?.Cancel(); _wakeListenerCts?.Dispose(); } catch { }
        if (_trayIcon != null) { _trayIcon.Visible = false; _trayIcon.Dispose(); _trayIcon = null; }
        _currentTrayDrawingIcon?.Dispose();
        _currentTrayDrawingIcon = null;
        try { _wakeEvent?.Dispose(); } catch { }
        try { _singleInstanceMutex?.ReleaseMutex(); _singleInstanceMutex?.Dispose(); } catch { }
        Shutdown(0);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _connection?.ShutdownAsync().GetAwaiter().GetResult(); } catch { }
        if (_trayIcon != null) { _trayIcon.Visible = false; _trayIcon.Dispose(); _trayIcon = null; }
        base.OnExit(e);
    }
}
