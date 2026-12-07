using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using UniCastPC.Models;

namespace UniCastPC.Services;

public sealed record ConnectionResult(bool Success, string Message, bool RequiresUserAction = false);

/// <summary>
/// Universal Smart TV connection router supporting:
/// 1. Google Cast (Cast v2 port 8009 + low-latency FFmpeg drop-frame ring-buffer HTTP stream + WASAPI audio)
/// 2. Miracast / MS-MICE Wireless Display (native Windows Cast stack + Win32 SetDisplayConfig)
/// </summary>
public sealed class MiracastConnectionService
{
    private readonly DisplayConfigService _displayConfig;
    private readonly MiracastDiscoveryService _discovery;
    private readonly LanCastDiscoveryService _lanDiscovery;

    private GoogleCastClient? _activeCastClient;
    private DesktopStreamServer? _activeStreamServer;
    private readonly object _castLock = new();

    public bool IsGoogleCastActive => _activeCastClient?.IsConnected == true && _activeStreamServer?.IsRunning == true;
    public string? ActiveCastSummary { get; private set; }
    public string? ActiveEncoderUsed => _activeStreamServer?.ActiveEncoderName;
    public event Action<string>? ExternalDisconnectDetected;

    private static readonly string[] CastHostProcessNames =
    {
        "ShellExperienceHost",
        "ShellHost",
        "SystemSettings"
    };

    public MiracastConnectionService(
        DisplayConfigService displayConfig,
        MiracastDiscoveryService discovery,
        LanCastDiscoveryService lanDiscovery)
    {
        _displayConfig = displayConfig;
        _discovery = discovery;
        _lanDiscovery = lanDiscovery;
    }

    public async Task<ConnectionResult> ConnectAsync(
        AppConfig config,
        Action<string> reportProgress,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(config.DeviceName))
        {
            return new ConnectionResult(false, "No Smart TV saved yet. Run Setup Wizard or Re-scan to select your TV.");
        }

        if (config.Transport == DeviceTransport.GoogleCast)
        {
            return await ConnectGoogleCastAsync(config, reportProgress, cancellationToken);
        }

        if (config.Transport == DeviceTransport.Dial)
        {
            if (!string.IsNullOrWhiteSpace(config.DeviceIp))
            {
                var endpoint = await _lanDiscovery.ResolveCastEndpointAsync(config.DeviceId, config.DeviceName, config.DeviceIp, 8009, cancellationToken);
                if (endpoint != null)
                {
                    config.Transport = DeviceTransport.GoogleCast;
                    config.SupportsGoogleCast = true;
                    config.DeviceIp = endpoint.Value.Ip;
                    config.DevicePort = endpoint.Value.Port;
                    config.Save();
                    return await ConnectGoogleCastAsync(config, reportProgress, cancellationToken);
                }
            }
            if (config.SupportsMiracast)
            {
                return await ConnectMiracastAsync(config, reportProgress, cancellationToken);
            }
            return new ConnectionResult(false, $"{config.DeviceName} advertised DIAL only (no Google Cast port 8009). Switch to Miracast or pick a Google Cast TV.");
        }

