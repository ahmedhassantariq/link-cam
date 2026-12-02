using System.Runtime.InteropServices;

namespace LinkCam.Media;

/// <summary>
/// Low-latency PCM playback with the classic waveOut API (no dependencies; Windows routes it through WASAPI).
/// 48 kHz mono 16-bit. Keeps a constant ~60 ms device queue, padding with silence when starved.
/// </summary>
public sealed class WaveOutPlayer : IDisposable
{
    public const int SampleRate = 48_000;
    private const int BytesPerMs = SampleRate * 2 / 1000; // mono s16
    private const int ChunkMs = 10;
    private const int ChunkBytes = ChunkMs * BytesPerMs;
    private const int ChunkCount = 6;
    public const int DeviceLatencyMs = ChunkMs * ChunkCount;
    private const int MaxBufferedMs = 160;

    private readonly IntPtr _wave;
    private readonly IntPtr[] _headers = new IntPtr[ChunkCount];
    private readonly IntPtr[] _data = new IntPtr[ChunkCount];
    private readonly bool[] _queued = new bool[ChunkCount];
    private readonly AutoResetEvent _event = new(false);
    private readonly Thread _thread;
    private readonly object _lock = new();
    private readonly byte[] _fifo = new byte[BytesPerMs * 1000];
    private int _fifoStart;
    private int _fifoCount;
    private volatile bool _running = true;
    private int _overflowDrops;

    public string DeviceName { get; }

    public int BufferedMs
    {
        get { lock (_lock) return _fifoCount / BytesPerMs; }
    }

    public int OverflowDrops => _overflowDrops;

