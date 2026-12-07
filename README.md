# UniCast PC — Universal Smart TV Wireless Mirroring

A lightweight, ultra-low-latency native Windows 10/11 desktop utility that mirrors your PC screen and system audio directly to **all major Smart TV brands** (Philips, Samsung, LG, Sony, TCL, Hisense, Android TV / Google TV, Chromecast, and Miracast wireless displays) — **zero receiver app on the TV**.

## Key Features
- **Universal Multi-Protocol Discovery & Routing:**
  - **Google Cast / Chromecast Built-in** (`_googlecast._tcp.local`, port `8009`) via zero-dependency mDNS + native Cast v2 TLS/Protobuf.
  - **Miracast / MS-MICE Wireless Display** via native Windows WinRT + Win32 `SetDisplayConfig` (`Duplicate`, `Extend`, `TV Only`).
  - **SSDP / DIAL / UPnP Smart TVs** (`239.255.255.250:1900`) with automatic brand/model detection.
  - Automatic brand badges (`PHILIPS`, `SAMSUNG`, `LG`, `SONY`, `TCL`, `HISENSE`, `GOOGLE TV`) and 1-click protocol switching for dual-protocol TVs.
- **Optimized for Integrated/Older GPUs & 2.4GHz Wi-Fi:**
  - Auto-probes hardware encoders (`h264_nvenc`, `h264_amf`, `h264_qsv`) with automatic low-CPU fallback to `libx264 -preset ultrafast -tune zerolatency -threads 2`.
  - **Zero-Backlog Drop-Frame Ring Buffer:** `200ms` fragmented MP4 (`moof+mdat`) with keyframe-every-15-frames (`0.5s`) — drops intermediate fragments whenever lag exceeds 2 fragments (`>400ms`) and jumps directly to the latest keyframe.
  - **Strict A/V Clock Sync:** `-fps_mode cfr` + wall-clock-paced native **WASAPI Loopback** system audio + `-af aresample=async=1:first_pts=0` (`AAC 96k / 48kHz`) to prevent frame freezes.
  - **3 Performance Presets:**
    - `Ultra-Fast (540p / 30fps • 1.5 Mbps)`
    - `Balanced Smooth (720p / 30fps • 2.2 Mbps)` *(default)*
    - `Sharp HD (1080p / 30fps • 4.5 Mbps)`
- **Built-in 3-Step First-Run Setup Wizard:** System/GPU/Firewall/Wi-Fi readiness check with 1-click **Fix Automatically**, live TV discovery, and preset & shortcut setup.

## CLI Options
```text
UniCastPC.exe              # Launch (opens Setup Wizard on first run, else connects/opens card)
UniCastPC.exe --wizard     # Reopen the 3-step Setup Wizard anytime
UniCastPC.exe --tray       # Start minimized in System Tray
UniCastPC.exe --connect    # Immediately connect & mirror
UniCastPC.exe --disconnect # Immediately disconnect
UniCastPC.exe --scan       # Open Smart TV scanner
UniCastPC.exe --self-test  # Run live hardware, network, discovery, and Cast v2 diagnostics
```

## Build & Installer
```powershell
dotnet publish UniCastPC.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish
iscc /DFfmpegSourcePath="<path-to-ffmpeg.exe>" Installer\UniCastPC.iss
```
