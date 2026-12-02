# LinkCam wire protocol (v1)

The **phone (iPhone or Android) is the server** and listens on TCP port **47800**. The **PC is the client**. It reaches the phone in one of these ways:

- **Wi-Fi:** the PC finds the phone through Bonjour / Android NSD (`_linkcam._tcp`) or by typing its IP address, then connects directly.
- **USB, iPhone:** the PC asks Apple's usbmux service (`127.0.0.1:27015`, part of "Apple Mobile Device Service") to tunnel to port 47800 on the phone over the cable.
- **USB, Android:** the PC runs `adb forward tcp:47810 tcp:47800` and connects to `127.0.0.1:47810`.

Both paths carry exactly the same byte stream.

## Framing

```
[u32 big-endian length][payload: length bytes]
```

Before authentication, the payload is plaintext: `[u8 type][body]`.
After authentication, the payload is `AES-256-GCM(ciphertext || 16-byte tag)` of `[u8 type][body]`.

## Pairing

1. The Windows app creates a 16-byte random `pcId` and a 32-byte random `key`. It stores them with DPAPI in `%APPDATA%\LinkCam\identity.bin`.
2. The Windows app shows a QR code containing
   `{"app":"linkcam","v":1,"id":"<pcId>","name":"<PC name>","key":"<base64 key>"}`
3. The phone scans the code and stores `{id, name, key}` in its Keychain (this device only).

Only paired PCs can connect. **Reset pairing** on the PC creates a new id and key, which unpairs every phone.

## Handshake

| # | Direction | Type | Body |
|---|-----------|------|------|
| 1 | PC → phone | `0x01 Hello` (plain) | `{"v":1,"pcId":"…","pcName":"…","nonce":"<b64 16 bytes>"}` |
| 2 | phone → PC | `0x02 ServerHello` (plain) | `{"v":1,"paired":true,"nonce":"<b64 16 bytes>","deviceName":"…"}`. If the phone doesn't know this `pcId`, it sends `"paired":false` and closes the connection. |
| 3 | both | n/a | Derive keys: `HKDF-SHA256(ikm=key, salt=clientNonce‖serverNonce, info="linkcam c2s" / "linkcam s2c", 32 bytes)` |
| 4 | PC → phone | `0x04 Auth` (encrypted) | `{"hello":"linkcam"}`. If decryption fails, the phone closes the connection: the PC doesn't have the right key. |
| 5 | phone → PC | `0x05 AuthOk` (encrypted) | Capabilities: `lenses[{id,name}]`, `presets`, `fpsOptions`, `features{blur,videoEffects,centerStage,torch,zoom}`, `model`, `deviceName` |

The GCM nonce is `00 00 00 00 ‖ u64 big-endian counter`. Each direction keeps its own counter, starting at 0.

## Messages after authentication

| Type | Dir | Body |
|------|-----|------|
| `0x10 VideoFormat` | phone → PC | `{"codec":"h264","width":1920,"height":1080,"fps":30}`. Sent again whenever the size changes, for example when the phone is rotated or the lens changes. |
| `0x11 Video` | phone → PC | `u64 BE timestamp µs` ‖ `u8 flags (bit0 = keyframe)` ‖ H.264 Annex-B access unit. Keyframes start with SPS and PPS. |
| `0x20 AudioFormat` | phone → PC | `{"rate":48000,"channels":1,"format":"s16le"}` |
| `0x21 Audio` | phone → PC | `u64 BE timestamp µs` ‖ PCM s16le |
| `0x30 Control` | PC → phone | `{"cmd": …}`, see below |
| `0x31 Status` | phone → PC | Sent about once a second and after each change: `paused, lens, blur, mic, centerStage, centerStageSupported, portraitEffect, torch, resolution, effectiveResolution, fps, targetFps, bitrate, targetBitrate, sendKbps, dropped, battery, charging, thermal` |
| `0x40 Ping` | PC → phone | 8 opaque bytes (the PC's send time) |
| `0x41 Pong` | phone → PC | The same 8 bytes, echoed back. The PC uses this to measure round-trip time. |

Video and audio timestamps both come from one phone clock: the host clock on iPhone, `elapsedRealtime` on Android. The PC uses them to keep audio and video in sync.

### Control commands

`keyframe` · `netstats {rxKbps, delayMs}` (sent by the PC every 0.5 s: receive rate and average queuing delay) · `setLens {id}` · `setResolution {preset:"720p"|"1080p"}` · `setFps {fps:15|24|30}` ·
`setMaxBitrate {kbps}` (0 = auto) · `mic {on}` · `blur {on}` · `centerStage {on}` · `torch {on}` ·
`zoom {factor}` · `videoEffects` (opens Apple's Video Effects panel on the phone)

## Behaviour under load

**Phone side (adaptive bitrate).** The phone adjusts its bitrate from the PC's `netstats` reports, sent every 0.5 s.

- **Queuing delay over 150 ms, or over 80 ms and rising:** the bitrate drops to 0.85× its current value, and to at most 90% of the rate the PC actually received (at most every 0.5 s, floor 400 kbps).
- **Queuing delay under 40 ms with no congestion for 2 s:** the bitrate goes up by 8% plus 100 kbps per second, up to the ceiling. The ceiling defaults to 10 Mbps at 1080p and 5 Mbps at 720p, or the user's limit, and is lowered when the phone is hot.
- **No feedback (older PC app):** the phone falls back to its own send backlog: −20% when it's over 0.5 s, +10% after 4 s clear.
- **Frame dropping is a last resort.** It only starts when the unsent backlog exceeds about 1 s of video, and never below twice the size of the last keyframe. It resumes on a keyframe once the backlog is under a third of that, and for 1 s after resuming the limit is doubled, so the keyframe still in flight isn't mistaken for congestion.
- **Keyframes:** the phone sends one at least every 2 s, so any loss heals quickly.

**PC watchdog.** If video packets keep arriving but nothing has decoded for 1 s, the PC resets its decoder and asks for a keyframe. Events are logged to `%APPDATA%\LinkCam\linkcam.log`.

**PC side (jitter buffer and sync).**

- *transit* = arrival time − phone timestamp.
- The PC keeps the minimum transit over the last 10 s, and adds a delay equal to the 95th percentile of extra transit over the last 3 s, plus 15 ms. That delay is clamped by the *Playback* setting: lowest latency 70–300 ms, balanced 120–500 ms (default), smoothest 250–800 ms.
- Each audio chunk and video frame plays at *phone timestamp + minimum transit + delay*, adjusted by the user's A/V offset.
- Audio is handed to the sound device early by the device's queue latency (60 ms) so it comes out on time.

**Thermal.** At `serious`, the phone caps frame rate at 24 fps and bitrate at 70%. At `critical`, it switches to 720p, 15 fps and 50% bitrate.
