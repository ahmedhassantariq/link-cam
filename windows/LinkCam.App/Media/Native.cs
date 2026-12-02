using System.Runtime.InteropServices;

namespace LinkCam.Media;

/// <summary>Exports of LinkCamVCam.dll (windows/LinkCamVCam/Exports.cpp).</summary>
internal static class Native
{
    private const string Dll = "LinkCamVCam.dll";

    [DllImport(Dll)] public static extern IntPtr lc_decoder_create();
    [DllImport(Dll)] public static extern int lc_decoder_decode(IntPtr decoder, byte[] data, int length, long timestamp);
    [DllImport(Dll)] public static extern int lc_decoder_receive(IntPtr decoder, byte[]? dst, int capacity, out int width, out int height, out long timestamp);
    [DllImport(Dll)] public static extern void lc_decoder_flush(IntPtr decoder);
    [DllImport(Dll)] public static extern void lc_decoder_destroy(IntPtr decoder);

    [DllImport(Dll, CharSet = CharSet.Unicode)] public static extern int lc_vcam_start(string friendlyName);
    [DllImport(Dll)] public static extern int lc_vcam_stop();
    [DllImport(Dll)] public static extern int lc_vcam_is_registered();

    [DllImport("winmm.dll")] public static extern uint timeBeginPeriod(uint period);
    [DllImport("winmm.dll")] public static extern uint timeEndPeriod(uint period);
}

/// <summary>Recycles large frame buffers so 30 fps of 3 MB frames doesn't churn the GC.</summary>
public static class FramePool
{
    private static readonly System.Collections.Concurrent.ConcurrentBag<byte[]> Pool = new();

    public static byte[] Rent(int size)
    {
        while (Pool.TryTake(out var b))
        {
            if (b.Length >= size) return b;
        }
        return new byte[size];
    }

    public static void Return(byte[]? buffer)
    {
        if (buffer != null && Pool.Count < 12) Pool.Add(buffer);
    }
}

/// <summary>A decoded NV12 frame (tightly packed) whose buffer comes from <see cref="FramePool"/>.</summary>
public sealed class VideoFrame(byte[] data, int width, int height, ulong timestampUs)
{
    public byte[] Data { get; } = data;
    public int Width { get; } = width;
    public int Height { get; } = height;
    public ulong TimestampUs { get; } = timestampUs;
    public long DueUs { get; set; }
    public int Length => Width * Height * 3 / 2;
}

public sealed class H264Decoder : IDisposable
{
    private IntPtr _handle;
    private byte[] _scratch = new byte[1920 * 1088 * 3 / 2];

    public H264Decoder()
    {
        _handle = Native.lc_decoder_create();
        if (_handle == IntPtr.Zero)
            throw new InvalidOperationException("Couldn't create the Windows H.264 decoder (Media Foundation).");
    }

    /// <returns>HRESULT (negative = error)</returns>
    public int Decode(byte[] annexB, ulong timestampUs) =>
        Native.lc_decoder_decode(_handle, annexB, annexB.Length, (long)timestampUs * 10);

    public VideoFrame? Receive()
    {
        var r = Native.lc_decoder_receive(_handle, _scratch, _scratch.Length, out var w, out var h, out var ts);
        if (r == -2)
        {
            _scratch = new byte[w * h * 3 / 2];
            r = Native.lc_decoder_receive(_handle, _scratch, _scratch.Length, out w, out h, out ts);
        }
        if (r != 1) return null;
        var size = w * h * 3 / 2;
        var buffer = FramePool.Rent(size);
        Buffer.BlockCopy(_scratch, 0, buffer, 0, size);
        return new VideoFrame(buffer, w, h, (ulong)Math.Max(0, ts / 10));
    }

    public void Flush() => Native.lc_decoder_flush(_handle);

    public void Dispose()
    {
        if (_handle != IntPtr.Zero)
        {
            Native.lc_decoder_destroy(_handle);
            _handle = IntPtr.Zero;
        }
    }
}