    /// <param name="deviceName">Device name from <see cref="ListDevices"/>, or null for the default device.</param>
    public WaveOutPlayer(string? deviceName)
    {
        var deviceId = WAVE_MAPPER;
        DeviceName = "Default output";
        if (!string.IsNullOrEmpty(deviceName))
        {
            var match = ListDevices().FirstOrDefault(d => d.Name == deviceName);
            if (match.Name != null)
            {
                deviceId = match.Id;
                DeviceName = match.Name;
            }
        }

        var format = new WaveFormatEx
        {
            wFormatTag = 1, // PCM
            nChannels = 1,
            nSamplesPerSec = SampleRate,
            wBitsPerSample = 16,
            nBlockAlign = 2,
            nAvgBytesPerSec = SampleRate * 2,
            cbSize = 0,
        };
        var rc = waveOutOpen(out _wave, deviceId, ref format, _event.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, CALLBACK_EVENT);
        if (rc != 0) throw new InvalidOperationException($"Couldn't open audio output “{DeviceName}” (MMRESULT {rc}).");

        var headerSize = Marshal.SizeOf<WaveHdr>();
        for (var i = 0; i < ChunkCount; i++)
        {
            _data[i] = Marshal.AllocHGlobal(ChunkBytes);
            _headers[i] = Marshal.AllocHGlobal(headerSize);
            var hdr = new WaveHdr { lpData = _data[i], dwBufferLength = ChunkBytes };
            Marshal.StructureToPtr(hdr, _headers[i], false);
            waveOutPrepareHeader(_wave, _headers[i], headerSize);
        }

        _thread = new Thread(Run) { IsBackground = true, Name = "LinkCam audio", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    public static List<(int Id, string Name)> ListDevices()
    {
        var list = new List<(int, string)>();
        try
        {
            var count = waveOutGetNumDevs();
            for (var i = 0; i < count; i++)
            {
                if (waveOutGetDevCaps((IntPtr)i, out var caps, Marshal.SizeOf<WaveOutCaps>()) == 0)
                    list.Add((i, caps.szPname));
            }
        }
        catch
        {
            // not on Windows
        }
        return list;
    }

    /// <summary>Name of a VB-Audio "CABLE Input" style device, if installed (lets calls use the phone mic).</summary>
    public static string? FindVirtualCableDevice() =>
        ListDevices().Select(d => d.Name).FirstOrDefault(n => n.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase));

    public void Enqueue(ReadOnlySpan<byte> pcm)
    {
        lock (_lock)
        {
            // Too far ahead (clock drift or burst): drop the oldest audio to stay in sync.
            var maxBytes = MaxBufferedMs * BytesPerMs;
            if (_fifoCount + pcm.Length > maxBytes)
            {
                var drop = Math.Min(_fifoCount, _fifoCount + pcm.Length - maxBytes / 2);
                drop -= drop % 2;
                _fifoStart = (_fifoStart + drop) % _fifo.Length;
                _fifoCount -= drop;
                _overflowDrops++;
            }
            foreach (var b in pcm)
            {
                if (_fifoCount >= _fifo.Length) break;
                _fifo[(_fifoStart + _fifoCount) % _fifo.Length] = b;
                _fifoCount++;
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _fifoStart = 0;
            _fifoCount = 0;
        }
    }

    private void Run()
    {
        var chunk = new byte[ChunkBytes];
        var headerSize = Marshal.SizeOf<WaveHdr>();
        while (_running)
        {
            for (var i = 0; i < ChunkCount && _running; i++)
            {
                if (_queued[i])
                {
                    var flags = (uint)Marshal.ReadInt32(_headers[i], WaveHdrFlagsOffset);
                    if ((flags & WHDR_DONE) == 0) continue;
                    _queued[i] = false;
                }

                Array.Clear(chunk);
                lock (_lock)
                {
                    var n = Math.Min(_fifoCount, ChunkBytes);
                    for (var k = 0; k < n; k++) chunk[k] = _fifo[(_fifoStart + k) % _fifo.Length];
                    _fifoStart = (_fifoStart + n) % _fifo.Length;
                    _fifoCount -= n;
                }
                Marshal.Copy(chunk, 0, _data[i], ChunkBytes);
                if (waveOutWrite(_wave, _headers[i], headerSize) == 0) _queued[i] = true;
            }
            _event.WaitOne(20);
        }
    }

    public void Dispose()
    {
        _running = false;
        _event.Set();
        _thread.Join(500);
        waveOutReset(_wave);
        var headerSize = Marshal.SizeOf<WaveHdr>();
        for (var i = 0; i < ChunkCount; i++)
        {
            waveOutUnprepareHeader(_wave, _headers[i], headerSize);
            Marshal.FreeHGlobal(_headers[i]);
            Marshal.FreeHGlobal(_data[i]);
        }
        waveOutClose(_wave);
        _event.Dispose();
    }

    // ---- winmm interop ----
    private const int WAVE_MAPPER = -1;
    private const int CALLBACK_EVENT = 0x50000;
    private const uint WHDR_DONE = 0x1;
    private static readonly int WaveHdrFlagsOffset = (int)Marshal.OffsetOf<WaveHdr>(nameof(WaveHdr.dwFlags));

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveFormatEx
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public int nSamplesPerSec;
        public int nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHdr
    {
        public IntPtr lpData;
        public int dwBufferLength;
        public int dwBytesRecorded;
        public IntPtr dwUser;
        public int dwFlags;
        public int dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WaveOutCaps
    {
        public ushort wMid;
        public ushort wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szPname;
        public uint dwFormats;
        public ushort wChannels;
        public ushort wReserved1;
        public uint dwSupport;
    }

    [DllImport("winmm.dll")] private static extern int waveOutOpen(out IntPtr hwo, int uDeviceID, ref WaveFormatEx pwfx, IntPtr dwCallback, IntPtr dwInstance, int fdwOpen);
    [DllImport("winmm.dll")] private static extern int waveOutPrepareHeader(IntPtr hwo, IntPtr pwh, int cbwh);
    [DllImport("winmm.dll")] private static extern int waveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, int cbwh);
    [DllImport("winmm.dll")] private static extern int waveOutWrite(IntPtr hwo, IntPtr pwh, int cbwh);
    [DllImport("winmm.dll")] private static extern int waveOutReset(IntPtr hwo);
    [DllImport("winmm.dll")] private static extern int waveOutClose(IntPtr hwo);
    [DllImport("winmm.dll")] private static extern int waveOutGetNumDevs();
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] private static extern int waveOutGetDevCaps(IntPtr uDeviceID, out WaveOutCaps pwoc, int cbwoc);
}
