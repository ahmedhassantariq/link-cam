# LinkCam: use your iPhone as a Windows webcam and microphone over Wi-Fi or USB

```
iPhone (LinkCam app)                         Windows PC (LinkCam.exe)
┌──────────────────────────┐   Wi-Fi (Bonjour)   ┌───────────────────────────────┐
│ Camera → H.264 (HW)      │ ───────────────────▶ │ H.264 decode (Media Foundation)│
│ Mic → 48 kHz PCM         │   or USB (usbmux)    │ Jitter buffer + A/V sync       │──▶ "LinkCam" virtual camera (Win 11)
│ AES-GCM, adaptive bitrate│ ◀─────────────────── │ Remote controls, stats         │──▶ Speakers or VB-CABLE "mic"
└──────────────────────────┘   control / pings    └───────────────────────────────┘
```

| Folder | What it is | How it gets built |
|---|---|---|
| `ios/` | SwiftUI iPhone app (iOS 17+) | **GitHub Actions** (`.github/workflows/ios.yml`) |
| `windows/LinkCam.App` | WPF receiver app (.NET 8) | **GitHub Actions** (`.github/workflows/windows.yml`) or Visual Studio |
| `windows/LinkCamVCam` | C++ DLL: virtual camera media source and H.264 decoder | **GitHub Actions** or Visual Studio |
| `docs/PROTOCOL.md` | Wire protocol, pairing, and how bitrate and sync are handled | n/a |

> **Status:** first version, written without access to a Mac or Windows machine. The core C# networking, crypto and mDNS code was compiled and unit-tested. The encryption output was checked byte-for-byte against a reference implementation. The new C++ files were syntax-checked. The Swift app and the WPF UI have **not been compiled yet**. Expect to fix a few small compile errors the first time you build them. The first GitHub Actions run of each workflow is the quickest way to find them.

---

## 1. Put it on GitHub and build the iPhone app

```bash
cd linkcam
git init && git add . && git commit -m "LinkCam initial import"
git branch -M main
git remote add origin https://github.com/<you>/linkcam.git
git push -u origin main
```

The **iOS** workflow runs on every push to `main` that touches `ios/`. You can also start it by hand under **Actions → iOS → Run workflow**.

It uses XcodeGen to generate the Xcode project from `ios/project.yml`, so no `.xcodeproj` is committed. It then builds the app and uploads **`LinkCam-unsigned-ipa`** as a build artifact.

### Getting the app onto your iPhone

**Option A: free Apple ID (no developer account).**
1. Download `LinkCam-unsigned.ipa` from the workflow run.
2. Install it with **Sideloadly** or **AltStore** on your PC, signing in with your Apple ID.
3. On the iPhone, trust the profile in *Settings › General › VPN & Device Management*.
4. Turn on *Developer Mode* in *Settings › Privacy & Security* if iOS asks.

Free-account installs expire after **7 days**. Re-sideload to renew.

**Option B: paid Apple Developer account. The workflow signs the app and can upload it to TestFlight.** Add these under *Settings › Secrets and variables › Actions*:

