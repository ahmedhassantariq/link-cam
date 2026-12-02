using System.Collections.ObjectModel;
using System.Net;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using LinkCam.Core;
using LinkCam.Media;
using LinkCam.Net;

namespace LinkCam.Views;

public sealed record PhoneEntry(string Label, ConnectTarget Target);
public sealed record LensEntry(string Id, string Name);

public partial class MainWindow : Window
{
    private const string AudioOff = "Off (don't play phone audio)";
    private const string AudioDefault = "Default output (speakers)";

    private PcIdentity _identity;
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly VirtualCameraSink _sink = new();
    private readonly MediaPipeline _pipeline;
    private readonly PreviewRenderer _preview;
    private readonly ObservableCollection<PhoneEntry> _phones = new();
    private readonly DispatcherTimer _statsTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _discoveryTimer = new() { Interval = TimeSpan.FromSeconds(8) };
    private readonly DispatcherTimer _reconnectTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly DispatcherTimer _feedbackTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private long _lastRxBytes;
    private long _lastRxTicks;
    private int _rxKbps;
    private int _statsLogCounter;

    private PhoneClient? _client;
    private ConnectTarget? _target;
    private bool _userDisconnected = true;
    private bool _connecting;
    private bool _refreshing;
    private bool _updatingUi;
    private double _rttMs;
    private string _videoFormat = "";
    private JsonElement? _status;

    public MainWindow()
    {
        InitializeComponent();
        _identity = PairingStore.LoadOrCreate();

        _pipeline = new MediaPipeline(_sink) { AvOffsetMs = _settings.AvOffsetMs };
        _preview = new PreviewRenderer(PreviewImage, Dispatcher);
        _preview.FirstFrameShown += () => PreviewOverlay.Text = "";
        _pipeline.FramePresented += _preview.OnFrame;
        _pipeline.KeyframeNeeded += () => _ = _client?.SendControlAsync(new { cmd = "keyframe" });
        _pipeline.Error += msg => Dispatcher.BeginInvoke(() => WarningText.Text = msg);

        PhoneList.ItemsSource = _phones;
        _updatingUi = true;
        AvSlider.Value = _settings.AvOffsetMs;
        AvLabel.Text = $"Audio/video sync: {_settings.AvOffsetMs:+0;-0;0} ms";
        VirtualCamCheck.IsChecked = _settings.VirtualCameraEnabled;
        AutoReconnectCheck.IsChecked = _settings.AutoReconnect;
        SmoothnessBox.SelectedIndex = Math.Clamp(_settings.Smoothness, 0, 2);
        ApplySmoothness();
        _updatingUi = false;
        Log.Write($"LinkCam started on Windows {Environment.OSVersion.Version}");
        LoadAudioDevices();

        _statsTimer.Tick += (_, _) => UpdateStats();
        _discoveryTimer.Tick += async (_, _) => { if (_client == null) await RefreshPhonesAsync(); };
        _reconnectTimer.Tick += async (_, _) => await TryReconnectAsync();
        _feedbackTimer.Tick += (_, _) => SendNetworkFeedback();

        Loaded += OnLoaded;
        Closing += OnClosing;
    }

    // ---------- lifecycle ----------

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (VirtualCamCheck.IsChecked == true) StartVirtualCamera();
        else VcamStatus.Text = "Off. Meeting apps won't see the iPhone camera.";
        _statsTimer.Start();
        _discoveryTimer.Start();
        _feedbackTimer.Start();
        await RefreshPhonesAsync();

