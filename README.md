# LinkCam: use your iPhone or Android phone as a Windows webcam and microphone over Wi-Fi or USB

```
iPhone (LinkCam app)                         Windows PC (LinkCam.exe)
┌──────────────────────────┐   Wi-Fi (Bonjour)   ┌───────────────────────────────┐
│ Camera → H.264 (HW)      │ ───────────────────▶ │ H.264 decode (Media Foundation)│
│ Mic → 48 kHz PCM         │   or USB (usbmux)    │ Jitter buffer + A/V sync       │──▶ "LinkCam" virtual camera (Win 11)
│ AES-GCM, adaptive bitrate│ ◀─────────────────── │ Remote controls, stats         │──▶ "LinkCam" DirectShow camera (Win 10)
└──────────────────────────┘   control / pings    └───────────────────────────────┘──▶ Speakers or VB-CABLE "mic"
```

| Folder | What it is | How it gets built |
|---|---|---|
| `ios/` | SwiftUI iPhone app (iOS 17+) | **GitHub Actions** (`.github/workflows/ios.yml`) |
| `android/` | Kotlin Android app (Android 8.0+) | **GitHub Actions** (`.github/workflows/android.yml`) |
| `windows/LinkCam.App` | WPF receiver app (.NET 8) | **GitHub Actions** (`.github/workflows/windows.yml`) or Visual Studio |
| `windows/LinkCamVCam` | C++ DLL: Windows 11 virtual camera media source and H.264 decoder | **GitHub Actions** or Visual Studio |
| `windows/LinkCamDShow` | C++ DLL: Windows 10 DirectShow virtual camera (64-bit and 32-bit) | **GitHub Actions** or Visual Studio |
| `windows/shared` | Frame reader shared by both cameras (scaling, letterboxing, placeholder) | n/a |
| `docs/PROTOCOL.md` | Wire protocol, pairing, and how bitrate and sync are handled | n/a |

> **Status:** first version, written without access to a Mac or Windows machine. The core C# networking, crypto and mDNS code was compiled and unit-tested. The encryption output was checked byte-for-byte against a reference implementation. The new C++ files were syntax-checked. The Swift app, the Android app, the WPF UI and the Windows 10 DirectShow camera have **not been compiled yet**. The Android app's encryption was checked on the JVM against the same reference output. Expect to fix a few small compile errors the first time you build them. The first GitHub Actions run of each workflow is the quickest way to find them.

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

**Option B: TestFlight with an App Store Connect API key (set up for this repo).** The `testflight` job archives with automatic, cloud-managed signing and uploads every push to `main` to TestFlight. It only needs one secret:

| Name | Kind | Value |
|---|---|---|
| `ASC_PRIVATE_KEY` | secret | Full contents of `AuthKey_4T75YGY9ZR.p8`, including the BEGIN/END lines |

The bundle ID (`com.linkcam.ios`), Team ID, Key ID and Issuer ID are already set as defaults in the workflow. You can override them with the variables `IOS_BUNDLE_ID` and `IOS_TEAM_ID`, or with `ASC_KEY_ID` and `ASC_ISSUER_ID`. Builds go to the internal TestFlight group **Team**, which has automatic distribution turned on.

**Option C: manual certificate and profile.** The `signed` job signs with your own certificate and provisioning profile, and can upload to TestFlight. Add these under *Settings › Secrets and variables › Actions*:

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

## 1b. Build the Android app

The **Android** workflow runs on every push to `main` that touches `android/`, or by hand from the Actions tab. It produces the artifact **`LinkCam-android-apk`** containing `LinkCam-release.apk` and `LinkCam-debug.apk`. Push a `v*` tag and the release APK is also attached to a GitHub Release.

**Installing it:**
1. Download the artifact, unzip it, and copy `LinkCam-release.apk` to the phone (or open the GitHub page on the phone).
2. Tap the APK. Allow "Install unknown apps" for your browser or file manager when Android asks.
3. Open LinkCam and allow Camera, Microphone and Notifications.

