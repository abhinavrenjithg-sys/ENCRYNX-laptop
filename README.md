# ENCRYNX for Windows

ENCRYNX for Windows is the PC companion to ENCRYNX Android Phase 1. Direct chats use Bluetooth Classic RFCOMM. Four-digit rooms use the Phase 1 Bluetooth LE mesh protocol. Both work offline.

## Download for Windows

[Download ENCRYNX.exe for Windows](https://github.com/abhinavrenjithg-sys/ENCRYNX-laptop/releases/latest/download/ENCRYNX.exe)

Open the executable on a Windows x64 PC running Windows 10 version 2004 or later. It includes the .NET Desktop runtime.

## Direct chat

1. On a Windows x64 PC running Windows 10 version 2004 or later, turn on Bluetooth and pair the phone or other PC in **Windows Settings → Bluetooth & devices**. You can also use **Pair** next to a discoverable device in ENCRYNX.
2. Run **dist\ENCRYNX.exe**. Open ENCRYNX on the other PC or open the ENCRYNX Android app in **direct mode**. The **This PC** card shows **Listening…** when the Windows listener is ready.
3. On one device, select the other device and connect. In Windows, find it under **Paired devices** and select **Connect**. Use **Refresh** after changing pairing or discoverability.
4. When the chat shows **Secure · AES-256-GCM**, type a message. **Enter** sends and **Shift+Enter** adds a line break. Sent messages show their delivery and read status.
5. To verify a peer, open **Security** and compare the two fingerprints with what the other device displays. Select **I compared them — mark verified** once both match.

**Chats** opens previous conversations. A notice links to incoming messages for a chat you aren't viewing. The identity, contacts, and history are protected by Windows DPAPI for your account in **%LOCALAPPDATA%\ENCRYNX**.

If a paired device cannot be reached, keep both devices in range and check that ENCRYNX is open on the other device. The **Security** dialog shows recent handshake rejections and dropped secure frames.

## Rooms and display IDs

1. Under **Rooms**, select **Create** and choose any four-digit code or generate one. Use **Join** to open a room with a code someone shared.
2. Use **Copy code** to share it. On Android Phase 1, start the BLE mesh and join the same room code. On a second PC, open ENCRYNX and join the code under **Rooms**.
3. Send messages once you see a mesh link. Anyone nearby with the code can join. Use a fingerprint-verified direct chat for private conversations.

Select **Edit display ID** to choose the name shown to other devices. ENCRYNX uses your key-derived device ID and fingerprint for identity verification.

## Build and test

The executable includes the .NET Windows Desktop runtime. Building from source requires the .NET 8 SDK. From this folder, run the following in PowerShell.

```powershell
dotnet test EncrynxWindows.sln
dotnet publish Encrynx.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
New-Item -ItemType Directory -Path dist -Force | Out-Null
Copy-Item -LiteralPath 'Encrynx.App\bin\Release\net8.0-windows10.0.19041.0\win-x64\publish\ENCRYNX.exe' -Destination 'dist\ENCRYNX.exe' -Force
```

If you use the workspace SDK at **.\.build\dotnet\dotnet.exe**, set `$env:NUGET_PACKAGES = Join-Path $PWD '.build\nuget'` to reuse the workspace package cache. The tests cover Android Direct Mode vectors, room packets, replay and integrity checks, encrypted message exchange, and DPAPI history migration.
