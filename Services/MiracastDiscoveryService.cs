using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UniCastPC.Models;
using Windows.Devices.Enumeration;

namespace UniCastPC.Services;

/// <summary>
/// Universal Smart TV discovery combining:
/// 1. LAN Google Cast (_googlecast._tcp.local, port 8009) & SSDP/DIAL/UPnP Smart TVs
/// 2. Native Windows WinRT Miracast / Wi-Fi Direct / MS-MICE Wireless Displays
/// Automatically unifies dual-protocol TVs so users can switch between Google Cast and Miracast in one click.
/// </summary>
public sealed class MiracastDiscoveryService
{
    private const string WiFiDirectProtocolGuid = "{0407d24e-53de-4c9a-9ba1-9ced54641188}";
    private const string DnsSdProtocolGuid = "{4526e8c1-8aac-4153-9b16-55e86ada0e54}";
    private const string UpnpProtocolGuid = "{0E261DE4-12F0-46E6-91BA-428607CCEF64}";

    private static readonly string[] AepProperties =
    {
        "System.Devices.Aep.ProtocolId",
        "System.Devices.Aep.DeviceAddress",
        "System.Devices.Aep.IsConnected",
        "System.Devices.Aep.IsPaired",
        "System.Devices.Aep.IsPresent",
        "System.Devices.Aep.CanPair",
        "System.Devices.Aep.Category",
        "System.Devices.Aep.ContainerId",
        "System.Devices.WiFiDirect.Services",
        "System.Devices.WiFiDirect.MiracastVersion",
        "System.Devices.WiFiDirect.IsMiracastLcpSupported"
    };

    private static readonly string[] ContainerProperties =
    {
        "System.Devices.AepContainer.ProtocolIds",
        "System.Devices.AepContainer.Categories",
        "System.Devices.AepContainer.IsPresent",
        "System.Devices.AepContainer.SupportsVideo",
        "System.Devices.AepContainer.SupportsAudio"
    };

    private readonly DisplayConfigService _displayConfig;
    private readonly LanCastDiscoveryService _lanCastDiscovery;

    public MiracastDiscoveryService(DisplayConfigService displayConfig, LanCastDiscoveryService lanCastDiscovery)
    {
        _displayConfig = displayConfig;
        _lanCastDiscovery = lanCastDiscovery;
    }

    public async Task<IReadOnlyList<WirelessDisplayDevice>> DiscoverAsync(
        TimeSpan duration,
        Action<WirelessDisplayDevice>? onDeviceFound,
        CancellationToken cancellationToken)
    {
        var lockObj = new object();
        var unified = new List<WirelessDisplayDevice>();

        void Upsert(WirelessDisplayDevice candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate.Name)) return;