There's no 7-day limit like a free Apple ID.

**Signing:** without secrets, the release APK is signed with a debug key, which is fine for sideloading. To publish, or to keep a stable signature across builds, add these to GitHub:

| Name | Kind | Value |
|---|---|---|
| `ANDROID_KEYSTORE_BASE64` | secret | `base64 -w0 release.jks` |
| `ANDROID_KEYSTORE_PASSWORD`, `ANDROID_KEY_ALIAS`, `ANDROID_KEY_PASSWORD` | secrets | Your keystore details |
| `ANDROID_APPLICATION_ID` | variable | Optional. Defaults to `com.linkcam.app`. |

**How Android differs from the iPhone app:**
- It **keeps streaming with the screen off or while you use other apps**, through a foreground service with a "LinkCam" notification that has a Stop button. iOS can't do this.
- **USB mode:** turn on *Developer options › USB debugging* on the phone and install Google's **Platform-Tools** (`adb.exe`) on the PC. The Windows app looks for it on PATH, in the Android SDK folder, or next to `LinkCam.exe`. The phone then appears as "via USB (adb)".
- No background blur, Center Stage or Apple video effects. Lens is Back or Front; ultra-wide is reached through zoom on phones that support it.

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
- **Windows 10 or 11.** Windows 11 uses the Media Foundation virtual camera. Windows 10 uses a DirectShow virtual camera.
- **Visual Studio 2022 or newer** with the workloads **Desktop development with C++** and **.NET desktop development**.

1. Open `windows/LinkCam.sln`. Set the configuration to **Release | x64**.
2. Right-click the solution, choose **Restore NuGet Packages**, then **Build**.
   - The C++ project uses the WIL and C++/WinRT NuGet packages (`packages.config`).
   - The C# app uses only **QRCoder**.
   - The C++ project uses whatever toolset your Visual Studio has by default, so no retargeting is needed.
   - From the command line, run `powershell -File windows\scripts\build.ps1` instead.
3. **Install the virtual camera once.** Run `windows\scripts\install-vcam.ps1`; it restarts itself as admin. It copies the camera DLLs to `C:\Program Files\LinkCam` and registers them with `regsvr32`.
   - **Windows 11:** registers `LinkCamVCam.dll`. Windows' Frame Server services load it, so it must not live under `C:\Users\…`.
   - **Windows 10:** registers `LinkCamDShow.dll` and `LinkCamDShow32.dll`. To get the 32-bit one when building yourself, also build `LinkCamDShow` for **Win32**.
   - Use `-Mode dshow`, `mf` or `both` to override the automatic choice.
4. Run `windows\LinkCam.App\bin\x64\Release\net8.0-windows\LinkCam.exe`. This build needs the .NET 8 Desktop Runtime installed.

**Optional: use the phone mic in calls.** Install the free **VB-CABLE** driver from VB-Audio. In LinkCam, set *Phone audio plays on* to **CABLE Input**. In Zoom, Teams or Meet, choose **CABLE Output** as the microphone.

**Optional: USB mode.** Install Apple's **Apple Devices** app from the Microsoft Store (or iTunes). It provides *Apple Mobile Device Service*. Plug the phone in and tap **Trust** on the iPhone.

## 3. First use