        // Reconnect to the last phone automatically.
        if (_settings.AutoReconnect && _client == null)
        {
            ConnectTarget? last = _settings.LastTargetKind switch
            {
                "usb" when !string.IsNullOrEmpty(_settings.LastUsbSerial) =>
                    new ConnectTarget.Usb(_settings.LastName ?? "iPhone", 0, _settings.LastUsbSerial!),
                "adb" when !string.IsNullOrEmpty(_settings.LastUsbSerial) =>
                    new ConnectTarget.Adb(_settings.LastName ?? "Android", _settings.LastUsbSerial!),
                "wifi" when IPAddress.TryParse(_settings.LastAddress, out var ip) =>
                    new ConnectTarget.Wifi(_settings.LastName ?? "iPhone", ip, LinkCamProtocol.Port),
                _ => null,
            };
            // Prefer a freshly discovered entry for the same phone (its IP may have changed).
            var match = _phones.FirstOrDefault(p => p.Target.Name == _settings.LastName)?.Target;
            if (match != null || last != null)
            {
                _target = match ?? last;
                _userDisconnected = false;
                await ConnectAsync(_target!, quiet: true);
                if (_client == null) _reconnectTimer.Start();
            }
        }
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _userDisconnected = true;
        _reconnectTimer.Stop();
        _statsTimer.Stop();
        _discoveryTimer.Stop();
        _feedbackTimer.Stop();
        var client = _client;
        _client = null;
        try { client?.DisposeAsync().AsTask().Wait(1500); } catch { /* closing anyway */ }
        _pipeline.Dispose();
        _sink.Dispose();
        _settings.Save();
    }

    // ---------- discovery ----------

    private async Task RefreshPhonesAsync()
    {
        if (_refreshing) return;
        _refreshing = true;
        SearchingText.Text = "Searching…";
        SearchingText.Visibility = _phones.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var entries = new List<PhoneEntry>();
        try
        {
            var usbTask = UsbMux.ListDevicesAsync(CancellationToken.None);
            var adbTask = Adb.ListDevicesAsync(CancellationToken.None);
            var wifiTask = Discovery.BrowseAsync(TimeSpan.FromSeconds(2.5), CancellationToken.None);
            try
            {
                foreach (var d in await usbTask)
                {
                    var tail = d.Serial.Length > 4 ? d.Serial[^4..] : d.Serial;
                    entries.Add(new PhoneEntry($"🔌  iPhone via USB (…{tail})", new ConnectTarget.Usb("iPhone (USB)", d.DeviceId, d.Serial)));
                }
            }
            catch
            {
                // Apple Mobile Device Service not installed: USB unavailable, Wi-Fi still works.
            }
            try
            {
                foreach (var d in await adbTask)
                    entries.Add(new PhoneEntry($"🔌  {d.Model} via USB (adb)", new ConnectTarget.Adb(d.Model, d.Serial)));
            }
            catch
            {
                // adb not installed or USB debugging off
            }
            try
            {
                foreach (var p in await wifiTask)
                    entries.Add(new PhoneEntry($"📶  {p.Name}  ({p.Address})", new ConnectTarget.Wifi(p.Name, p.Address, p.Port)));
            }
            catch
            {
                // ignore
            }
        }
        finally
        {
            _refreshing = false;
        }

        var selected = (PhoneList.SelectedItem as PhoneEntry)?.Label;
        _phones.Clear();
        foreach (var entry in entries) _phones.Add(entry);
        PhoneList.SelectedItem = _phones.FirstOrDefault(p => p.Label == selected) ?? _phones.FirstOrDefault();
        SearchingText.Text = "No phones found yet.\nIs LinkCam open on the iPhone?";
        SearchingText.Visibility = _phones.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------- connect / disconnect ----------

    private async Task ConnectAsync(ConnectTarget target, bool quiet = false)
    {
        if (_connecting) return;
        _connecting = true;
        ConnectButton.IsEnabled = false;
        try
        {
            if (_client != null) await DisconnectCurrentAsync();
            if (!quiet) StatusText.Text = $"Connecting to {target.Describe()}…";

            if (target is ConnectTarget.Usb usb)
            {
                // Device IDs change when the cable is re-plugged; look the phone up by serial number.
                var devices = await UsbMux.ListDevicesAsync(CancellationToken.None);
                var device = devices.FirstOrDefault(d => d.Serial == usb.Serial)
                             ?? throw new IOException("That iPhone isn't plugged in.");
                target = usb with { DeviceId = device.DeviceId };
            }

            var client = await PhoneClient.ConnectAsync(target, _identity, CancellationToken.None);
            _pipeline.Reset();
            client.VideoReceived += _pipeline.OnVideo;
            client.AudioReceived += _pipeline.OnAudio;
            client.RoundTripMeasured += rtt => _rttMs = rtt;
            client.StatusReceived += s => Dispatcher.BeginInvoke(() => ApplyStatus(s));
            client.VideoFormatReceived += f => Dispatcher.BeginInvoke(() =>
                _videoFormat = $"{f.GetProperty("width").GetInt32()}×{f.GetProperty("height").GetInt32()}");
            client.Disconnected += reason => Dispatcher.BeginInvoke(() => OnDisconnected(client, reason));

            _client = client;
            _target = target;
            _userDisconnected = false;
            _lastRxBytes = 0;
            _lastRxTicks = Environment.TickCount64;
            Log.Write($"Connected to {client.DeviceName} via {target.Describe()}; caps={client.Capabilities}");
            _reconnectTimer.Stop();
            client.Start();

            ApplyCapabilities(client.Capabilities);
            RememberTarget(target, client.DeviceName);
            EnsureAudioOutput();

            StatusText.Text = $"Connected to {client.DeviceName} ({(target is ConnectTarget.Wifi ? "Wi-Fi" : "USB")})";
            PreviewOverlay.Text = "Waiting for video…";
            WarningText.Text = "";
            DisconnectButton.IsEnabled = true;
            PhoneControls.IsEnabled = true;
        }
        catch (NotPairedException ex)
        {
            StatusText.Text = "Phone not paired with this PC";
            WarningText.Text = ex.Message;
            _reconnectTimer.Stop();
            _userDisconnected = true;
        }
        catch (Exception ex)
        {
            Log.Write($"Connect to {target.Describe()} failed: {ex.GetType().Name}: {ex.Message}");
            if (!quiet)
            {
                StatusText.Text = "Couldn't connect";
                WarningText.Text = ex.Message;
            }
        }
        finally
        {
            _connecting = false;
            ConnectButton.IsEnabled = true;
        }
    }

    private void OnDisconnected(PhoneClient client, string reason)
    {
        if (client != _client) return;
        _client = null;
        _ = client.DisposeAsync().AsTask();
        _pipeline.ClearLastFrame();
        _pipeline.Paused = false;
        _preview.Clear();
        PreviewOverlay.Text = "No video";
        PhoneControls.IsEnabled = false;
        DisconnectButton.IsEnabled = false;
        _status = null;
        _videoFormat = "";

        if (_userDisconnected)
        {
            StatusText.Text = "Not connected";
            return;
        }
        StatusText.Text = "Connection lost";
        WarningText.Text = reason;
        if (_settings.AutoReconnect && _target != null)
        {
            StatusText.Text = "Connection lost — reconnecting…";
            _reconnectTimer.Start();
        }
    }

    private async Task TryReconnectAsync()
    {
        if (_client != null || _userDisconnected || _target == null || _connecting)
        {
            _reconnectTimer.Stop();
            return;
        }
        // If the phone moved to a new IP, use the rediscovered address.
        if (_target is ConnectTarget.Wifi wifi)
        {
            await RefreshPhonesAsync();
            var same = _phones.Select(p => p.Target).OfType<ConnectTarget.Wifi>().FirstOrDefault(p => p.Name == wifi.Name);
            if (same != null) _target = same;
        }
        await ConnectAsync(_target, quiet: true);
    }

    private async Task DisconnectCurrentAsync()
    {
        var client = _client;
        _client = null;
        if (client != null) await client.DisposeAsync();
        _pipeline.ClearLastFrame();
        _preview.Clear();
        PreviewOverlay.Text = "No video";
        PhoneControls.IsEnabled = false;
        DisconnectButton.IsEnabled = false;
    }

    private void RememberTarget(ConnectTarget target, string deviceName)
    {
        switch (target)
        {
            case ConnectTarget.Wifi w:
                _settings.LastTargetKind = "wifi";
                _settings.LastAddress = w.Address.ToString();
                _settings.LastName = w.Name;
                break;
            case ConnectTarget.Usb u:
                _settings.LastTargetKind = "usb";
                _settings.LastUsbSerial = u.Serial;
                _settings.LastName = u.Name;
                break;
            case ConnectTarget.Adb a:
                _settings.LastTargetKind = "adb";
                _settings.LastUsbSerial = a.Serial;
                _settings.LastName = a.Name;
                break;
        }
        _settings.Save();
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (PhoneList.SelectedItem is PhoneEntry entry)
        {
            await ConnectAsync(entry.Target);
        }
        else
        {
            WarningText.Text = "Select a phone in the list (or type its IP address below).";
        }
    }

    private async void PhoneList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (PhoneList.SelectedItem is PhoneEntry entry) await ConnectAsync(entry.Target);
    }

    private async void ConnectIp_Click(object sender, RoutedEventArgs e)
    {
        var text = IpBox.Text.Trim();
        var port = LinkCamProtocol.Port;
        var colon = text.LastIndexOf(':');
        if (colon > 0 && int.TryParse(text[(colon + 1)..], out var p))
        {
            port = p;
            text = text[..colon];
        }
        if (!IPAddress.TryParse(text, out var ip))
        {
            WarningText.Text = "Type the address shown in the iPhone app, for example 192.168.1.23";
            return;
        }
        await ConnectAsync(new ConnectTarget.Wifi(ip.ToString(), ip, port));
    }

    private async void Disconnect_Click(object sender, RoutedEventArgs e)
    {
        _userDisconnected = true;
        _reconnectTimer.Stop();
        await DisconnectCurrentAsync();
        StatusText.Text = "Not connected";
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshPhonesAsync();

    // ---------- pairing ----------

    private void Pair_Click(object sender, RoutedEventArgs e)
    {
        var window = new PairWindow(_identity) { Owner = this };
        window.ShowDialog();
        if (window.ResetRequested) ResetPairing(confirm: false);
    }

    private void ResetPairing_Click(object sender, RoutedEventArgs e) => ResetPairing(confirm: true);

    private void ResetPairing(bool confirm)
    {
        if (confirm && MessageBox.Show(this,
                "Create a new pairing key? Every phone will need to scan the new QR code before it can connect again.",
                "Reset pairing", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        _identity = PairingStore.Reset();
        _ = DisconnectCurrentAsync();
        new PairWindow(_identity) { Owner = this }.ShowDialog();
    }

    // ---------- status from the phone ----------

    private void ApplyCapabilities(JsonElement caps)
    {
        _updatingUi = true;
        try
        {
            var lenses = new List<LensEntry>();
            if (caps.TryGetProperty("lenses", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var l in arr.EnumerateArray())
                    lenses.Add(new LensEntry(l.GetProperty("id").GetString() ?? "", l.GetProperty("name").GetString() ?? "Camera"));
            }
            LensBox.ItemsSource = lenses;
            if (caps.TryGetProperty("features", out var features))
            {
                CenterStageCheck.IsEnabled = features.TryGetProperty("centerStage", out var cs) && cs.GetBoolean();
                TorchCheck.IsEnabled = features.TryGetProperty("torch", out var t) && t.GetBoolean();
            }
        }
        finally
        {
            _updatingUi = false;
        }
    }

    private void ApplyStatus(JsonElement s)
    {
        _status = s;
        var paused = s.TryGetProperty("paused", out var p) && p.GetBoolean();
        _pipeline.Paused = paused;

        _updatingUi = true;
        try
        {
            if (s.TryGetProperty("lens", out var lens))
            {
                var id = lens.GetString();
                LensBox.SelectedItem = (LensBox.ItemsSource as IEnumerable<LensEntry>)?.FirstOrDefault(l => l.Id == id);
            }
            if (s.TryGetProperty("resolution", out var res))
                SelectByContent(ResolutionBox, res.GetString());
            if (s.TryGetProperty("targetFps", out var fps) && fps.TryGetInt32(out var f))
                SelectByContent(FpsBox, f.ToString());
            if (s.TryGetProperty("mic", out var mic)) MicCheck.IsChecked = mic.GetBoolean();
            if (s.TryGetProperty("blur", out var blur)) BlurCheck.IsChecked = blur.GetBoolean();
            if (s.TryGetProperty("centerStage", out var cs)) CenterStageCheck.IsChecked = cs.GetBoolean();
            if (s.TryGetProperty("centerStageSupported", out var css)) CenterStageCheck.IsEnabled = css.GetBoolean();
            if (s.TryGetProperty("torch", out var torch)) TorchCheck.IsChecked = torch.GetBoolean();
        }
        finally
        {
            _updatingUi = false;
        }

        var warnings = new List<string>();
        if (paused) warnings.Add("iPhone paused the camera — bring LinkCam back to the front on the phone (iOS stops the camera for background apps).");
        var thermal = s.TryGetProperty("thermal", out var th) ? th.GetString() : null;
        if (thermal is "serious" or "critical") warnings.Add("iPhone is hot — quality reduced. Take it out of its case or out of direct sunlight.");
        var charging = s.TryGetProperty("charging", out var ch) && ch.GetBoolean();
        if (s.TryGetProperty("battery", out var b) && b.GetDouble() < 0.2 && !charging)
            warnings.Add($"iPhone battery {b.GetDouble():P0} — plug it in.");
        if (s.TryGetProperty("dropped", out var dr) && dr.GetInt32() > 0 && _rttMs > 150)
            warnings.Add("Wi-Fi is struggling: use 5 GHz Wi-Fi, move closer to the router, or connect by USB.");
        WarningText.Text = string.Join("  ", warnings);
        if (paused) PreviewOverlay.Text = "Paused on iPhone";
        else if (PreviewOverlay.Text == "Paused on iPhone") PreviewOverlay.Text = "";
    }

    private static void SelectByContent(ComboBox box, string? content)
    {
        foreach (var item in box.Items.OfType<ComboBoxItem>())
        {
            if ((item.Content as string) == content)
            {
                box.SelectedItem = item;
                return;
            }
        }
    }

    private void UpdateStats()
    {
        if (_sink.CameraStarted)
        {
            VcamStatus.Text = _sink.ActiveKind == "DirectShow"
                ? "On (Windows 10 DirectShow camera). Choose “LinkCam” in Zoom, Teams, Skype or your browser. The built-in Windows Camera app can't use DirectShow cameras."
                : _sink.Connected
                    ? "On. Choose “LinkCam” as the camera in Zoom, Teams, Meet or the Camera app."
                    : "On. It appears as “LinkCam” in camera lists (it shows a placeholder until a phone connects).";
        }

        if (_client == null)
        {
            StatsText.Text = "";
            return;
        }

        var parts = new List<string>
        {
            $"{_pipeline.PresentedFps} fps",
            string.IsNullOrEmpty(_videoFormat) ? "" : _videoFormat,
            $"RTT {_rttMs:0} ms",
            $"jitter buffer {_pipeline.Clock.JitterBufferMs} ms",
        };
        parts.Add($"in {_rxKbps / 1000.0:0.0} Mbps");
        parts.Add($"queue {_pipeline.Clock.QueueDelayMs} ms");
        if (_pipeline.LateFrames > 0) parts.Add($"late {_pipeline.LateFrames}");
        if (_pipeline.DecodeErrors > 0) parts.Add($"decode errors {_pipeline.DecodeErrors}");
        if (_pipeline.WatchdogResets > 0) parts.Add($"recovered {_pipeline.WatchdogResets}×");
        if (_status is { } s)
        {
            if (s.TryGetProperty("sendKbps", out var k) && s.TryGetProperty("bitrate", out var br))
                parts.Add($"{k.GetInt32() / 1000.0:0.0} Mbps (limit {br.GetInt32() / 1_000_000.0:0.0})");
            if (s.TryGetProperty("dropped", out var d) && d.GetInt32() > 0) parts.Add($"phone dropped {d.GetInt32()}");
            if (s.TryGetProperty("battery", out var b))
                parts.Add($"🔋 {b.GetDouble():P0}{(s.TryGetProperty("charging", out var c) && c.GetBoolean() ? "⚡" : "")}");
            if (s.TryGetProperty("thermal", out var t) && t.GetString() is { } thermal && thermal != "nominal") parts.Add($"thermal {thermal}");
        }
        StatsText.Text = string.Join("  ·  ", parts.Where(x => x.Length > 0));
        if (++_statsLogCounter % 5 == 0) Log.Write("stats: " + StatsText.Text);
    }

    // ---------- phone controls ----------

    private void Send(object command)
    {
        if (_updatingUi || _client == null) return;
        _ = _client.SendControlAsync(command);
    }

    private void Lens_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (LensBox.SelectedItem is LensEntry lens) Send(new { cmd = "setLens", id = lens.Id });
    }

    private void Resolution_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (ResolutionBox.SelectedItem is ComboBoxItem item) Send(new { cmd = "setResolution", preset = item.Content as string });
    }

    private void Fps_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (FpsBox.SelectedItem is ComboBoxItem item && int.TryParse(item.Content as string, out var fps)) Send(new { cmd = "setFps", fps });
    }

    private void Bitrate_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (BitrateBox.SelectedItem is ComboBoxItem item && int.TryParse(item.Tag as string, out var kbps)) Send(new { cmd = "setMaxBitrate", kbps });
    }

    private void Zoom_Changed(object sender, RoutedPropertyChangedEventArgs<double> e) => Send(new { cmd = "zoom", factor = e.NewValue });
    private void Mic_Click(object sender, RoutedEventArgs e) => Send(new { cmd = "mic", on = MicCheck.IsChecked == true });
    private void Blur_Click(object sender, RoutedEventArgs e) => Send(new { cmd = "blur", on = BlurCheck.IsChecked == true });
    private void CenterStage_Click(object sender, RoutedEventArgs e) => Send(new { cmd = "centerStage", on = CenterStageCheck.IsChecked == true });
    private void Torch_Click(object sender, RoutedEventArgs e) => Send(new { cmd = "torch", on = TorchCheck.IsChecked == true });
    private void VideoEffects_Click(object sender, RoutedEventArgs e) => Send(new { cmd = "videoEffects" });

    // ---------- PC settings ----------

    private void StartVirtualCamera()
    {
        var error = _sink.StartCamera("LinkCam");
        if (error != null)
        {
            VcamStatus.Text = error;
            _updatingUi = true;
            VirtualCamCheck.IsChecked = false;
            _updatingUi = false;
        }
        else
        {
            VcamStatus.Text = "On. It appears as “LinkCam” in camera lists.";
        }
    }

    private void VirtualCam_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi) return;
        if (VirtualCamCheck.IsChecked == true)
        {
            StartVirtualCamera();
        }
        else
        {
            _sink.StopCamera();
            VcamStatus.Text = "Off. Meeting apps won't see the iPhone camera.";
        }
        _settings.VirtualCameraEnabled = VirtualCamCheck.IsChecked == true;
        _settings.Save();
    }

    private void LoadAudioDevices()
    {
        var names = new List<string> { AudioOff, AudioDefault };
        names.AddRange(WaveOutPlayer.ListDevices().Select(d => d.Name).Distinct());
        _updatingUi = true;
        AudioBox.ItemsSource = names;
        // First run: prefer VB-CABLE if installed so the phone mic is usable in calls.
        var preferred = _settings.AudioDevice ?? WaveOutPlayer.FindVirtualCableDevice() ?? AudioDefault;
        AudioBox.SelectedItem = names.Contains(preferred) ? preferred : AudioDefault;
        _updatingUi = false;
    }

    private void EnsureAudioOutput()
    {
        var choice = AudioBox.SelectedItem as string ?? AudioDefault;
        try
        {
            _pipeline.SetAudioOutput(choice == AudioOff ? null : new WaveOutPlayer(choice == AudioDefault ? null : choice));
        }
        catch (Exception ex)
        {
            _pipeline.SetAudioOutput(null);
            WarningText.Text = ex.Message;
        }
    }

    private void Audio_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi) return;
        _settings.AudioDevice = AudioBox.SelectedItem as string;
        _settings.Save();
        if (_client != null) EnsureAudioOutput();
    }

    private void Av_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        var ms = (int)Math.Round(e.NewValue);
        if (AvLabel != null) AvLabel.Text = $"Audio/video sync: {ms:+0;-0;0} ms";
        if (_pipeline == null || _updatingUi) return;
        _pipeline.AvOffsetMs = ms;
        _settings.AvOffsetMs = ms;
        _settings.Save();
    }

    /// <summary>
    /// Every 0.5 s: tell the phone how fast data arrives and how much queuing delay we see, so it can
    /// lower its bitrate before Wi-Fi buffers fill up (instead of freezing and dropping frames).
    /// </summary>
    private void SendNetworkFeedback()
    {
        var client = _client;
        if (client == null) return;
        var now = Environment.TickCount64;
        var bytes = client.BytesReceived;
        var elapsed = Math.Max(1, now - _lastRxTicks);
        _rxKbps = (int)((bytes - _lastRxBytes) * 8 / elapsed); // bits per ms = kbit/s
        _lastRxBytes = bytes;
        _lastRxTicks = now;
        _ = client.SendControlAsync(new { cmd = "netstats", rxKbps = _rxKbps, delayMs = _pipeline.Clock.QueueDelayMs });
    }

    private void ApplySmoothness()
    {
        if (SmoothnessBox.SelectedItem is ComboBoxItem { Tag: string tag } && tag.Split(',') is [var min, var max]
            && int.TryParse(min, out var minMs) && int.TryParse(max, out var maxMs))
        {
            _pipeline.Clock.SetProfile(minMs, maxMs);
        }
    }

    private void Smoothness_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_pipeline == null) return;
        ApplySmoothness();
        if (_updatingUi) return;
        _settings.Smoothness = SmoothnessBox.SelectedIndex;
        _settings.Save();
    }

    private void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(PairingStore.Folder);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{Log.FilePath}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            WarningText.Text = ex.Message;
        }
    }

    private void AutoReconnect_Click(object sender, RoutedEventArgs e)
    {
        _settings.AutoReconnect = AutoReconnectCheck.IsChecked == true;
        _settings.Save();
    }
}
