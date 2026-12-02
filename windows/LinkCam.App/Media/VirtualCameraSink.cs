using System.IO.MemoryMappedFiles;

namespace LinkCam.Media;

/// <summary>
/// Publishes frames to the virtual camera media source through shared memory.
/// Layout must match windows/LinkCamVCam/LcShared.h.
/// </summary>
public sealed unsafe class VirtualCameraSink : IDisposable
{
    private const string SectionName = @"Global\LinkCamVCamFrame_v1";
    private const uint Magic = 0x4643564C;
    private const int HeaderSize = 64;
    private const int MaxWidth = 1920, MaxHeight = 1920;
    private const long SectionSize = HeaderSize + (long)MaxWidth * MaxHeight * 3 / 2;
    private const uint FlagPaused = 1;

    private MemoryMappedFile? _file;
    private MemoryMappedViewAccessor? _view;
    private byte* _ptr;
    private long _lastAttempt;
    private bool _cameraStarted;

    public bool CameraStarted => _cameraStarted;

    /// <summary>True once a camera app has opened the virtual camera at least once (section exists).</summary>
    public bool Connected => _ptr != null;

    public static bool IsRegistered()
    {
        try { return Native.lc_vcam_is_registered() == 1; }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    /// <summary>Creates the "LinkCam" camera for this Windows session. Returns an error message, or null on success.</summary>
    public string? StartCamera(string name)
    {
        if (_cameraStarted) return null;
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            return "The virtual camera needs Windows 11.";
        if (!IsRegistered())
            return "Virtual camera isn't installed. Run windows\\scripts\\install-vcam.ps1 as administrator.";
        try
        {
            var hr = Native.lc_vcam_start(name);
            if (hr < 0)
            {
                return hr == unchecked((int)0x80070005)
                    ? "Access denied starting the virtual camera. Install LinkCamVCam.dll to a folder every account can read (the install script uses C:\\Program Files\\LinkCam)."
                    : $"Couldn't start the virtual camera (0x{hr:X8}).";
            }
            _cameraStarted = true;
            return null;
        }
        catch (DllNotFoundException)
        {
            return "LinkCamVCam.dll is missing next to LinkCam.exe. Build the LinkCamVCam project first.";
        }
    }

    public void StopCamera()
    {
        if (!_cameraStarted) return;
        try { Native.lc_vcam_stop(); } catch { /* ignore */ }
        _cameraStarted = false;
    }

    private bool TryOpen()
    {
        if (_ptr != null) return true;
        var now = Environment.TickCount64;
        if (now - _lastAttempt < 1000) return false;
        _lastAttempt = now;
        try
        {
            // Created by the media source inside the Frame Server service when an app opens the camera.
            _file = MemoryMappedFile.OpenExisting(SectionName, MemoryMappedFileRights.ReadWrite);
            _view = _file.CreateViewAccessor(0, SectionSize, MemoryMappedFileAccess.ReadWrite);
            byte* p = null;
            _view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
            _ptr = p + _view.PointerOffset;
            return true;
        }
        catch
        {
            _view?.Dispose();
            _file?.Dispose();
            _view = null;
            _file = null;
            return false;
        }
    }

    /// <summary>Writes a tightly packed NV12 frame. When <paramref name="paused"/>, the image is dimmed.</summary>
    public void WriteFrame(byte[] nv12, int width, int height, long timestamp, bool paused)
    {
        if (width <= 0 || height <= 0 || width > MaxWidth || height > MaxHeight || (width & 1) != 0 || (height & 1) != 0) return;
        if (!TryOpen()) return;

        var seq = (long*)(_ptr + 8);
        Interlocked.Increment(ref *seq); // odd: writing

        var ySize = width * height;
        var total = ySize * 3 / 2;
        fixed (byte* src = nv12)
        {
            var dst = _ptr + HeaderSize;
            if (!paused)
            {
                Buffer.MemoryCopy(src, dst, total, total);
            }
            else
            {
                for (var i = 0; i < ySize; i++) dst[i] = (byte)(16 + ((src[i] - 16) * 2 / 5));
                Buffer.MemoryCopy(src + ySize, dst + ySize, total - ySize, total - ySize);
            }
        }

        *(uint*)(_ptr + 16) = (uint)width;
        *(uint*)(_ptr + 20) = (uint)height;
        *(long*)(_ptr + 24) = timestamp;
        *(uint*)(_ptr + 40) = paused ? FlagPaused : 0;
        *(uint*)(_ptr + 4) = 1;
        *(uint*)(_ptr + 0) = Magic;

        Interlocked.Increment(ref *seq); // even: stable
        Volatile.Write(ref *(long*)(_ptr + 32), Environment.TickCount64);
    }

    public void Dispose()
    {
        StopCamera();
        if (_view != null)
        {
            _view.SafeMemoryMappedViewHandle.ReleasePointer();
            _view.Dispose();
        }
        _file?.Dispose();
        _ptr = null;
    }
}