            WirelessDisplayDevice emitted;
            lock (lockObj)
            {
                var existing = FindMatchingExisting(unified, candidate);
                if (existing == null)
                {
                    unified.Add(candidate);
                    emitted = candidate;
                }
                else
                {
                    MergeInto(existing, candidate);
                    emitted = existing;
                }
            }
            onDeviceFound?.Invoke(emitted);
        }

        // 0. Currently active Win32 CCD Miracast display
        var activeDisplay = _displayConfig.GetMiracastDisplayStatus();
        if (activeDisplay.IsMiracastActive && !string.IsNullOrWhiteSpace(activeDisplay.MiracastMonitorName))
        {
            Upsert(new WirelessDisplayDevice
            {
                Id = $"MiracastActive#{activeDisplay.MiracastMonitorName}",
                Name = activeDisplay.MiracastMonitorName,
                MiracastName = activeDisplay.MiracastMonitorName,
                Brand = WirelessDisplayDevice.DetectBrand(activeDisplay.MiracastMonitorName, null, null, null),
                Transport = DeviceTransport.Miracast,
                SupportsMiracast = true,
                Protocol = "Miracast (Active)",
                IsConnected = true,
                Source = "CCD"
            });
        }

        var watchers = new List<DeviceWatcher>();

        try
        {
            var lanScanTask = _lanCastDiscovery.DiscoverAsync(duration, Upsert, cancellationToken);

            string aqsMiracast =
                $"System.Devices.Aep.ProtocolId:=\"{WiFiDirectProtocolGuid}\" AND System.Devices.WiFiDirect.Services:~=\"Miracast\"";
            watchers.Add(StartAepWatcher(aqsMiracast, isMiracastQuery: true, Upsert));

            string aqsWfdAll = $"System.Devices.Aep.ProtocolId:=\"{WiFiDirectProtocolGuid}\"";
            watchers.Add(StartAepWatcher(aqsWfdAll, isMiracastQuery: false, Upsert));

            string aqsDnsSd = $"System.Devices.Aep.ProtocolId:=\"{DnsSdProtocolGuid}\"";
            watchers.Add(StartAepWatcher(aqsDnsSd, isMiracastQuery: false, Upsert));

            string aqsCast =
                $"(System.Devices.AepContainer.ProtocolIds:~~\"{WiFiDirectProtocolGuid}\" AND System.Devices.AepContainer.IsPresent:=System.StructuredQueryType.Boolean#True) OR " +
                $"(System.Devices.AepContainer.ProtocolIds:~~\"{UpnpProtocolGuid}\" AND System.Devices.AepContainer.Categories:~~Multimedia.DMR AND System.Devices.AepContainer.SupportsVideo:=System.StructuredQueryType.Boolean#True)";
            watchers.Add(StartContainerWatcher(aqsCast, Upsert));

            await Task.WhenAll(lanScanTask, Task.Delay(duration, cancellationToken));
        }
        catch (OperationCanceledException) { }
        finally
        {
            foreach (var w in watchers)
            {
                try
                {
                    if (w.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                        w.Stop();
                }
                catch { }
            }
        }

        lock (lockObj)
        {
            return unified
                .OrderByDescending(d => d.SortPriority)
                .ThenBy(d => d.DisplayTitle, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    private static WirelessDisplayDevice? FindMatchingExisting(List<WirelessDisplayDevice> list, WirelessDisplayDevice c)
    {
        // 1. Same LAN IP
        if (!string.IsNullOrWhiteSpace(c.IpAddress))
        {
            var byIp = list.FirstOrDefault(x => x.IpAddress.Equals(c.IpAddress, StringComparison.OrdinalIgnoreCase));
            if (byIp != null) return byIp;
        }

        // 2. Same Wi-Fi Direct MAC
        if (!string.IsNullOrWhiteSpace(c.DeviceAddress))
        {
            var byMac = list.FirstOrDefault(x => x.DeviceAddress.Equals(c.DeviceAddress, StringComparison.OrdinalIgnoreCase));
            if (byMac != null) return byMac;
        }

        // 3. Exact normalized name match (merges dual-protocol TVs advertising Google Cast + Miracast!)
        string cNorm = NormalizeTokens(c.Name);
        if (cNorm.Length >= 4)
        {
            var byName = list.FirstOrDefault(x =>
            {
                string xNorm = NormalizeTokens(x.Name);
                return xNorm.Equals(cNorm, StringComparison.OrdinalIgnoreCase) ||
                       (cNorm.Length >= 6 && xNorm.Length >= 6 &&
                        (xNorm.Contains(cNorm, StringComparison.OrdinalIgnoreCase) ||
                         cNorm.Contains(xNorm, StringComparison.OrdinalIgnoreCase)));
            });
            if (byName != null) return byName;
        }

        return null;
    }

    private static void MergeInto(WirelessDisplayDevice existing, WirelessDisplayDevice c)
    {
        if (c.SupportsGoogleCast)
        {
            existing.SupportsGoogleCast = true;
            existing.Transport = DeviceTransport.GoogleCast;
            existing.IpAddress = !string.IsNullOrWhiteSpace(c.IpAddress) ? c.IpAddress : existing.IpAddress;
            existing.Port = c.Port > 0 ? c.Port : 8009;
            existing.SupportsVideoCast = c.SupportsVideoCast;
            if (!string.IsNullOrWhiteSpace(c.Id) && !c.Id.StartsWith("GoogleCast#", StringComparison.OrdinalIgnoreCase))
                existing.Id = c.Id;
        }

        if (c.SupportsMiracast)
        {
            existing.SupportsMiracast = true;
            if (string.IsNullOrWhiteSpace(existing.MiracastName))
                existing.MiracastName = !string.IsNullOrWhiteSpace(c.MiracastName) ? c.MiracastName : c.Name;
            if (!existing.SupportsGoogleCast)
                existing.Transport = DeviceTransport.Miracast;
        }

        if (c.SupportsDial)
        {
            existing.SupportsDial = true;
            if (string.IsNullOrWhiteSpace(existing.IpAddress) && !string.IsNullOrWhiteSpace(c.IpAddress))
                existing.IpAddress = c.IpAddress;
            if (string.IsNullOrWhiteSpace(existing.DialLocationUrl) && !string.IsNullOrWhiteSpace(c.DialLocationUrl))
                existing.DialLocationUrl = c.DialLocationUrl;
        }

        if (c.IsConnected) existing.IsConnected = true;
        if (c.IsPaired) existing.IsPaired = true;
        if (string.IsNullOrWhiteSpace(existing.DeviceAddress) && !string.IsNullOrWhiteSpace(c.DeviceAddress))
            existing.DeviceAddress = c.DeviceAddress;
        if (string.IsNullOrWhiteSpace(existing.ModelName) && !string.IsNullOrWhiteSpace(c.ModelName))
            existing.ModelName = c.ModelName;
        if (string.IsNullOrWhiteSpace(existing.Manufacturer) && !string.IsNullOrWhiteSpace(c.Manufacturer))
            existing.Manufacturer = c.Manufacturer;

        // Keep cleaner non-generic friendly name
        if (!IsGenericName(c.Name) && (IsGenericName(existing.Name) || c.Source == "mDNS"))
            existing.Name = c.Name;

        if (existing.Brand.Equals("Smart TV", StringComparison.OrdinalIgnoreCase) &&
            !c.Brand.Equals("Smart TV", StringComparison.OrdinalIgnoreCase))
            existing.Brand = c.Brand;

        existing.Protocol = existing.ProtocolTag;
        if (!c.IsPrinterOrOther && (existing.SupportsGoogleCast || existing.SupportsMiracast))
            existing.IsPrinterOrOther = false;
    }

    private static bool IsGenericName(string name) =>
        string.IsNullOrWhiteSpace(name) ||
        name.StartsWith("Cast TV (", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Cast Device (", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Smart TV (", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeTokens(string s)
    {
        var chars = s.Where(c => char.IsLetterOrDigit(c) || char.IsWhiteSpace(c)).ToArray();
        return string.Join(' ', new string(chars).Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
    }

    public IDisposable StartPrewarmWatcher()
    {
        string aqs = $"System.Devices.Aep.ProtocolId:=\"{WiFiDirectProtocolGuid}\"";
        var watcher = DeviceInformation.CreateWatcher(aqs, AepProperties, DeviceInformationKind.AssociationEndpoint);
        watcher.Added += (_, _) => { };
        watcher.Updated += (_, _) => { };
        try { watcher.Start(); } catch { }
        return new WatcherHandle(watcher);
    }

    private static DeviceWatcher StartAepWatcher(
        string aqs,
        bool isMiracastQuery,
        Action<WirelessDisplayDevice> upsert)
    {
        var watcher = DeviceInformation.CreateWatcher(aqs, AepProperties, DeviceInformationKind.AssociationEndpoint);
        var byId = new ConcurrentDictionary<string, DeviceInformation>();

        watcher.Added += (_, info) =>
        {
            byId[info.Id] = info;
            var model = MapAepDevice(info, isMiracastQuery);
            if (model != null) upsert(model);
        };

        watcher.Updated += (_, update) =>
        {
            if (byId.TryGetValue(update.Id, out var existing))
            {
                existing.Update(update);
                var model = MapAepDevice(existing, isMiracastQuery);
                if (model != null) upsert(model);
            }
        };

        try { watcher.Start(); } catch { }
        return watcher;
    }

    private static DeviceWatcher StartContainerWatcher(string aqs, Action<WirelessDisplayDevice> upsert)
    {
        var watcher = DeviceInformation.CreateWatcher(aqs, ContainerProperties, DeviceInformationKind.AssociationEndpointContainer);
        watcher.Added += (_, info) =>
        {
            var model = MapContainerDevice(info);
            if (model != null) upsert(model);
        };
        watcher.Updated += (_, _) => { };
        try { watcher.Start(); } catch { }
        return watcher;
    }

    private static WirelessDisplayDevice? MapAepDevice(DeviceInformation info, bool isMiracastQuery)
    {
        if (string.IsNullOrWhiteSpace(info.Name)) return null;

        string protocolGuid = ReadStringProp(info, "System.Devices.Aep.ProtocolId");
        string address = ReadStringProp(info, "System.Devices.Aep.DeviceAddress");
        string categories = ReadStringProp(info, "System.Devices.Aep.Category");
        string services = ReadStringProp(info, "System.Devices.WiFiDirect.Services");
        string miracastVer = ReadStringProp(info, "System.Devices.WiFiDirect.MiracastVersion");
        bool isConnected = ReadBoolProp(info, "System.Devices.Aep.IsConnected");
        bool isPaired = ReadBoolProp(info, "System.Devices.Aep.IsPaired") || (info.Pairing?.IsPaired ?? false);

        bool isMiracast = isMiracastQuery
            || services.Contains("Miracast", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(miracastVer)
            || info.Id.Contains("_display._tcp", StringComparison.OrdinalIgnoreCase)
            || categories.Contains("Display.Monitor", StringComparison.OrdinalIgnoreCase);

        bool isDnsSd = protocolGuid.Contains("4526e8c1", StringComparison.OrdinalIgnoreCase);
        string brand = WirelessDisplayDevice.DetectBrand(info.Name, null, null, categories);

        if (isDnsSd && !isMiracast && brand.Equals("Smart TV", StringComparison.OrdinalIgnoreCase) &&
            !info.Name.Contains("tv", StringComparison.OrdinalIgnoreCase) &&
            !info.Name.Contains("display", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        bool isPrinterOrOther = !isMiracast && IsNonDisplayCategory(categories, info.Name);

        return new WirelessDisplayDevice
        {
            Id = info.Id,
            Name = info.Name.Trim(),
            MiracastName = info.Name.Trim(),
            Brand = brand,
            DeviceAddress = address,
            Category = categories,
            Transport = DeviceTransport.Miracast,
            SupportsMiracast = !isPrinterOrOther,
            Protocol = isMiracast ? "Miracast" : "Wi-Fi Direct",
            IsConnected = isConnected,
            IsPaired = isPaired,
            IsPrinterOrOther = isPrinterOrOther,
            Source = "WinRT"
        };
    }

    private static WirelessDisplayDevice? MapContainerDevice(DeviceInformation info)
    {
        if (string.IsNullOrWhiteSpace(info.Name)) return null;

        string categories = ReadStringProp(info, "System.Devices.AepContainer.Categories");
        string protocols = ReadStringProp(info, "System.Devices.AepContainer.ProtocolIds");
        bool isDmr = categories.Contains("Multimedia.DMR", StringComparison.OrdinalIgnoreCase);
        bool isWfd = protocols.Contains("0407d24e", StringComparison.OrdinalIgnoreCase);
        bool isPrinter = IsNonDisplayCategory(categories, info.Name);
        if (isPrinter && !isDmr) return null;

        return new WirelessDisplayDevice
        {
            Id = info.Id,
            Name = info.Name.Trim(),
            MiracastName = info.Name.Trim(),
            Brand = WirelessDisplayDevice.DetectBrand(info.Name, null, null, categories),
            Category = categories,
            Transport = DeviceTransport.Miracast,
            SupportsMiracast = isWfd || !isPrinter,
            Protocol = isWfd ? "Miracast" : "Smart TV",
            IsPrinterOrOther = isPrinter,
            Source = "Casting"
        };
    }

    private static bool IsNonDisplayCategory(string categories, string name)
    {
        if (categories.Contains("PrintFax", StringComparison.OrdinalIgnoreCase) ||
            categories.Contains("Printer", StringComparison.OrdinalIgnoreCase) ||
            categories.Contains("Scanner", StringComparison.OrdinalIgnoreCase) ||
            categories.Contains("Imaging", StringComparison.OrdinalIgnoreCase))
            return true;

        return name.StartsWith("DCP-", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("MFC-", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("HL-", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("LaserJet", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("DeskJet", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("OfficeJet", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Printer", StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadStringProp(DeviceInformation info, string key)
    {
        if (!info.Properties.TryGetValue(key, out object? val) || val == null) return string.Empty;
        return val switch
        {
            string s => s,
            string[] arr => string.Join(", ", arr),
            Guid g => g.ToString(),
            Guid[] garr => string.Join(", ", garr),
            _ => val.ToString() ?? string.Empty
        };
    }

    private static bool ReadBoolProp(DeviceInformation info, string key) =>
        info.Properties.TryGetValue(key, out object? val) && val is bool b && b;

    private sealed class WatcherHandle : IDisposable
    {
        private readonly DeviceWatcher _watcher;
        public WatcherHandle(DeviceWatcher watcher) => _watcher = watcher;
        public void Dispose()
        {
            try
            {
                if (_watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                    _watcher.Stop();
            }
            catch { }
        }
    }
}