        return await ConnectMiracastAsync(config, reportProgress, cancellationToken);
    }

    public async Task<ConnectionResult> DisconnectAsync(
        Action<string> reportProgress,
        CancellationToken cancellationToken)
    {
        if (IsGoogleCastActive || _activeCastClient != null || _activeStreamServer != null)
        {
            return await DisconnectGoogleCastAsync(reportProgress, cancellationToken);
        }

        return await DisconnectMiracastAsync(reportProgress, cancellationToken);
    }

    // ==================== GOOGLE CAST (PORT 8009 + LOW-LATENCY RING BUFFER) ====================

    private async Task<ConnectionResult> ConnectGoogleCastAsync(
        AppConfig config,
        Action<string> reportProgress,
        CancellationToken cancellationToken)
    {
        if (IsGoogleCastActive)
        {
            return new ConnectionResult(true, ActiveCastSummary ?? $"Mirroring to {config.DeviceName}");
        }

        await TeardownGoogleCastResourcesAsync(CancellationToken.None);

        try
        {
            reportProgress($"Locating {config.DeviceName} on local network...");
            var endpoint = await _lanDiscovery.ResolveCastEndpointAsync(
                config.DeviceId,
                config.DeviceName,
                config.DeviceIp,
                config.DevicePort,
                cancellationToken);

            if (endpoint == null)
            {
                return new ConnectionResult(
                    false,
                    $"Could not reach \"{config.DeviceName}\" on LAN. Ensure your Smart TV is powered on and on the same Wi-Fi.");
            }

            string tvIp = endpoint.Value.Ip;
            int tvPort = endpoint.Value.Port;
            if (!string.Equals(config.DeviceIp, tvIp, StringComparison.OrdinalIgnoreCase) || config.DevicePort != tvPort)
            {
                config.DeviceIp = tvIp;
                config.DevicePort = tvPort;
                config.Save();
            }

            string? localIp = LanCastDiscoveryService.GetLocalIpForTarget(tvIp);
            if (string.IsNullOrWhiteSpace(localIp))
            {
                return new ConnectionResult(false, "Could not determine local IPv4 address.");
            }

            var preset = QualityPresets.Get(config.QualityPreset);
            reportProgress($"Starting low-latency capture ({preset.ShortLabel})...");
            var server = new DesktopStreamServer();
            await server.StartAsync(localIp, config, cancellationToken);
            _activeStreamServer = server;

            reportProgress($"Connecting to {config.DeviceName} ({tvIp}:{tvPort})...");
            var client = new GoogleCastClient();
            client.SessionEnded += reason =>
            {
                _ = Task.Run(async () =>
                {
                    await TeardownGoogleCastResourcesAsync(CancellationToken.None);
                    ExternalDisconnectDetected?.Invoke(reason);
                });
            };
            await client.ConnectAsync(tvIp, tvPort, cancellationToken);
            _activeCastClient = client;

            reportProgress("Launching TV Cast receiver & starting live stream...");
            string title = $"UniCast PC ({Environment.MachineName})";
            await client.LaunchAndLoadLiveStreamAsync(server.StreamUrl, server.ContentType, title, cancellationToken);

            string audioTag = server.AudioEnabled ? "Video + Audio" : "Video Only";
            ActiveCastSummary = $"Mirroring • {preset.ShortLabel} • {audioTag}";
            return new ConnectionResult(true, ActiveCastSummary);
        }
        catch (OperationCanceledException)
        {
            await TeardownGoogleCastResourcesAsync(CancellationToken.None);
            return new ConnectionResult(false, "Connection cancelled.");
        }
        catch (Exception ex)
        {
            await TeardownGoogleCastResourcesAsync(CancellationToken.None);
            return new ConnectionResult(false, $"Google Cast error: {ex.Message}");
        }
    }

    private async Task<ConnectionResult> DisconnectGoogleCastAsync(
        Action<string> reportProgress,
        CancellationToken cancellationToken)
    {
        try
        {
            reportProgress("Stopping Cast session on TV...");
            await TeardownGoogleCastResourcesAsync(cancellationToken);
            return new ConnectionResult(true, "Disconnected cleanly.");
        }
        catch (Exception ex)
        {
            return new ConnectionResult(false, $"Disconnect error: {ex.Message}");
        }
    }

    private async Task TeardownGoogleCastResourcesAsync(CancellationToken ct)
    {
        GoogleCastClient? client;
        DesktopStreamServer? server;
        lock (_castLock)
        {
            client = _activeCastClient;
            server = _activeStreamServer;
            _activeCastClient = null;
            _activeStreamServer = null;
            ActiveCastSummary = null;
        }

        if (client != null)
        {
            try { await client.StopReceiverAppAsync(ct); } catch { }
            try { await client.DisposeAsync(); } catch { }
        }

        if (server != null)
        {
            try { await server.DisposeAsync(); } catch { }
        }
    }

    public async Task ShutdownAsync() => await TeardownGoogleCastResourcesAsync(CancellationToken.None);

    // ==================== NATIVE WINDOWS MIRACAST ====================

    private async Task<ConnectionResult> ConnectMiracastAsync(
        AppConfig config,
        Action<string> reportProgress,
        CancellationToken cancellationToken)
    {
        string targetName = !string.IsNullOrWhiteSpace(config.MiracastDeviceName)
            ? config.MiracastDeviceName
            : config.DeviceName!;

        var initial = _displayConfig.GetMiracastDisplayStatus();
        if (initial.IsMiracastActive)
        {
            reportProgress("Wireless display already active — applying Duplicate mode...");
            _displayConfig.ApplyDisplayMode(config.DisplayMode);
            await Task.Delay(400, cancellationToken);
            var verified = _displayConfig.GetMiracastDisplayStatus();
            return new ConnectionResult(true, $"Mirroring to {verified.MiracastMonitorName ?? targetName} ({verified.TopologyName})");
        }

        using var prewarm = _discovery.StartPrewarmWatcher();

        try
        {
            reportProgress($"Opening Windows Miracast stack for {targetName}...");
            AutomationElement? castWindow = await OpenCastFlyoutAsync(cancellationToken);
            if (castWindow == null)
            {
                return new ConnectionResult(false, "Could not open Windows Cast panel. Ensure desktop is unlocked and try again.");
            }

            reportProgress($"Searching for \"{targetName}\"...");
            AutomationElement? targetItem = null;
            bool alreadyConnectedInFlyout = false;
            var scanDeadline = DateTime.UtcNow.AddSeconds(15);

            while (DateTime.UtcNow < scanDeadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                castWindow = FindCastFlyoutWindow() ?? castWindow;
                if (castWindow != null)
                {
                    var match = FindMatchingDeviceItem(castWindow, targetName);
                    if (match.Element != null)
                    {
                        targetItem = match.Element;
                        alreadyConnectedInFlyout = match.IndicatesConnected;
                        break;
                    }
                }
                await Task.Delay(450, cancellationToken);
            }

            if (targetItem == null)
            {
                DismissFlyoutIfOpen();
                return new ConnectionResult(
                    false,
                    $"\"{targetName}\" not found via Miracast. Make sure Screen Mirroring / Miracast is enabled on your TV.");
            }

            if (!alreadyConnectedInFlyout)
            {
                reportProgress($"Connecting to {targetName} via Miracast...");
                if (!InvokeElement(targetItem))
                {
                    return new ConnectionResult(false, $"Found \"{targetName}\" in Windows Cast — click it to connect.", RequiresUserAction: true);
                }
            }

            reportProgress("Establishing hardware-accelerated Miracast video & audio link...");
            var connectDeadline = DateTime.UtcNow.AddSeconds(25);
            bool pinNoticeSent = false;

            while (DateTime.UtcNow < connectDeadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var status = _displayConfig.GetMiracastDisplayStatus();
                if (status.IsMiracastActive)
                {
                    await Task.Delay(1000, cancellationToken);
                    reportProgress($"Setting {FormatModeName(config.DisplayMode)} mode...");
                    _displayConfig.ApplyDisplayMode(config.DisplayMode);
                    await Task.Delay(450, cancellationToken);
                    DismissFlyoutIfOpen();

                    var finalState = _displayConfig.GetMiracastDisplayStatus();
                    return new ConnectionResult(true, $"Mirroring to {finalState.MiracastMonitorName ?? targetName} ({finalState.TopologyName})");
                }

                if (!pinNoticeSent && IsPinPromptVisible())
                {
                    pinNoticeSent = true;
                    reportProgress("Enter the PIN shown on your TV to complete pairing...");
                    connectDeadline = DateTime.UtcNow.AddSeconds(35);
                }

                await Task.Delay(400, cancellationToken);
            }

            return new ConnectionResult(false, "Timed out waiting for TV to accept Miracast. Check TV screen for an Allow/Accept prompt.");
        }
        catch (OperationCanceledException)
        {
            DismissFlyoutIfOpen();
            return new ConnectionResult(false, "Connection cancelled.");
        }
        catch (Exception ex)
        {
            return new ConnectionResult(false, $"Miracast error: {ex.Message}");
        }
    }

    private async Task<ConnectionResult> DisconnectMiracastAsync(
        Action<string> reportProgress,
        CancellationToken cancellationToken)
    {
        try
        {
            reportProgress("Disconnecting wireless display...");
            if (TryClickMiracastBannerDisconnect() && await WaitForMiracastGoneAsync(TimeSpan.FromSeconds(4), cancellationToken))
                return new ConnectionResult(true, "Disconnected cleanly.");

            var castWindow = await OpenCastFlyoutAsync(cancellationToken);
            if (castWindow != null)
            {
                await Task.Delay(450, cancellationToken);
                var disconnectBtn = FindDisconnectButton(castWindow);
                if (disconnectBtn != null)
                {
                    InvokeElement(disconnectBtn);
                    await Task.Delay(500, cancellationToken);
                }
                DismissFlyoutIfOpen();

                if (await WaitForMiracastGoneAsync(TimeSpan.FromSeconds(4), cancellationToken))
                    return new ConnectionResult(true, "Disconnected cleanly.");
            }

            if (_displayConfig.GetMiracastDisplayStatus().IsMiracastActive)
            {
                reportProgress("Switching back to PC screen only...");
                _displayConfig.SwitchToPcOnly();
                await Task.Delay(800, cancellationToken);
            }

            return _displayConfig.GetMiracastDisplayStatus().IsMiracastActive
                ? new ConnectionResult(false, "Display still reports active. Click Disconnect on the Windows Cast bar.")
                : new ConnectionResult(true, "Disconnected.");
        }
        catch (OperationCanceledException)
        {
            return new ConnectionResult(false, "Disconnect cancelled.");
        }
        catch (Exception ex)
        {
            return new ConnectionResult(false, $"Disconnect error: {ex.Message}");
        }
    }

    public async Task<IReadOnlyList<WirelessDisplayDevice>> ScanCastFlyoutDevicesAsync(CancellationToken cancellationToken)
    {
        var results = new List<WirelessDisplayDevice>();
        var castWindow = await OpenCastFlyoutAsync(cancellationToken);
        if (castWindow == null) return results;

        try
        {
            await Task.Delay(3500, cancellationToken);
            castWindow = FindCastFlyoutWindow() ?? castWindow;
            if (castWindow != null)
            {
                foreach (var (name, subtitle, isConnected) in ExtractCastListItems(castWindow))
                {
                    results.Add(new WirelessDisplayDevice
                    {
                        Id = $"WindowsCast#{name}",
                        Name = name,
                        MiracastName = name,
                        Brand = WirelessDisplayDevice.DetectBrand(name, null, null, subtitle),
                        Transport = DeviceTransport.Miracast,
                        SupportsMiracast = true,
                        Protocol = string.IsNullOrWhiteSpace(subtitle) ? "Miracast" : subtitle,
                        IsConnected = isConnected,
                        Source = "WindowsCast"
                    });
                }
            }
        }
        finally
        {
            DismissFlyoutIfOpen();
        }
        return results;
    }

    public static void OpenWindowsCastPanelManual()
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = "ms-settings-connectabledevices:devicediscovery", UseShellExecute = true });
        }
        catch { SendWinK(); }
    }

    private async Task<bool> WaitForMiracastGoneAsync(TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (!_displayConfig.GetMiracastDisplayStatus().IsMiracastActive) return true;
            await Task.Delay(300, ct);
        }
        return !_displayConfig.GetMiracastDisplayStatus().IsMiracastActive;
    }

    private async Task<AutomationElement?> OpenCastFlyoutAsync(CancellationToken ct)
    {
        var existing = FindCastFlyoutWindow();
        if (existing != null && LooksLikeCastPanel(existing)) return existing;

        try { Process.Start(new ProcessStartInfo { FileName = "ms-settings-connectabledevices:devicediscovery", UseShellExecute = true }); }
        catch { }

        var uriDeadline = DateTime.UtcNow.AddMilliseconds(1500);
        while (DateTime.UtcNow < uriDeadline)
        {
            ct.ThrowIfCancellationRequested();
            var win = FindCastFlyoutWindow();
            if (win != null) return win;
            await Task.Delay(200, ct);
        }

        SendWinK();
        var keyDeadline = DateTime.UtcNow.AddMilliseconds(1800);
        while (DateTime.UtcNow < keyDeadline)
        {
            ct.ThrowIfCancellationRequested();
            var win = FindCastFlyoutWindow();
            if (win != null) return win;
            await Task.Delay(200, ct);
        }

        return null;
    }

    private static AutomationElement? FindCastFlyoutWindow()
    {
        int currentPid = Environment.ProcessId;
        try
        {
            IntPtr fg = GetForegroundWindow();
            if (fg != IntPtr.Zero)
            {
                GetWindowThreadProcessId(fg, out uint pid);
                if (pid != 0 && pid != currentPid && IsCastHostWindow(GetProcessNameSafe((int)pid), GetClassNameSafe(fg)))
                {
                    var el = AutomationElement.FromHandle(fg);
                    if (el != null && HasValidBounds(el)) return el;
                }
            }
        }
        catch { }

        try
        {
            var walker = TreeWalker.ControlViewWalker;
            var child = walker.GetFirstChild(AutomationElement.RootElement);
            int guard = 0;
            while (child != null && guard++ < 80)
            {
                try
                {
                    int pid = child.Current.ProcessId;
                    if (pid != currentPid)
                    {
                        string procName = GetProcessNameSafe(pid);
                        string cls = child.Current.ClassName ?? "";
                        string name = child.Current.Name ?? "";
                        if ((IsCastHostWindow(procName, cls) || cls.Equals("ControlCenterWindow", StringComparison.OrdinalIgnoreCase)) &&
                            HasValidBounds(child))
                        {
                            if (name.Contains("Quick settings", StringComparison.OrdinalIgnoreCase) ||
                                name.Contains("Cast", StringComparison.OrdinalIgnoreCase) ||
                                name.Contains("Connect", StringComparison.OrdinalIgnoreCase) ||
                                cls.Equals("ControlCenterWindow", StringComparison.OrdinalIgnoreCase) ||
                                LooksLikeCastPanel(child))
                                return child;
                        }
                    }
                }
                catch { }
                child = walker.GetNextSibling(child);
            }
        }
        catch { }
        return null;
    }

    private static bool IsCastHostWindow(string procName, string className)
    {
        if (procName.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase) ||
            procName.Equals("ShellHost", StringComparison.OrdinalIgnoreCase))
            return true;

        if (className.Equals("ControlCenterWindow", StringComparison.OrdinalIgnoreCase) ||
            className.Equals("Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase) ||
            className.Equals("XamlExplorerHostIslandWindow", StringComparison.OrdinalIgnoreCase))
        {
            return CastHostProcessNames.Any(p => procName.Equals(p, StringComparison.OrdinalIgnoreCase))
                || procName.Equals("explorer", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    private static bool LooksLikeCastPanel(AutomationElement win)
    {
        try
        {
            var descendants = win.FindAll(
                TreeScope.Descendants,
                new OrCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)));

            for (int i = 0; i < Math.Min(descendants.Count, 40); i++)
            {
                string n = descendants[i].Current.Name ?? "";
                string aid = descendants[i].Current.AutomationId ?? "";
                if (n.Contains("Cast", StringComparison.OrdinalIgnoreCase) ||
                    n.Contains("Wireless", StringComparison.OrdinalIgnoreCase) ||
                    n.Contains("Available displays", StringComparison.OrdinalIgnoreCase) ||
                    n.Contains("Disconnect", StringComparison.OrdinalIgnoreCase) ||
                    aid.Contains("Cast", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch { }
        return false;
    }

    private static (AutomationElement? Element, bool IndicatesConnected) FindMatchingDeviceItem(AutomationElement castWindow, string savedDeviceName)
    {
        string targetNorm = NormalizeName(savedDeviceName);
        if (string.IsNullOrWhiteSpace(targetNorm)) return (null, false);
        string[] targetTokens = targetNorm.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        try
        {
            var items = castWindow.FindAll(
                TreeScope.Descendants,
                new OrCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)));

            AutomationElement? bestPartial = null;
            bool bestPartialConnected = false;
            int bestScore = 0;

            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                try
                {
                    if (!item.Current.IsEnabled) continue;
                    string combined = GetElementFullText(item);
                    if (string.IsNullOrWhiteSpace(combined) || IsSystemChromeLabel(combined)) continue;

                    string norm = NormalizeName(combined);
                    bool isConnected = combined.Contains("Connected", StringComparison.OrdinalIgnoreCase) &&
                                       !combined.Contains("Disconnected", StringComparison.OrdinalIgnoreCase);

                    if (norm.Contains(targetNorm, StringComparison.OrdinalIgnoreCase) ||
                        targetNorm.Contains(norm, StringComparison.OrdinalIgnoreCase))
                        return (item, isConnected);

                    int hits = targetTokens.Count(t => t.Length >= 2 && norm.Contains(t, StringComparison.OrdinalIgnoreCase));
                    if (hits > 0 && hits >= Math.Max(1, targetTokens.Length - 1) && hits > bestScore)
                    {
                        bestScore = hits;
                        bestPartial = item;
                        bestPartialConnected = isConnected;
                    }
                }
                catch { }
            }
            return (bestPartial, bestPartialConnected);
        }
        catch { return (null, false); }
    }

    private static List<(string Name, string Subtitle, bool IsConnected)> ExtractCastListItems(AutomationElement castWindow)
    {
        var list = new List<(string, string, bool)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var items = castWindow.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem));
            for (int i = 0; i < items.Count; i++)
            {
                try
                {
                    var item = items[i];
                    var texts = GetChildTextStrings(item);
                    string primaryName = texts.Count > 0 ? texts[0] : (item.Current.Name ?? "").Split(',', '\r', '\n')[0].Trim();
                    if (string.IsNullOrWhiteSpace(primaryName) || IsSystemChromeLabel(primaryName) || !seen.Add(primaryName)) continue;

                    string full = string.Join(" ", texts);
                    string subtitle = texts.Count > 1 ? string.Join(" • ", texts.Skip(1)) : "Miracast";
                    bool connected = full.Contains("Connected", StringComparison.OrdinalIgnoreCase) &&
                                     !full.Contains("Disconnected", StringComparison.OrdinalIgnoreCase);
                    list.Add((primaryName, subtitle, connected));
                }
                catch { }
            }
        }
        catch { }
        return list;
    }

    private static bool TryClickMiracastBannerDisconnect()
    {
        try
        {
            var walker = TreeWalker.ControlViewWalker;
            var child = walker.GetFirstChild(AutomationElement.RootElement);
            int guard = 0;
            while (child != null && guard++ < 80)
            {
                try
                {
                    string proc = GetProcessNameSafe(child.Current.ProcessId);
                    if (CastHostProcessNames.Any(p => proc.Equals(p, StringComparison.OrdinalIgnoreCase)) || proc.Equals("explorer", StringComparison.OrdinalIgnoreCase))
                    {
                        var rect = child.Current.BoundingRectangle;
                        if (!rect.IsEmpty && rect.Top <= 60 && rect.Height is > 20 and < 140)
                        {
                            var btn = FindDisconnectButton(child);
                            if (btn != null && InvokeElement(btn)) return true;
                        }
                    }
                }
                catch { }
                child = walker.GetNextSibling(child);
            }
        }
        catch { }
        return false;
    }

    private static AutomationElement? FindDisconnectButton(AutomationElement container)
    {
        try
        {
            var buttons = container.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
            for (int i = 0; i < buttons.Count; i++)
            {
                try
                {
                    string name = buttons[i].Current.Name ?? "";
                    string aid = buttons[i].Current.AutomationId ?? "";
                    if (name.Contains("Disconnect", StringComparison.OrdinalIgnoreCase) || aid.Contains("Disconnect", StringComparison.OrdinalIgnoreCase))
                        return buttons[i];
                }
                catch { }
            }
        }
        catch { }
        return null;
    }

    private static bool IsPinPromptVisible()
    {
        try
        {
            var win = FindCastFlyoutWindow();
            return win != null && win.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit)).Count > 0;
        }
        catch { return false; }
    }

    private static bool InvokeElement(AutomationElement element)
    {
        try
        {
            if (element.TryGetCurrentPattern(InvokePattern.Pattern, out object invObj) && invObj is InvokePattern invoke)
            {
                invoke.Invoke();
                return true;
            }
        }
        catch { }

        try
        {
            if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object selObj) && selObj is SelectionItemPattern select)
            {
                select.Select();
                try { element.SetFocus(); } catch { }
                SendKey(VK_RETURN);
                return true;
            }
        }
        catch { }

        try
        {
            if (element.TryGetClickablePoint(out var pt))
            {
                ClickPointAndRestoreCursor((int)pt.X, (int)pt.Y);
                return true;
            }
        }
        catch { }

        return false;
    }

    private static void DismissFlyoutIfOpen()
    {
        try
        {
            if (IsPinPromptVisible()) return;
            if (FindCastFlyoutWindow() != null) SendKey(VK_ESCAPE);
        }
        catch { }
    }

    private static string GetElementFullText(AutomationElement el)
    {
        var parts = new List<string>();
        string own = el.Current.Name ?? "";
        if (!string.IsNullOrWhiteSpace(own)) parts.Add(own.Trim());
        parts.AddRange(GetChildTextStrings(el));
        return string.Join(" ", parts.Distinct(StringComparer.OrdinalIgnoreCase));
    }

    private static List<string> GetChildTextStrings(AutomationElement el)
    {
        var texts = new List<string>();
        try
        {
            var nodes = el.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
            for (int i = 0; i < nodes.Count; i++)
            {
                string t = nodes[i].Current.Name?.Trim() ?? "";
                if (!string.IsNullOrWhiteSpace(t)) texts.Add(t);
            }
        }
        catch { }
        return texts;
    }

    private static bool IsSystemChromeLabel(string text)
    {
        string t = text.Trim();
        return t.Equals("Back", StringComparison.OrdinalIgnoreCase)
            || t.Equals("Close", StringComparison.OrdinalIgnoreCase)
            || t.Equals("More display settings", StringComparison.OrdinalIgnoreCase)
            || t.Equals("Find other types of devices", StringComparison.OrdinalIgnoreCase)
            || t.Equals("Cast", StringComparison.OrdinalIgnoreCase)
            || t.Equals("Duplicate", StringComparison.OrdinalIgnoreCase)
            || t.Equals("Extend", StringComparison.OrdinalIgnoreCase)
            || t.Equals("PC screen only", StringComparison.OrdinalIgnoreCase)
            || t.Equals("Second screen only", StringComparison.OrdinalIgnoreCase)
            || t.Equals("Disconnect", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeName(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s) sb.Append(char.IsLetterOrDigit(c) || char.IsWhiteSpace(c) ? char.ToLowerInvariant(c) : ' ');
        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static string FormatModeName(PreferredDisplayMode mode) => mode switch
    {
        PreferredDisplayMode.Duplicate => "Duplicate",
        PreferredDisplayMode.Extend => "Extend",
        PreferredDisplayMode.ExternalOnly => "TV Only",
        _ => "Duplicate"
    };

    private static bool HasValidBounds(AutomationElement el)
    {
        try { var r = el.Current.BoundingRectangle; return !r.IsEmpty && r.Width > 10 && r.Height > 10; }
        catch { return false; }
    }

    private static string GetProcessNameSafe(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return p.ProcessName; }
        catch { return string.Empty; }
    }

    private static string GetClassNameSafe(IntPtr hWnd)
    {
        var sb = new StringBuilder(256);
        _ = GetClassName(hWnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private const ushort VK_LWIN = 0x5B;
    private const ushort VK_K = 0x4B;
    private const ushort VK_ESCAPE = 0x1B;
    private const ushort VK_RETURN = 0x0D;
    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;

    private static void SendWinK()
    {
        var inputs = new INPUT[]
        {
            MakeKeyInput(VK_LWIN, false), MakeKeyInput(VK_K, false),
            MakeKeyInput(VK_K, true), MakeKeyInput(VK_LWIN, true)
        };
        _ = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    private static void SendKey(ushort vk)
    {
        var inputs = new INPUT[] { MakeKeyInput(vk, false), MakeKeyInput(vk, true) };
        _ = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    private static void ClickPointAndRestoreCursor(int x, int y)
    {
        GetCursorPos(out POINT oldPos);
        SetCursorPos(x, y);
        Thread.Sleep(40);
        var inputs = new INPUT[]
        {
            new() { type = INPUT_MOUSE, u = new InputUnion { mi = new MOUSEINPUT { dwFlags = MOUSEEVENTF_LEFTDOWN } } },
            new() { type = INPUT_MOUSE, u = new InputUnion { mi = new MOUSEINPUT { dwFlags = MOUSEEVENTF_LEFTUP } } }
        };
        _ = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        Thread.Sleep(40);
        SetCursorPos(oldPos.X, oldPos.Y);
    }

    private static INPUT MakeKeyInput(ushort vk, bool keyUp) => new()
    {
        type = INPUT_KEYBOARD,
        u = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = keyUp ? KEYEVENTF_KEYUP : 0 } }
    };

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetCursorPos(int X, int Y);

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)] private struct INPUT { public uint type; public InputUnion u; }
    [StructLayout(LayoutKind.Explicit)] private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }
    [StructLayout(LayoutKind.Sequential)] private struct MOUSEINPUT { public int dx; public int dy; public uint mouseData; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct HARDWAREINPUT { public uint uMsg; public ushort wParamL; public ushort wParamH; }
}
