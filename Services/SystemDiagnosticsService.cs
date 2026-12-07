using System;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using UniCastPC.Models;
using Windows.Devices.Enumeration;
using Windows.Media.Devices;

namespace UniCastPC.Services;

public sealed record SystemReadiness(
    string GpuName,
    EncoderProbeResult Encoder,
    bool MiracastSupported,
    bool FfmpegAvailable,
    string? FfmpegPath,
    bool FirewallRuleConfigured,
    string NetworkProfileName,
    string NetworkCategory,
    string WifiBand,
    string DefaultAudioOutput,
    StreamQualityPreset RecommendedPreset,
    string RecommendationReason,
    string Summary
)
{
    public bool IsPublicNetwork => NetworkCategory.Equals("Public", StringComparison.OrdinalIgnoreCase);
    public bool NeedsAutoFix => !FirewallRuleConfigured || IsPublicNetwork;
}

public sealed class SystemDiagnosticsService
{
    public const string FirewallRuleName = "UniCast PC LAN Stream (TCP-In)";

    public async Task<SystemReadiness> CheckReadinessAsync(CancellationToken ct = default)
    {
        var audioTask = GetDefaultAudioOutputNameAsync();
        var encoderTask = DesktopStreamServer.ProbeBestEncoderAsync(ct);

        string gpuName = await Task.Run(ReadPrimaryGpuName, ct);
        string? ffmpeg = DesktopStreamServer.ResolveFfmpegPath();
        bool ffOk = !string.IsNullOrWhiteSpace(ffmpeg);

        var miracastTask = Task.Run(CheckNetshWirelessDisplaySupport, ct);
        var wifiBandTask = Task.Run(ReadWifiBand, ct);
        var netProfileTask = Task.Run(ReadActiveNetworkProfile, ct);
        var fwTask = Task.Run(CheckFirewallRuleExists, ct);

        await Task.WhenAll(audioTask, encoderTask, miracastTask, wifiBandTask, netProfileTask, fwTask);

        var encoder = encoderTask.Result;
        bool miracastOk = miracastTask.Result;
        string wifiBand = wifiBandTask.Result;
        var (netName, netCat) = netProfileTask.Result;
        bool fwOk = fwTask.Result;
        string audioName = audioTask.Result;

        var (recPreset, recReason) = RecommendPreset(encoder, wifiBand, gpuName);
        string summary = ffOk
            ? $"{encoder.DisplayName} • {wifiBand}"
            : "FFmpeg missing — click Fix or install FFmpeg";

        return new SystemReadiness(
            gpuName,
            encoder,
            miracastOk,
            ffOk,
            ffmpeg,
            fwOk,
            netName,
            netCat,
            wifiBand,
            audioName,
            recPreset,
            recReason,
            summary);
    }

