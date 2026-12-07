using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using UniCastPC.Models;

namespace UniCastPC.Services;

public sealed record MiracastDisplayState(
    bool IsMiracastActive,
    bool IsMiracastTargetPresent,
    string? MiracastMonitorName,
    int ActivePathCount,
    string TopologyName
);

public sealed class DisplayConfigService
{
    private const uint QDC_ALL_PATHS = 0x00000001;
    private const uint QDC_ONLY_ACTIVE_PATHS = 0x00000002;
    private const uint DISPLAYCONFIG_PATH_ACTIVE = 0x00000001;
    private const uint DISPLAYCONFIG_OUTPUT_TECHNOLOGY_MIRACAST = 15;
    private const int DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME = 2;
    private const int DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_BASE_TYPE = 6;

    [Flags]
    private enum SdcFlags : uint
    {
        TOPOLOGY_INTERNAL = 0x00000001,
        TOPOLOGY_CLONE = 0x00000002,
        TOPOLOGY_EXTEND = 0x00000004,
        TOPOLOGY_EXTERNAL = 0x00000008,
        TOPOLOGY_SUPPLIED = 0x00000010,
        USE_DATABASE_CURRENT = TOPOLOGY_INTERNAL | TOPOLOGY_CLONE | TOPOLOGY_EXTEND | TOPOLOGY_EXTERNAL,
        USE_SUPPLIED_DISPLAY_CONFIG = 0x00000020,
        VALIDATE = 0x00000040,
        APPLY = 0x00000080,
        SAVE_TO_DATABASE = 0x00000200,
        ALLOW_CHANGES = 0x00000400
    }