| Name | Kind | Value |
|---|---|---|
| `IOS_BUNDLE_ID` | variable | Your bundle ID, e.g. `com.yourname.linkcam` (the default `com.example.linkcam` won't sign) |
| `IOS_CERTIFICATE_P12_BASE64` | secret | `base64 -i cert.p12` of your Apple Development or Distribution certificate |
| `IOS_CERTIFICATE_PASSWORD` | secret | The .p12 password |
| `IOS_PROVISIONING_PROFILE_BASE64` | secret | `base64 -i profile.mobileprovision` for that bundle ID |
| `ASC_KEY_ID`, `ASC_ISSUER_ID`, `ASC_PRIVATE_KEY` | secrets | App Store Connect API key (contents of the `.p8` file). Only needed for TestFlight. |
| `AUTO_TESTFLIGHT` | variable | `true` to upload on every push to `main`. Otherwise use the *Run workflow* checkbox. |

The workflow reads the profile type to choose the export method:
- **Development profile:** a debugging build for your registered devices.
- **Ad Hoc profile:** a release-testing build.
- **App Store profile:** an App Store Connect build. This is the only type that can go to TestFlight.

## 2. Get the Windows app

### Option A: download it from GitHub Actions (no Visual Studio needed)

The **Windows** workflow runs on every push to `main` that touches `windows/`, or by hand from the Actions tab. It builds the C++ DLL and a self-contained `LinkCam.exe`, so the PC doesn't need .NET installed. The result is the artifact **`LinkCam-windows-x64`**, a zip containing `LinkCam.exe`, `LinkCamVCam.dll`, the install scripts and `START-HERE.txt`.

Push a tag such as `git tag v0.1.0 && git push --tags` and the zip is also attached to a GitHub Release.

After downloading:
1. Right-click the zip, choose **Properties › Unblock**, then extract it.
2. Run `install-vcam.ps1`, then `LinkCam.exe`.
3. The exe isn't code-signed, so Windows SmartScreen may warn the first time. Click *More info › Run anyway*.

### Option B: build it yourself

Requirements:
- **Windows 11** for the virtual camera. On Windows 10, preview and audio still work, but meeting apps can't see the camera.
- **Visual Studio 2022 or newer** with the workloads **Desktop development with C++** and **.NET desktop development**.

1. Open `windows/LinkCam.sln`. Set the configuration to **Release | x64**.
2. Right-click the solution, choose **Restore NuGet Packages**, then **Build**.
   - The C++ project uses the WIL and C++/WinRT NuGet packages (`packages.config`).
   - The C# app uses only **QRCoder**.
   - The C++ project uses whatever toolset your Visual Studio has by default, so no retargeting is needed.
   - From the command line, run `powershell -File windows\scripts\build.ps1` instead.
3. **Install the virtual camera once.** Run `windows\scripts\install-vcam.ps1`; it restarts itself as admin. It copies `LinkCamVCam.dll` to `C:\Program Files\LinkCam` and registers it with `regsvr32`. Windows' Frame Server services load this DLL, so it must not live under `C:\Users\…`.
4. Run `windows\LinkCam.App\bin\x64\Release\net8.0-windows\LinkCam.exe`. This build needs the .NET 8 Desktop Runtime installed.

**Optional: use the phone mic in calls.** Install the free **VB-CABLE** driver from VB-Audio. In LinkCam, set *Phone audio plays on* to **CABLE Input**. In Zoom, Teams or Meet, choose **CABLE Output** as the microphone.

**Optional: USB mode.** Install Apple's **Apple Devices** app from the Microsoft Store (or iTunes). It provides *Apple Mobile Device Service*. Plug the phone in and tap **Trust** on the iPhone.

## 3. First use

1. Open **LinkCam** on the iPhone and allow Camera, Microphone and Local Network access.
2. On the PC, click **Pair a phone…**. On the iPhone, tap **Pair with a PC** and scan the QR code.
3. The phone appears in the PC's list, either by Wi-Fi name or as *iPhone via USB*. Double-click it.
4. In your meeting app, choose the camera **LinkCam**.

If the phone doesn't appear:
- Type the IP address shown on the iPhone into the PC app.
- Allow LinkCam through Windows Firewall on *private* networks.
- Make sure the phone and PC are on the same Wi-Fi network, and that "client isolation" (common on guest networks) is off.

---

## How each item from "things to plan for" is handled

| Item | Where it's handled |
|---|---|
| **Latency ~100–200 ms** | VideoToolbox real-time mode with low-latency rate control and no B-frames (`H264Encoder.swift`). Media Foundation decoder in low-latency mode (`Exports.cpp`). Adaptive jitter buffer of 70–400 ms (`SyncClock.cs`). Round-trip time is shown in the PC app. |
| **Audio/video sync** | One timestamp clock from the phone for both streams. A shared playout clock on the PC. Audio is scheduled ahead by the sound device's queue latency. A ±300 ms **A/V offset** slider (`MediaPipeline.cs`). |
| **Wi-Fi quality / adaptive bitrate** | The phone measures its unsent backlog: it lowers bitrate by 30% under congestion and raises it by 15% when the link is clear. If the backlog keeps growing, it stops sending frames and restarts from a fresh keyframe. The PC requests a keyframe if decoding fails or falls behind. There's a max-bitrate setting, and the PC shows a hint when Wi-Fi is struggling (`StreamServer.swift`). |
| **USB cable mode** | The PC opens a tunnel to the phone through Apple's usbmux service (`UsbMux.cs`). The phone side is the same TCP server. The PC finds the phone by serial number, so re-plugging works. |
| **Pairing: auto-discovery + QR** | Bonjour `_linkcam._tcp`, found through both Windows' DNS-SD API and a direct mDNS query (`Discovery.cs`). QR pairing shares a 32-byte key (`PairWindow`, `QRScannerView.swift`). Manual IP entry as a fallback. Reconnects automatically. |
| **Encryption** | HKDF-SHA256 key derivation and AES-256-GCM per direction. Unpaired PCs are rejected. The key is stored in the iPhone Keychain and in Windows DPAPI. |
| **App must stay in the foreground** | iOS pauses the camera in the background. The phone tells the PC right away, and the PC shows a "Paused on iPhone" warning while the virtual camera shows the last frame dimmed. The screen never auto-locks, and there's a **Dim screen** button. Split View camera access is used where iOS supports it. |
| **Battery / heat** | Battery level and charging state are shown on the PC with a low-battery warning. Thermal state is reported, and at *serious* or *critical* the phone lowers frame rate, bitrate and resolution automatically. |
| **Mic on Windows (no virtual mic driver)** | The audio output can be routed to VB-CABLE, which apps then see as a microphone. LinkCam picks CABLE Input automatically if it's installed. |
| **Virtual camera on Windows 11** | `MFCreateVirtualCamera` with a media source based on *VCamSample* (MIT). Frames are passed through shared memory. It offers 1080p, 720p and 360p NV12 plus RGB32, letterboxed to fit, and shows a placeholder when no phone is connected. |
| **Selling points** | Lens picker (ultra-wide, wide, telephoto, front), zoom, torch, Center Stage where supported, background blur on the phone (Vision person segmentation), Apple's Portrait and Studio Light video effects, and a portrait or landscape picture that follows how the phone is held. All of these can be controlled from the PC. |

## Known limitations / next steps

- Untested build: see *Status* above.
- The virtual camera requires Windows 11. On Windows 10 you'd need a DirectShow filter instead.
- The upstream VCamSample project reports a case in Microsoft Teams where its virtual camera shows in Teams' own preview but isn't sent to the other people on the call. Test Teams early. Zoom, Meet, OBS and the Windows Camera app are expected to work.
- Phone audio is sent as uncompressed PCM (768 kbps). Opus would save bandwidth on weak Wi-Fi.
- Video is sent over TCP. A UDP or QUIC transport would handle packet loss on poor Wi-Fi better.
- Android support can reuse the whole Windows side. An Android app only needs to implement `docs/PROTOCOL.md`.

## Licenses

LinkCam code is MIT licensed (`LICENSE`). `windows/LinkCamVCam` is derived from [VCamSample](https://github.com/smourier/VCamSample) by Simon Mourier (MIT); see `windows/LinkCamVCam/LICENSE-VCamSample.txt`.
