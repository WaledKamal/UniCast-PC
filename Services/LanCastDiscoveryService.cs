using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using UniCastPC.Models;

namespace UniCastPC.Services;

/// <summary>
/// Universal LAN Smart TV discovery:
/// - Google Cast (_googlecast._tcp.local, port 8009) via raw mDNS/DNS-SD
/// - SSDP / DIAL / UPnP MediaRenderer (239.255.255.250:1900) with UPnP XML brand & model detection
/// Works across Philips, Samsung, LG, Sony, TCL, Hisense, Android TV, Google TV, and Chromecast.
/// </summary>
public sealed class LanCastDiscoveryService
{
    private static readonly IPAddress MdnsMulticastIp = IPAddress.Parse("224.0.0.251");
    private static readonly IPAddress SsdpMulticastIp = IPAddress.Parse("239.255.255.250");
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMilliseconds(2600) };

    public async Task<IReadOnlyList<WirelessDisplayDevice>> DiscoverAsync(
        TimeSpan duration,
        Action<WirelessDisplayDevice>? onDeviceFound,
        CancellationToken cancellationToken)
    {
        var byIp = new ConcurrentDictionary<string, WirelessDisplayDevice>(StringComparer.OrdinalIgnoreCase);

        void Upsert(WirelessDisplayDevice candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate.Name) && string.IsNullOrWhiteSpace(candidate.IpAddress))
            {
                return;
            }

            string key = !string.IsNullOrWhiteSpace(candidate.IpAddress)
                ? $"lan:{candidate.IpAddress}"
                : $"id:{candidate.Id}";

            var merged = byIp.AddOrUpdate(
                key,
                _ => candidate,
                (_, existing) =>
                {
                    if (candidate.SupportsGoogleCast)
                    {
                        existing.SupportsGoogleCast = true;
                        existing.Transport = DeviceTransport.GoogleCast;
                        existing.Protocol = "Google Cast";
                        existing.Port = candidate.Port > 0 ? candidate.Port : 8009;
                        existing.SupportsVideoCast = candidate.SupportsVideoCast;
                    }
                    if (candidate.SupportsDial) existing.SupportsDial = true;

                    bool candidateNameGeneric = IsGenericFallbackName(candidate.Name);
                    bool existingNameGeneric = IsGenericFallbackName(existing.Name);
                    bool candidateIdReal = IsRealDeviceId(candidate.Id);
                    bool existingIdReal = IsRealDeviceId(existing.Id);

                    if (candidateIdReal && (!existingIdReal || candidate.Source == "mDNS"))
                    {
                        existing.Id = candidate.Id;
                    }
                    else if (string.IsNullOrWhiteSpace(existing.Id) && !string.IsNullOrWhiteSpace(candidate.Id))
                    {
                        existing.Id = candidate.Id;
                    }

                    if (!candidateNameGeneric && (existingNameGeneric || candidate.Source == "mDNS"))
                    {
                        existing.Name = candidate.Name;
                    }
                    else if (string.IsNullOrWhiteSpace(existing.Name) && !string.IsNullOrWhiteSpace(candidate.Name))
                    {
                        existing.Name = candidate.Name;
                    }

                    if (!string.IsNullOrWhiteSpace(candidate.ModelName)) existing.ModelName = candidate.ModelName;
                    if (!string.IsNullOrWhiteSpace(candidate.Manufacturer)) existing.Manufacturer = candidate.Manufacturer;
                    if (!string.IsNullOrWhiteSpace(candidate.DialLocationUrl)) existing.DialLocationUrl = candidate.DialLocationUrl;

                    string detectedBrand = WirelessDisplayDevice.DetectBrand(existing.Name, existing.Manufacturer, existing.ModelName, candidate.Protocol);
                    if (!detectedBrand.Equals("Smart TV", StringComparison.OrdinalIgnoreCase))
                    {
                        existing.Brand = detectedBrand;
                    }
                    else if (!candidate.Brand.Equals("Smart TV", StringComparison.OrdinalIgnoreCase))
                    {
                        existing.Brand = candidate.Brand;
                    }

                    if (!candidate.IsPrinterOrOther) existing.IsPrinterOrOther = false;
                    return existing;
                });

            onDeviceFound?.Invoke(merged);
        }

        using var scanCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        scanCts.CancelAfter(duration);

        var mdnsTask = RunMdnsGoogleCastScanAsync(Upsert, scanCts.Token);
        var ssdpTask = RunSsdpDialScanAsync(Upsert, scanCts.Token);

        try { await Task.WhenAll(mdnsTask, ssdpTask); }
        catch (OperationCanceledException) { }

        return byIp.Values
            .OrderByDescending(d => d.SortPriority)
            .ThenBy(d => d.DisplayTitle, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<(string Ip, int Port)?> ResolveCastEndpointAsync(
        string? savedId,
        string? savedName,
        string? fallbackIp,
        int fallbackPort,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(fallbackIp))
        {
            try
            {
                using var tcp = new TcpClient();
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                probeCts.CancelAfter(700);
                await tcp.ConnectAsync(fallbackIp, fallbackPort > 0 ? fallbackPort : 8009, probeCts.Token);
                if (tcp.Connected)
                {
                    return (fallbackIp, fallbackPort > 0 ? fallbackPort : 8009);
                }
            }
            catch { }
        }

        var found = await DiscoverAsync(TimeSpan.FromSeconds(3.5), null, cancellationToken);
        var castDevices = found.Where(d => d.SupportsGoogleCast && !string.IsNullOrWhiteSpace(d.IpAddress)).ToList();

        var match =
            castDevices.FirstOrDefault(d => !string.IsNullOrWhiteSpace(savedId) && d.Id.Equals(savedId, StringComparison.OrdinalIgnoreCase)) ??
            castDevices.FirstOrDefault(d => !string.IsNullOrWhiteSpace(savedName) &&
                (d.Name.Equals(savedName, StringComparison.OrdinalIgnoreCase) ||
                 d.DisplayTitle.Equals(savedName, StringComparison.OrdinalIgnoreCase) ||
                 d.Name.Contains(savedName, StringComparison.OrdinalIgnoreCase) ||
                 savedName.Contains(d.Name, StringComparison.OrdinalIgnoreCase)));

        if (match != null) return (match.IpAddress, match.Port > 0 ? match.Port : 8009);
        if (!string.IsNullOrWhiteSpace(fallbackIp)) return (fallbackIp, fallbackPort > 0 ? fallbackPort : 8009);
        return null;
    }

    public static string? GetLocalIpForTarget(string targetIp)
    {
        try
        {
            using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            sock.Connect(IPAddress.Parse(targetIp), 8009);
            if (sock.LocalEndPoint is IPEndPoint localEp) return localEp.Address.ToString();
        }
        catch { }
        return GetActiveLocalIpv4Addresses().FirstOrDefault()?.ToString();
    }

    public static List<IPAddress> GetActiveLocalIpv4Addresses()
    {
        var list = new List<IPAddress>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                if (ni.Description.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                    ni.Description.Contains("Wi-Fi Direct", StringComparison.OrdinalIgnoreCase)) continue;

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !IPAddress.IsLoopback(ua.Address) &&
                        !ua.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                    {
                        list.Add(ua.Address);
                    }
                }
            }
        }
        catch { }
        return list;
    }

    private static bool IsGenericFallbackName(string? name) =>
        string.IsNullOrWhiteSpace(name) ||
        name.StartsWith("Cast TV (", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Cast Device (", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Smart TV (", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("LG WebOS TV (", StringComparison.OrdinalIgnoreCase);

    private static bool IsRealDeviceId(string? id) =>
        !string.IsNullOrWhiteSpace(id) &&
        !id.StartsWith("GoogleCast#", StringComparison.OrdinalIgnoreCase) &&
        !id.StartsWith("DIAL#", StringComparison.OrdinalIgnoreCase);

    // ==================== mDNS (_googlecast._tcp.local) ====================

    private async Task RunMdnsGoogleCastScanAsync(Action<WirelessDisplayDevice> upsert, CancellationToken ct)
    {
        byte[] queryMulticast = BuildDnsPtrQuery("_googlecast._tcp.local", unicastResponse: false);
        byte[] queryUnicast = BuildDnsPtrQuery("_googlecast._tcp.local", unicastResponse: true);
        var mdnsEp = new IPEndPoint(MdnsMulticastIp, 5353);
        var sockets = new List<UdpClient>();

        try
        {
            try
            {
                var multiSock = new UdpClient();
                multiSock.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                multiSock.Client.Bind(new IPEndPoint(IPAddress.Any, 5353));
                foreach (var localIp in GetActiveLocalIpv4Addresses())
                {
                    try { multiSock.JoinMulticastGroup(MdnsMulticastIp, localIp); } catch { }
                }
                try { multiSock.JoinMulticastGroup(MdnsMulticastIp); } catch { }
                sockets.Add(multiSock);
            }
            catch { }

            foreach (var localIp in GetActiveLocalIpv4Addresses())
            {
                try { sockets.Add(new UdpClient(new IPEndPoint(localIp, 0))); } catch { }
            }
            if (sockets.Count == 0) sockets.Add(new UdpClient(0));

            var recvTasks = sockets.Select(s => ReceiveMdnsLoopAsync(s, upsert, ct)).ToList();

            for (int burst = 0; burst < 3 && !ct.IsCancellationRequested; burst++)
            {
                foreach (var sock in sockets)
                {
                    try
                    {
                        bool is5353 = sock.Client.LocalEndPoint is IPEndPoint ep && ep.Port == 5353;
                        byte[] pkt = is5353 ? queryMulticast : queryUnicast;
                        await sock.SendAsync(pkt, pkt.Length, mdnsEp);
                    }
                    catch { }
                }
                await Task.Delay(650, ct);
            }

            await Task.WhenAll(recvTasks);
        }
        catch (OperationCanceledException) { }
        finally
        {
            foreach (var s in sockets) { try { s.Dispose(); } catch { } }
        }
    }

    private static async Task ReceiveMdnsLoopAsync(UdpClient sock, Action<WirelessDisplayDevice> upsert, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var res = await sock.ReceiveAsync(ct);
                var parsed = ParseGoogleCastMdnsPacket(res.Buffer, res.RemoteEndPoint.Address);
                if (parsed != null) upsert(parsed);
            }
        }
        catch { }
    }

    private static byte[] BuildDnsPtrQuery(string serviceName, bool unicastResponse)
    {
        var buf = new List<byte>(64) { 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (string label in serviceName.Split('.'))
        {
            byte[] lb = Encoding.ASCII.GetBytes(label);
            buf.Add((byte)lb.Length);
            buf.AddRange(lb);
        }
        buf.Add(0x00);
        buf.Add(0x00); buf.Add(0x0C);
        buf.Add(unicastResponse ? (byte)0x80 : (byte)0x00);
        buf.Add(0x01);
        return buf.ToArray();
    }

    private static WirelessDisplayDevice? ParseGoogleCastMdnsPacket(byte[] packet, IPAddress senderIp)
    {
        if (packet.Length < 12 || (packet[2] & 0x80) == 0) return null;

        int qdCount = (packet[4] << 8) | packet[5];
        int anCount = (packet[6] << 8) | packet[7];
        int nsCount = (packet[8] << 8) | packet[9];
        int arCount = (packet[10] << 8) | packet[11];

        int offset = 12;
        for (int i = 0; i < qdCount; i++)
        {
            if (!TryReadDnsName(packet, ref offset, out _)) return null;
            offset += 4;
            if (offset > packet.Length) return null;
        }

        bool isGoogleCast = false;
        string? instanceName = null;
        int port = 8009;
        string? ipFromA = null;
        var txt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        int totalRecords = anCount + nsCount + arCount;
        for (int i = 0; i < totalRecords && offset < packet.Length; i++)
        {
            if (!TryReadDnsName(packet, ref offset, out string rrName)) break;
            if (offset + 10 > packet.Length) break;

            int type = (packet[offset] << 8) | packet[offset + 1];
            int rdLength = (packet[offset + 8] << 8) | packet[offset + 9];
            offset += 10;

            int rdStart = offset;
            if (rdStart + rdLength > packet.Length) break;

            if (rrName.Contains("_googlecast._tcp", StringComparison.OrdinalIgnoreCase)) isGoogleCast = true;

            if (type == 12)
            {
                int tmp = rdStart;
                if (TryReadDnsName(packet, ref tmp, out string target) &&
                    target.Contains("_googlecast._tcp", StringComparison.OrdinalIgnoreCase))
                {
                    isGoogleCast = true;
                    instanceName ??= target.Split('.')[0];
                }
            }
            else if (type == 33 && rdLength >= 6)
            {
                port = (packet[rdStart + 4] << 8) | packet[rdStart + 5];
                if (rrName.Contains("_googlecast._tcp", StringComparison.OrdinalIgnoreCase))
                {
                    isGoogleCast = true;
                    instanceName ??= rrName.Split('.')[0];
                }
            }
            else if (type == 16)
            {
                int pos = rdStart;
                int rdEnd = rdStart + rdLength;
                while (pos < rdEnd)
                {
                    int len = packet[pos++];
                    if (len == 0 || pos + len > rdEnd) break;
                    string entry = Encoding.UTF8.GetString(packet, pos, len);
                    pos += len;
                    int eq = entry.IndexOf('=');
                    if (eq > 0) txt[entry[..eq]] = entry[(eq + 1)..];
                }
            }
            else if (type == 1 && rdLength == 4)
            {
                ipFromA = new IPAddress(new ReadOnlySpan<byte>(packet, rdStart, 4)).ToString();
            }

            offset = rdStart + rdLength;
        }

        if (!isGoogleCast && !txt.ContainsKey("fn") && !txt.ContainsKey("md")) return null;

        string ip = !string.IsNullOrWhiteSpace(ipFromA) ? ipFromA : senderIp.ToString();
        txt.TryGetValue("fn", out string? friendlyName);
        txt.TryGetValue("md", out string? model);
        txt.TryGetValue("id", out string? castId);
        txt.TryGetValue("ca", out string? capStr);

        bool supportsVideo = true;
        if (int.TryParse(capStr, out int capBits)) supportsVideo = (capBits & 0x01) != 0;

        string name = !string.IsNullOrWhiteSpace(friendlyName)
            ? friendlyName.Trim()
            : (!string.IsNullOrWhiteSpace(instanceName) ? instanceName : $"Cast Device ({ip})");

        string brand = WirelessDisplayDevice.DetectBrand(name, null, model, "Chromecast");

        return new WirelessDisplayDevice
        {
            Id = !string.IsNullOrWhiteSpace(castId) ? castId : $"GoogleCast#{ip}:{port}",
            Name = name,
            Brand = brand,
            IpAddress = ip,
            Port = port > 0 ? port : 8009,
            ModelName = model?.Trim() ?? string.Empty,
            Transport = DeviceTransport.GoogleCast,
            SupportsGoogleCast = true,
            Protocol = "Google Cast",
            SupportsVideoCast = supportsVideo,
            IsPrinterOrOther = !supportsVideo,
            Source = "mDNS"
        };
    }

    private static bool TryReadDnsName(byte[] packet, ref int offset, out string name)
    {
        var sb = new StringBuilder();
        int cur = offset;
        bool jumped = false;
        int safety = 0;

        while (cur < packet.Length && safety++ < 64)
        {
            byte len = packet[cur];
            if (len == 0)
            {
                cur++;
                if (!jumped) offset = cur;
                name = sb.ToString();
                return true;
            }
            if ((len & 0xC0) == 0xC0)
            {
                if (cur + 1 >= packet.Length) { name = ""; return false; }
                int ptr = ((len & 0x3F) << 8) | packet[cur + 1];
                if (!jumped) offset = cur + 2;
                cur = ptr;
                jumped = true;
                continue;
            }
            cur++;
            if (cur + len > packet.Length) { name = ""; return false; }
            if (sb.Length > 0) sb.Append('.');
            sb.Append(Encoding.UTF8.GetString(packet, cur, len));
            cur += len;
        }
        name = "";
        return false;
    }

    // ==================== SSDP / DIAL / UPnP Smart TVs ====================

    private async Task RunSsdpDialScanAsync(Action<WirelessDisplayDevice> upsert, CancellationToken ct)
    {
        var ssdpEp = new IPEndPoint(SsdpMulticastIp, 1900);
        string[] searchTargets =
        {
            "urn:dial-multiscreen-org:service:dial:1",
            "urn:schemas-upnp-org:device:MediaRenderer:1",
            "upnp:rootdevice"
        };

        var seenLocations = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var localIps = GetActiveLocalIpv4Addresses();
        if (localIps.Count == 0) localIps.Add(IPAddress.Any);

        var clients = new List<UdpClient>();
        var tasks = new List<Task>();

        try
        {
            foreach (var localIp in localIps)
            {
                UdpClient udp;
                try { udp = new UdpClient(new IPEndPoint(localIp, 0)); }
                catch { continue; }

                clients.Add(udp);
                tasks.Add(ReceiveSsdpLoopAsync(udp, seenLocations, upsert, ct));

                foreach (string st in searchTargets)
                {
                    string req =
                        $"M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: {st}\r\n\r\n";
                    byte[] bytes = Encoding.ASCII.GetBytes(req);
                    try { await udp.SendAsync(bytes, bytes.Length, ssdpEp); } catch { }
                }
            }

            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException) { }
        finally
        {
            foreach (var c in clients) { try { c.Dispose(); } catch { } }
        }
    }

    private static async Task ReceiveSsdpLoopAsync(
        UdpClient udp,
        ConcurrentDictionary<string, byte> seenLocations,
        Action<WirelessDisplayDevice> upsert,
        CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var res = await udp.ReceiveAsync(ct);
                string text = Encoding.UTF8.GetString(res.Buffer);
                string location = MatchHeader(text, "LOCATION");
                string server = MatchHeader(text, "SERVER");
                string st = MatchHeader(text, "ST");
                string ip = res.RemoteEndPoint.Address.ToString();

                bool isChromecast = server.Contains("Chromecast", StringComparison.OrdinalIgnoreCase) ||
                                    location.Contains(":8008/", StringComparison.OrdinalIgnoreCase);
                bool isSmartTvCandidate = isChromecast ||
                                          st.Contains("dial", StringComparison.OrdinalIgnoreCase) ||
                                          st.Contains("MediaRenderer", StringComparison.OrdinalIgnoreCase) ||
                                          server.Contains("WebOS", StringComparison.OrdinalIgnoreCase) ||
                                          server.Contains("Tizen", StringComparison.OrdinalIgnoreCase) ||
                                          server.Contains("Samsung", StringComparison.OrdinalIgnoreCase) ||
                                          server.Contains("Philips", StringComparison.OrdinalIgnoreCase) ||
                                          server.Contains("Sony", StringComparison.OrdinalIgnoreCase) ||
                                          server.Contains("Roku", StringComparison.OrdinalIgnoreCase) ||
                                          server.Contains("Hisense", StringComparison.OrdinalIgnoreCase) ||
                                          server.Contains("TCL", StringComparison.OrdinalIgnoreCase) ||
                                          server.Contains("TV", StringComparison.OrdinalIgnoreCase);

                if (!isSmartTvCandidate) continue;

                string dedupKey = $"{ip}|{location}";
                if (!seenLocations.TryAdd(dedupKey, 0)) continue;

                _ = Task.Run(() => EnrichSsdpDeviceAsync(ip, location, server, isChromecast, upsert, ct), ct);
            }
        }
        catch { }
    }

    private static async Task EnrichSsdpDeviceAsync(
        string ip,
        string location,
        string server,
        bool isChromecast,
        Action<WirelessDisplayDevice> upsert,
        CancellationToken ct)
    {
        if (isChromecast)
        {
            try
            {
                using var resp = await Http.GetAsync($"http://{ip}:8008/setup/eureka_info", ct);
                if (resp.IsSuccessStatusCode)
                {
                    string json = await resp.Content.ReadAsStringAsync(ct);
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;
                    string name = root.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                    string udn = root.TryGetProperty("ssdp_udn", out var uEl) ? (uEl.GetString() ?? "") : "";
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        upsert(new WirelessDisplayDevice
                        {
                            Id = string.IsNullOrWhiteSpace(udn) ? $"GoogleCast#{ip}:8009" : udn.Replace("-", ""),
                            Name = name.Trim(),
                            Brand = WirelessDisplayDevice.DetectBrand(name, null, null, server),
                            IpAddress = ip,
                            Port = 8009,
                            DialLocationUrl = location,
                            Transport = DeviceTransport.GoogleCast,
                            SupportsGoogleCast = true,
                            SupportsDial = true,
                            Protocol = "Google Cast",
                            SupportsVideoCast = true,
                            Source = "SSDP/Eureka"
                        });
                        return;
                    }
                }
            }
            catch { }
        }

        string friendlyName = "";
        string manufacturer = "";
        string modelName = "";
        string deviceType = "";

        if (!string.IsNullOrWhiteSpace(location))
        {
            try
            {
                using var resp = await Http.GetAsync(location, ct);
                if (resp.IsSuccessStatusCode)
                {
                    string xml = await resp.Content.ReadAsStringAsync(ct);
                    var doc = XDocument.Parse(xml);
                    friendlyName = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "friendlyName")?.Value?.Trim() ?? "";
                    manufacturer = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "manufacturer")?.Value?.Trim() ?? "";
                    modelName = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "modelName")?.Value?.Trim() ?? "";
                    deviceType = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "deviceType")?.Value?.Trim() ?? "";
                }
            }
            catch { }
        }

        // Ignore routers/gateways/printers that responded to upnp:rootdevice
        if (deviceType.Contains("InternetGateway", StringComparison.OrdinalIgnoreCase) ||
            deviceType.Contains("WAN", StringComparison.OrdinalIgnoreCase) ||
            deviceType.Contains("Printer", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string brand = WirelessDisplayDevice.DetectBrand(friendlyName, manufacturer, modelName, server);
        if (string.IsNullOrWhiteSpace(friendlyName))
        {
            if (isChromecast) friendlyName = $"Cast TV ({ip})";
            else if (!brand.Equals("Smart TV", StringComparison.OrdinalIgnoreCase)) friendlyName = $"{brand} Smart TV ({ip})";
            else return;
        }

        upsert(new WirelessDisplayDevice
        {
            Id = isChromecast ? $"GoogleCast#{ip}:8009" : $"DIAL#{ip}",
            Name = friendlyName,
            Brand = brand,
            IpAddress = ip,
            Port = isChromecast ? 8009 : 0,
            Manufacturer = manufacturer,
            ModelName = modelName,
            DialLocationUrl = location,
            Transport = isChromecast ? DeviceTransport.GoogleCast : DeviceTransport.Dial,
            SupportsGoogleCast = isChromecast,
            SupportsDial = true,
            Protocol = isChromecast ? "Google Cast" : "Smart TV (DIAL)",
            SupportsVideoCast = isChromecast,
            IsPrinterOrOther = false,
            Source = "SSDP/DIAL"
        });
    }

    private static string MatchHeader(string raw, string headerName)
    {
        var m = Regex.Match(raw, $@"(?im)^{headerName}:\s*(.+)$");
        return m.Success ? m.Groups[1].Value.Trim() : string.Empty;
    }
}
