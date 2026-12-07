using System;
using System.Text.Json.Serialization;

namespace UniCastPC.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DeviceTransport
{
    GoogleCast,
    Miracast,
    Dial
}

public sealed class WirelessDisplayDevice
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Brand { get; set; } = "Smart TV";
    public string DeviceAddress { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public int Port { get; set; } = 8009;
    public string MiracastName { get; set; } = string.Empty;
    public string ModelName { get; set; } = string.Empty;
    public string Manufacturer { get; set; } = string.Empty;
    public string DialLocationUrl { get; set; } = string.Empty;
    public DeviceTransport Transport { get; set; } = DeviceTransport.Miracast;
    public string Protocol { get; set; } = "Miracast";
    public string Category { get; set; } = string.Empty;

    public bool SupportsGoogleCast { get; set; }
    public bool SupportsMiracast { get; set; }
    public bool SupportsDial { get; set; }
    public bool SupportsVideoCast { get; set; } = true;
    public bool IsPaired { get; set; }
    public bool IsConnected { get; set; }
    public bool IsPrinterOrOther { get; set; }
    public string Source { get; set; } = "LAN";

    public bool SupportsBothProtocols => SupportsGoogleCast && SupportsMiracast;

    public string BrandBadge => string.IsNullOrWhiteSpace(Brand) ? "SMART TV" : Brand.ToUpperInvariant();

    public string ProtocolTag
    {
        get
        {
            if (IsPrinterOrOther) return "Wi-Fi Direct";
            if (SupportsBothProtocols) return "Google Cast + Miracast";
            if (SupportsGoogleCast) return "Google Cast";
            if (SupportsMiracast) return "Miracast";
            return "Smart TV (DIAL)";
        }
    }

    public string ProtocolBadgeColor => SupportsGoogleCast ? "#0EA5E9" : (SupportsMiracast ? "#8B5CF6" : "#64748B");

    public string DisplayTitle
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Brand) &&
                !Brand.Equals("Smart TV", StringComparison.OrdinalIgnoreCase) &&
                !Brand.Equals("Google TV", StringComparison.OrdinalIgnoreCase) &&
                !Brand.Equals("Chromecast", StringComparison.OrdinalIgnoreCase) &&
                !Name.Contains(Brand, StringComparison.OrdinalIgnoreCase))
            {
                return $"{Brand} {Name}";
            }
            return Name;
        }
    }

    public string Subtitle
    {
        get
        {
            string detail = "";
            if (!string.IsNullOrWhiteSpace(IpAddress))
            {
                detail = SupportsGoogleCast ? $"{IpAddress}:{Port}" : IpAddress;
            }
            else if (!string.IsNullOrWhiteSpace(DeviceAddress))
            {
                detail = DeviceAddress;
            }

            string model = string.IsNullOrWhiteSpace(ModelName) ? "" : $" • {ModelName}";
            string conn = IsConnected ? " • Active" : (IsPaired ? " • Paired" : "");
            string left = string.IsNullOrWhiteSpace(detail) ? Protocol : $"{ProtocolTag} • {detail}";
            return $"{left}{model}{conn}";
        }
    }

    public int SortPriority
    {
        get
        {
            int score = 0;
            if (IsConnected) score += 2000;
            if (SupportsBothProtocols) score += 1400;
            else if (SupportsGoogleCast && SupportsVideoCast) score += 1200;
            else if (SupportsMiracast) score += 800;
            else if (SupportsDial) score += 300;

            if (!Brand.Equals("Smart TV", StringComparison.OrdinalIgnoreCase)) score += 150;
            if (IsPaired) score += 50;
            if (IsPrinterOrOther) score -= 1200;
            return score;
        }
    }

    public static string DetectBrand(string? name, string? manufacturer, string? model, string? server)
    {
        string combined = $"{name} {manufacturer} {model} {server}";

        if (ContainsAny(combined, "Philips", "TP Vision", "TPV", "QM163E", "TPM1", "TPM2", "PUS", "PFL", "PFS", "PFT"))
            return "Philips";
        if (ContainsAny(combined, "Samsung", "Tizen", "QN9", "QN8", "QE5", "QE6", "QE7", "UE5", "UE6", "The Frame"))
            return "Samsung";
        if (ContainsAny(combined, "LGE", "WebOS", "[LG]", "LG TV", "LG Electronics", "NanoCell", "OLED55", "OLED65"))
            return "LG";
        if (ContainsAny(combined, "Sony", "BRAVIA", "KD-", "XR-", "KDL-"))
            return "Sony";
        if (ContainsAny(combined, "TCL", "QM8", "C835", "C845"))
            return "TCL";
        if (ContainsAny(combined, "Hisense", "VIDAA", "U7K", "U8K", "U6K"))
            return "Hisense";
        if (ContainsAny(combined, "Vizio", "SmartCast"))
            return "Vizio";
        if (ContainsAny(combined, "Xiaomi", "Mi TV", "Mi Box"))
            return "Xiaomi";
        if (ContainsAny(combined, "SHIELD", "NVIDIA"))
            return "NVIDIA";
        if (ContainsAny(combined, "Panasonic", "VIERA"))
            return "Panasonic";
        if (ContainsAny(combined, "Sharp", "Aquos"))
            return "Sharp";
        if (ContainsAny(combined, "Roku"))
            return "Roku";
        if (ContainsAny(combined, "Chromecast", "Google TV", "Android TV", "Nest Hub"))
            return "Google TV";

        return "Smart TV";
    }

    private static bool ContainsAny(string haystack, params string[] needles)
    {
        foreach (string n in needles)
        {
            if (haystack.Contains(n, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