1. Open **LinkCam** on the phone and allow the permissions it asks for (Camera, Microphone, and Local Network on iPhone or Notifications on Android).
2. On the PC, click **Pair a phone…**. On the phone, tap **Pair with a PC** and scan the QR code.
3. The phone appears in the PC's list, by Wi-Fi name, as *iPhone via USB*, or as *… via USB (adb)*. Double-click it.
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
| **Wi-Fi quality / adaptive bitrate** | Delay-based congestion control: every 0.5 s the PC reports its receive rate and queuing delay, and the phone eases the bitrate down as soon as Wi-Fi starts buffering, then climbs back up when it's clear. Frame dropping is only a last resort, and it allows for large keyframes. Keyframes come at least every 2 s. A PC watchdog resets the decoder if the picture stalls. There's a *Playback* setting (lowest latency, balanced or smoothest), a max-bitrate setting, and a log file (`linkcam.log`). |
| **USB cable mode** | **iPhone:** the PC opens a tunnel to the phone through Apple's usbmux service (`UsbMux.cs`). **Android:** the PC runs `adb forward` (`Adb.cs`). In both cases the phone side is the same TCP server, and the PC finds the phone by serial number, so re-plugging works. |
| **Pairing: auto-discovery + QR** | Bonjour `_linkcam._tcp`, found through both Windows' DNS-SD API and a direct mDNS query (`Discovery.cs`). QR pairing shares a 32-byte key (`PairWindow`, `QRScannerView.swift`). Manual IP entry as a fallback. Reconnects automatically. |
| **Encryption** | HKDF-SHA256 key derivation and AES-256-GCM per direction. Unpaired PCs are rejected. The key is stored in the iPhone Keychain and in Windows DPAPI. |
| **App must stay in the foreground** | Android doesn't need this: a foreground service keeps the camera, Wi-Fi and CPU awake. iOS pauses the camera in the background. The phone tells the PC right away, and the PC shows a "Paused on iPhone" warning while the virtual camera shows the last frame dimmed. The screen never auto-locks, and there's a **Dim screen** button. Split View camera access is used where iOS supports it. |
| **Battery / heat** | Battery level and charging state are shown on the PC with a low-battery warning. Thermal state is reported, and at *serious* or *critical* the phone lowers frame rate, bitrate and resolution automatically. |
| **Mic on Windows (no virtual mic driver)** | The audio output can be routed to VB-CABLE, which apps then see as a microphone. LinkCam picks CABLE Input automatically if it's installed. |
| **Virtual camera** | **Windows 11:** `MFCreateVirtualCamera` with a media source based on *VCamSample* (MIT). **Windows 10:** a DirectShow capture filter, 64-bit and 32-bit, built on Microsoft's DirectShow base classes (MIT). Both read frames from shared memory. They offer 1080p, 720p and 360p NV12 plus RGB32, letterboxed to fit, and show a placeholder when no phone is connected. |
| **Selling points** | Lens picker (ultra-wide, wide, telephoto, front), zoom, torch, Center Stage where supported, background blur on the phone (Vision person segmentation), Apple's Portrait and Studio Light video effects, and a portrait or landscape picture that follows how the phone is held. All of these can be controlled from the PC. |

## Known limitations / next steps

- Untested build: see *Status* above.
- **Windows 10 DirectShow camera:** works in Zoom, Teams, Skype, Chrome/Edge (Google Meet), OBS and Discord. It does **not** appear in the built-in Windows Camera app or other Store (UWP) apps, which only see real cameras on Windows 10. This is the same limitation as OBS's virtual camera.
- The upstream VCamSample project reports a case in Microsoft Teams where its virtual camera shows in Teams' own preview but isn't sent to the other people on the call. Test Teams early. Zoom, Meet, OBS and the Windows Camera app are expected to work.
- Phone audio is sent as uncompressed PCM (768 kbps). Opus would save bandwidth on weak Wi-Fi.
- Video is sent over TCP. A UDP or QUIC transport would handle packet loss on poor Wi-Fi better.

## Licenses

LinkCam code is MIT licensed (`LICENSE`). `windows/LinkCamVCam` is derived from [VCamSample](https://github.com/smourier/VCamSample) by Simon Mourier (MIT); see `windows/LinkCamVCam/LICENSE-VCamSample.txt`. `windows/third_party/baseclasses` holds Microsoft's DirectShow base classes from [Windows-classic-samples](https://github.com/microsoft/Windows-classic-samples) (MIT); see `LICENSE-Microsoft.txt` there.