    public async Task<(bool Success, string Message)> FixFirewallAndNetworkAsync(CancellationToken ct = default)
    {
        try
        {
            string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "UniCastPC.exe");
            string escapedExe = exePath.Replace("'", "''");

            // Add LocalSubnet inbound TCP rule for UniCastPC.exe + set active LAN/Wi-Fi profile to Private
            string psScript =
                $"$ErrorActionPreference='SilentlyContinue';" +
                $"Get-NetFirewallRule -DisplayName '{FirewallRuleName}' | Remove-NetFirewallRule;" +
                $"New-NetFirewallRule -DisplayName '{FirewallRuleName}' -Direction Inbound -Action Allow -Protocol TCP -Program '{escapedExe}' -RemoteAddress LocalSubnet -Profile Any -Description 'Allows local Smart TVs to receive live UniCast PC mirror streams' | Out-Null;" +
                $"Get-NetConnectionProfile | Where-Object {{ $_.NetworkCategory -eq 'Public' }} | Set-NetConnectionProfile -NetworkCategory Private;";

            bool isAdmin = IsRunningAsAdministrator();
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -Command \"{psScript}\"",
                UseShellExecute = !isAdmin,
                Verb = isAdmin ? "" : "runas",
                CreateNoWindow = isAdmin,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            using var proc = Process.Start(psi);
            if (proc == null) return (false, "Could not launch system setup command.");
            await proc.WaitForExitAsync(ct);

            return proc.ExitCode == 0
                ? (true, "Firewall rule added and network profile configured.")
                : (false, $"Configuration exited with code {proc.ExitCode}.");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return (false, "Administrator permission was cancelled.");
        }
        catch (Exception ex)
        {
            return (false, $"Auto-fix failed: {ex.Message}");
        }
    }

    public static bool CreateDesktopShortcut()
    {
        try
        {
            string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "UniCastPC.exe");
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string lnkPath = Path.Combine(desktop, "UniCast PC.lnk");
            string workDir = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;

            string escapedLnk = lnkPath.Replace("'", "''");
            string escapedExe = exePath.Replace("'", "''");
            string escapedDir = workDir.Replace("'", "''");

            string cmd =
                $"$w=New-Object -ComObject WScript.Shell;" +
                $"$s=$w.CreateShortcut('{escapedLnk}');" +
                $"$s.TargetPath='{escapedExe}';" +
                $"$s.WorkingDirectory='{escapedDir}';" +
                $"$s.IconLocation='{escapedExe},0';" +
                $"$s.Description='UniCast PC — Universal Smart TV Wireless Mirroring';" +
                $"$s.Save()";

            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -Command \"{cmd}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            });
            p?.WaitForExit(5000);
            return File.Exists(lnkPath);
        }
        catch
        {
            return false;
        }
    }

    public async Task<string> GetDefaultAudioOutputNameAsync()
    {
        try
        {
            string id = MediaDevice.GetDefaultAudioRenderId(AudioDeviceRole.Default);
            if (!string.IsNullOrWhiteSpace(id))
            {
                var info = await DeviceInformation.CreateFromIdAsync(id);
                if (info != null && !string.IsNullOrWhiteSpace(info.Name)) return info.Name;
            }
        }
        catch { }
        return "System Default";
    }

    private static (StreamQualityPreset Preset, string Reason) RecommendPreset(
        EncoderProbeResult encoder,
        string wifiBand,
        string gpuName)
    {
        bool is24Ghz = wifiBand.Contains("2.4", StringComparison.OrdinalIgnoreCase);
        bool isFastNet = wifiBand.Contains("5", StringComparison.OrdinalIgnoreCase) ||
                         wifiBand.Contains("6", StringComparison.OrdinalIgnoreCase) ||
                         wifiBand.Contains("Ethernet", StringComparison.OrdinalIgnoreCase);
        bool isWeakGpu = !encoder.IsHardware &&
                         (gpuName.Contains("Intel(R) HD", StringComparison.OrdinalIgnoreCase) ||
                          gpuName.Contains("Basic Display", StringComparison.OrdinalIgnoreCase));

        if (encoder.IsHardware && isFastNet)
        {
            return (StreamQualityPreset.Sharp1080p, $"Hardware {encoder.CodecName} + {wifiBand} detected.");
        }

        if (isWeakGpu && is24Ghz)
        {
            return (StreamQualityPreset.Balanced720p, "Optimized for integrated GPU + 2.4GHz Wi-Fi (pick Ultra-Fast 540p if Wi-Fi is busy).");
        }

        if (is24Ghz)
        {
            return (StreamQualityPreset.Balanced720p, "Best smoothness & low latency on 2.4GHz Wi-Fi.");
        }

        return (StreamQualityPreset.Balanced720p, "Balanced sharpness and low latency for most Smart TVs.");
    }

    private static string ReadPrimaryGpuName()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\0000");
            string? desc = key?.GetValue("DriverDesc")?.ToString();
            if (!string.IsNullOrWhiteSpace(desc)) return desc.Trim();
        }
        catch { }
        return "Integrated Graphics";
    }

    private static bool CheckNetshWirelessDisplaySupport()
    {
        string output = RunQuickCommand("netsh.exe", "wlan show drivers");
        return output.Contains("Wireless Display Supported: Yes", StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadWifiBand()
    {
        string output = RunQuickCommand("netsh.exe", "wlan show interfaces");
        if (output.Contains("State", StringComparison.OrdinalIgnoreCase) &&
            output.Contains("connected", StringComparison.OrdinalIgnoreCase))
        {
            var m = Regex.Match(output, @"(?im)^\s*Band\s*:\s*(.+)$");
            if (m.Success) return $"Wi-Fi {m.Groups[1].Value.Trim()}";

            var ch = Regex.Match(output, @"(?im)^\s*Channel\s*:\s*(\d+)");
            if (ch.Success && int.TryParse(ch.Groups[1].Value, out int channel))
            {
                return channel <= 14 ? "Wi-Fi 2.4 GHz" : "Wi-Fi 5 GHz";
            }
            return "Wi-Fi";
        }
        return "Ethernet / LAN";
    }

    private static (string Name, string Category) ReadActiveNetworkProfile()
    {
        string output = RunQuickCommand(
            "powershell.exe",
            "-NoProfile -Command \"Get-NetConnectionProfile | Select-Object -First 1 | ForEach-Object { $_.Name + '|' + $_.NetworkCategory }\"");
        string line = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } arr
            ? arr[0].Trim()
            : "";
        string[] parts = line.Split('|');
        if (parts.Length == 2) return (parts[0].Trim(), parts[1].Trim());
        return ("Local Network", "Unknown");
    }

    private static bool CheckFirewallRuleExists()
    {
        string output = RunQuickCommand("netsh.exe", $"advfirewall firewall show rule name=\"{FirewallRuleName}\"");
        if (output.Contains("Enabled:", StringComparison.OrdinalIgnoreCase) &&
            output.Contains("Yes", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return false;
    }

    private static bool IsRunningAsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    private static string RunQuickCommand(string fileName, string arguments)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = arguments,
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            proc.Start();
            string text = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(3500);
            return text;
        }
        catch { return string.Empty; }
    }
}