    public MiracastDisplayState GetMiracastDisplayStatus()
    {
        try
        {
            int err = GetDisplayConfigBufferSizes(QDC_ALL_PATHS, out uint pathCount, out uint modeCount);
            if (err != 0 || pathCount == 0)
            {
                return new MiracastDisplayState(false, false, null, 1, "PC Only");
            }

            var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
            var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
            err = QueryDisplayConfig(QDC_ALL_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
            if (err != 0)
            {
                return new MiracastDisplayState(false, false, null, 1, "PC Only");
            }

            bool miracastActive = false;
            bool miracastPresent = false;
            string? miracastName = null;
            int activePaths = 0;
            var distinctSources = new System.Collections.Generic.HashSet<string>();

            for (int i = 0; i < pathCount; i++)
            {
                var p = paths[i];
                bool active = (p.flags & DISPLAYCONFIG_PATH_ACTIVE) != 0;
                bool isMiracast = IsMiracastPath(p);

                if (active)
                {
                    activePaths++;
                    distinctSources.Add($"{p.sourceInfo.adapterId.HighPart}:{p.sourceInfo.adapterId.LowPart}:{p.sourceInfo.id}");
                }

                if (isMiracast)
                {
                    if (p.targetInfo.targetAvailable || active)
                    {
                        miracastPresent = true;
                        miracastName ??= GetTargetFriendlyName(p.targetInfo.adapterId, p.targetInfo.id);
                    }
                    if (active)
                    {
                        miracastActive = true;
                        miracastName = GetTargetFriendlyName(p.targetInfo.adapterId, p.targetInfo.id) ?? miracastName;
                    }
                }
            }

            string topology = activePaths <= 1
                ? (miracastActive ? "TV Only" : "PC Only")
                : (distinctSources.Count == 1 ? "Duplicate" : "Extend");

            return new MiracastDisplayState(miracastActive, miracastPresent, miracastName, activePaths, topology);
        }
        catch
        {
            return new MiracastDisplayState(false, false, null, 1, "Unknown");
        }
    }

    public bool ApplyDisplayMode(PreferredDisplayMode mode)
    {
        SdcFlags topologyFlag = mode switch
        {
            PreferredDisplayMode.Duplicate => SdcFlags.TOPOLOGY_CLONE,
            PreferredDisplayMode.Extend => SdcFlags.TOPOLOGY_EXTEND,
            PreferredDisplayMode.ExternalOnly => SdcFlags.TOPOLOGY_EXTERNAL,
            _ => SdcFlags.TOPOLOGY_CLONE
        };

        // Primary: native Win32 SetDisplayConfig
        int rc = SetDisplayConfig(0, IntPtr.Zero, 0, IntPtr.Zero, topologyFlag | SdcFlags.APPLY);
        if (rc == 0)
        {
            return true;
        }

        // Fallback: DisplaySwitch.exe computes a fresh resolution/topology when no cached database profile exists yet
        string switchArg = mode switch
        {
            PreferredDisplayMode.Duplicate => "/clone",
            PreferredDisplayMode.Extend => "/extend",
            PreferredDisplayMode.ExternalOnly => "/external",
            _ => "/clone"
        };
        return RunDisplaySwitch(switchArg);
    }

    public bool SwitchToPcOnly()
    {
        int rc = SetDisplayConfig(0, IntPtr.Zero, 0, IntPtr.Zero, SdcFlags.TOPOLOGY_INTERNAL | SdcFlags.APPLY);
        if (rc == 0)
        {
            return true;
        }
        return RunDisplaySwitch("/internal");
    }

    private static bool RunDisplaySwitch(string argument)
    {
        try
        {
            string sysDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
            string exe = Path.Combine(sysDir, "DisplaySwitch.exe");
            if (!File.Exists(exe))
            {
                exe = "DisplaySwitch.exe";
            }

            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = argument,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            proc?.WaitForExit(4000);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsMiracastPath(in DISPLAYCONFIG_PATH_INFO path)
    {
        if (path.targetInfo.outputTechnology == DISPLAYCONFIG_OUTPUT_TECHNOLOGY_MIRACAST)
        {
            return true;
        }

        try
        {
            var baseType = new DISPLAYCONFIG_TARGET_BASE_TYPE
            {
                header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                {
                    type = DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_BASE_TYPE,
                    size = (uint)Marshal.SizeOf<DISPLAYCONFIG_TARGET_BASE_TYPE>(),
                    adapterId = path.targetInfo.adapterId,
                    id = path.targetInfo.id
                }
            };
            if (DisplayConfigGetDeviceInfo(ref baseType) == 0 &&
                baseType.baseOutputTechnology == DISPLAYCONFIG_OUTPUT_TECHNOLOGY_MIRACAST)
            {
                return true;
            }
        }
        catch
        {
            // Ignore per-path query failure
        }

        return false;
    }

    private static string? GetTargetFriendlyName(LUID adapterId, uint targetId)
    {
        try
        {
            var targetName = new DISPLAYCONFIG_TARGET_DEVICE_NAME
            {
                header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                {
                    type = DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME,
                    size = (uint)Marshal.SizeOf<DISPLAYCONFIG_TARGET_DEVICE_NAME>(),
                    adapterId = adapterId,
                    id = targetId
                }
            };

            if (DisplayConfigGetDeviceInfo(ref targetName) == 0 &&
                !string.IsNullOrWhiteSpace(targetName.monitorFriendlyDeviceName))
            {
                return targetName.monitorFriendlyDeviceName.Trim();
            }
        }
        catch
        {
            // Ignore
        }
        return null;
    }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(
        uint flags,
        out uint numPathArrayElements,
        out uint numModeArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(
        uint flags,
        ref uint numPathArrayElements,
        [Out] DISPLAYCONFIG_PATH_INFO[] pathArray,
        ref uint numModeArrayElements,
        [Out] DISPLAYCONFIG_MODE_INFO[] modeArray,
        IntPtr currentTopologyId);

    [DllImport("user32.dll")]
    private static extern int SetDisplayConfig(
        uint numPathArrayElements,
        IntPtr pathArray,
        uint numModeArrayElements,
        IntPtr modeArray,
        SdcFlags flags);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_TARGET_DEVICE_NAME requestPacket);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_TARGET_BASE_TYPE requestPacket);

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_RATIONAL
    {
        public uint Numerator;
        public uint Denominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_SOURCE_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_TARGET_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint outputTechnology;
        public uint rotation;
        public uint scaling;
        public DISPLAYCONFIG_RATIONAL refreshRate;
        public uint scanLineOrdering;
        [MarshalAs(UnmanagedType.Bool)]
        public bool targetAvailable;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_INFO
    {
        public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
        public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
        public uint flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_MODE_INFO
    {
        public uint infoType;
        public uint id;
        public LUID adapterId;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 48)]
        public byte[] modeData;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_DEVICE_INFO_HEADER
    {
        public int type;
        public uint size;
        public LUID adapterId;
        public uint id;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAYCONFIG_TARGET_DEVICE_NAME
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        public uint flags;
        public uint outputTechnology;
        public ushort edidManufactureId;
        public ushort edidProductCodeId;
        public uint connectorInstance;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string monitorFriendlyDeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string monitorDevicePath;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_TARGET_BASE_TYPE
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        public uint baseOutputTechnology;
    }
}
