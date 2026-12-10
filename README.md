# BClick — LAN Mouse, Keyboard, Clipboard & File Sharing for Windows

**BClick** is a lightweight, standalone Windows desktop application (`.exe`) built in **C# / .NET 8 (WPF)** with zero external NuGet dependencies. It lets one mouse and keyboard on a **Host** Windows PC seamlessly control one or more **Client** Windows PCs over your local network (LAN).

## Features
1. **Seamless Edge Switching:** Move the cursor across any configured screen edge (Left, Right, Above, Below) to switch control to another PC. Press the emergency return hotkey (`Ctrl+Alt+Home` by default) at any time to snap focus immediately back to the Host.
2. **Visual Screen Arrangement:** Interactive 3×3 grid in the **Screen Layout** tab to position each Client PC relative to the Host.
3. **Clipboard Sharing:** Instant, zero-polling (`WM_CLIPBOARDUPDATE`) sync of copied text and PNG images across connected PCs.
4. **Drag-and-Drop File Transfer:** Drag files toward a neighboring screen edge (activating the translucent edge drop strip) or drop them onto a Client tile / Client drop zone to stream them over encrypted TCP. Received files are saved to `Downloads\BClick Transfers` and automatically placed on the receiving PC's clipboard so you can paste (`Ctrl+V`) them anywhere.
5. **Synced Lock & Screen Saver:** Optional toggle to lock connected PCs when the Host locks, plus one-click **Lock All PCs** and **Start Screen Saver on All** actions in the UI and system tray.
6. **Custom Hotkeys:** Configurable emergency Return-to-Host hotkey plus per-client direct switch hotkeys.
7. **LAN Security (No Cloud Required):** Mutual challenge-response authentication (PBKDF2-SHA256 + HMAC-SHA256) using your Pairing Code, followed by **AES-256-GCM** authenticated encryption for all TCP control/input/clipboard/file frames and UDP pointer datagrams.

## Project Structure
```text
BClick.sln
├── src/
│   ├── BClick.Core/                 # Platform-independent protocol, crypto, layout, networking
│   │   ├── Layout/
│   │   │   └── ScreenLayoutManager.cs
│   │   ├── Models/
│   │   │   ├── AppSettings.cs
│   │   │   ├── Enums.cs
│   │   │   ├── HotkeyBinding.cs
│   │   │   └── PeerInfo.cs
│   │   ├── Networking/
│   │   │   ├── EncryptedTcpChannel.cs
│   │   │   ├── EncryptedUdpChannel.cs
│   │   │   └── LanDiscovery.cs
│   │   ├── Protocol/
│   │   │   ├── MessageType.cs
│   │   │   └── Packets.cs
│   │   └── Security/
│   │       └── CryptoSession.cs
│   └── BClick.App/                  # Windows WPF UI, Win32 hooks, SendInput, Tray, Drag-Drop
│       ├── Native/
│       │   └── Win32Input.cs
│       ├── Services/
│       │   ├── BClickClientService.cs
│       │   ├── BClickHostService.cs
│       │   ├── ClipboardSyncService.cs
│       │   ├── EdgeDropOverlayWindow.cs
│       │   ├── FileTransferService.cs
│       │   └── TrayIconService.cs
│       ├── App.xaml / App.xaml.cs
│       ├── MainWindow.xaml / MainWindow.xaml.cs
│       └── app.manifest
└── tests/
    └── BClick.Core.Tests/
        └── Program.cs               # Core crypto, handshake, layout, and packet tests
```

## Build & Publish Standalone `.exe`

### Prerequisites
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) on Windows.

### Run Core Tests
```powershell
dotnet run --project tests/BClick.Core.Tests/BClick.Core.Tests.csproj -c Release
```

### Build & Run Locally
```powershell
dotnet build BClick.sln -c Release
dotnet run --project src/BClick.App/BClick.App.csproj -c Release
```

### Publish Standalone Single-File Windows `.exe` (Windows 10 & 11)
Self-contained builds include the .NET 8 runtime — they run on any Windows 10 (1809+) or Windows 11 PC without installing .NET:

**64-bit (`win-x64`):**
```powershell
dotnet publish src/BClick.App/BClick.App.csproj `
  -c Release `
  -r win-x64 `
  --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -o publish/win-x64-standalone
```

**32-bit (`win-x86`):**
```powershell
dotnet publish src/BClick.App/BClick.App.csproj `
  -c Release `
  -r win-x86 `
  --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -o publish/win-x86-standalone
```

Or framework-dependent (tiny ~1 MB `.exe` if `.NET 8 Desktop Runtime` is already installed):
```powershell
dotnet publish src/BClick.App/BClick.App.csproj `
  -c Release `
  -r win-x64 `
  --self-contained false `
  -p:PublishSingleFile=true `
  -o publish/win-x64-fdd
```

## Windows Firewall & UAC / Elevated Window Notes

### Windows Firewall
- **Host PC:** Allow inbound **TCP port `24800`** (configurable in UI) for Private networks so Client PCs can connect, and **UDP port `24801`** for LAN auto-discovery.
- **Client PC:** Allow inbound ephemeral **UDP** for `BClick.exe` so the Host can stream low-latency pointer updates, plus **UDP port `24801`** to receive Host discovery beacons.
- PowerShell command (run as Administrator) to allow `BClick.exe` on Private networks:
  ```powershell
  New-NetFirewallRule -DisplayName "BClick LAN Sharing" -Direction Inbound -Program "C:\Path\To\BClick.exe" -Profile Private -Action Allow
  ```

### Elevated / UAC Windows (UIPI)
- Windows User Interface Privilege Isolation (**UIPI**) prevents a standard-privilege process from injecting `SendInput` events into an **Administrator (elevated)** window (such as Task Manager, elevated PowerShell, or Device Manager), or capturing hooks while an elevated window has focus.
- BClick launches elevated (`requireAdministrator`) so mouse and keyboard control works over elevated Windows dialogs and tools.
- **Secure Desktop (UAC consent prompts & `Ctrl+Alt+Del`):** Windows intentionally isolates the Secure Desktop from all user-mode applications. To click inside UAC prompts remotely, set Windows UAC to *"Notify me only when apps try to make changes to my computer (do not dim my desktop)"*.

## Code Signing Policy (SignPath Foundation)
Free code signing is provided by [SignPath.io](https://signpath.io/), certificate by [SignPath Foundation](https://signpath.org/).
- **Committers & Reviewers:** Bomboo Galway (`bomboogalway.com`)
- **Approvers:** Project maintainer(s) review and approve release builds triggered from tagged commits via GitHub Actions (`.github/workflows/release-signed.yml`).
- **Privacy:** BClick operates strictly on your local network (LAN) and never collects telemetry or sends data to external servers.

## License
Released under the [MIT License](LICENSE). Copyright © 2026 Bomboo Galway.
