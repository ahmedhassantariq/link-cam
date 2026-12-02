using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace LinkCam.Media;

/// <summary>
/// Publishes frames to the virtual cameras through shared memory (layout: windows/shared/LcShared.h).
///  • Windows 11: Media Foundation camera (LinkCamVCam.dll) running in the Frame Server service, which
///    creates the Global section; we open it once a camera app starts the camera.
///  • Windows 10: DirectShow camera (LinkCamDShow.dll) running inside each camera app; we create the
///    session-local section at startup and the filter opens it.
/// Every frame is written to whichever sections exist.
/// </summary>
public sealed unsafe class VirtualCameraSink : IDisposable
{
    private const string GlobalName = @"Global\LinkCamVCamFrame_v1";
    private const string LocalName = @"Local\LinkCamFrame_v1";
    private const string DirectShowClsid = "{2D259D2A-AF81-4B3E-AEF8-9D7A1FE37254}";
    private const string MediaFoundationClsid = "{277C94A2-5615-4874-BC50-66A150EE46CA}";
    private const uint Magic = 0x4643564C;
    private const int HeaderSize = 64;
    private const int MaxWidth = 1920, MaxHeight = 1920;
    private const long SectionSize = HeaderSize + (long)MaxWidth * MaxHeight * 3 / 2;
    private const uint FlagPaused = 1;

    private MemoryMappedFile? _globalFile;
    private MemoryMappedViewAccessor? _globalView;
    private byte* _global;
    private IntPtr _localHandle;
    private byte* _local;
    private long _lastAttempt;
    private bool _mfCameraStarted;

    public static bool IsWindows11 => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);

    /// <summary>"Media Foundation" (Windows 11), "DirectShow" (Windows 10), or null when off.</summary>
    public string? ActiveKind { get; private set; }

    public bool CameraStarted => ActiveKind != null;

    /// <summary>Windows 11: true once a camera app has opened the camera. Windows 10: always true while on.</summary>
    public bool Connected => _global != null || (ActiveKind == "DirectShow" && _local != null);

    public VirtualCameraSink()
    {
        TryCreateLocalSection();
    }

    public static bool IsDirectShowRegistered() => ClsidRegistered(DirectShowClsid);
    public static bool IsMediaFoundationRegistered() => ClsidRegistered(MediaFoundationClsid);

    private static bool ClsidRegistered(string clsid)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Classes\CLSID\{clsid}\InprocServer32");
            return key != null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Turns the "LinkCam" camera on. Returns an error message, or null on success.</summary>
    public string? StartCamera(string name)
    {
        if (CameraStarted) return null;

        if (IsWindows11 && IsMediaFoundationRegistered())
        {
            try
            {
                var hr = Native.lc_vcam_start(name);
                if (hr >= 0)
                {
                    _mfCameraStarted = true;
                    ActiveKind = "Media Foundation";
                    return null;
                }
                if (!IsDirectShowRegistered())
                {
                    return hr == unchecked((int)0x80070005)
                        ? "Access denied starting the virtual camera. Re-run install-vcam.ps1 (it installs to C:\\Program Files\\LinkCam)."
                        : $"Couldn't start the virtual camera (0x{hr:X8}).";
                }
            }
            catch (DllNotFoundException)
            {
                return "LinkCamVCam.dll is missing next to LinkCam.exe.";
            }
        }

        if (IsDirectShowRegistered())
        {
            // The DirectShow filter is always listed by Windows; it shows our frames whenever we write them.
            if (_local == null) TryCreateLocalSection();
            if (_local == null) return "Couldn't create the shared video buffer for the DirectShow camera.";
            ActiveKind = "DirectShow";
            return null;
        }

        return IsWindows11
            ? "Virtual camera isn't installed. Run install-vcam.ps1 (as administrator) once."
            : "Virtual camera isn't installed. Run install-vcam.ps1 (as administrator) once — on Windows 10 it installs the DirectShow camera.";
    }

    public void StopCamera()
    {
        if (_mfCameraStarted)
        {
            try { Native.lc_vcam_stop(); } catch { /* ignore */ }
            _mfCameraStarted = false;
        }
        ActiveKind = null;
    }

    private void TryOpenGlobal()
    {
        if (_global != null || !_mfCameraStarted) return;
        var now = Environment.TickCount64;
        if (now - _lastAttempt < 1000) return;
        _lastAttempt = now;
        try
        {
            // Created by the media source inside the Frame Server service when an app opens the camera.
            _globalFile = MemoryMappedFile.OpenExisting(GlobalName, MemoryMappedFileRights.ReadWrite);
            _globalView = _globalFile.CreateViewAccessor(0, SectionSize, MemoryMappedFileAccess.ReadWrite);
            byte* p = null;
            _globalView.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
            _global = p + _globalView.PointerOffset;
        }
        catch
        {
            _globalView?.Dispose();
            _globalFile?.Dispose();
            _globalView = null;
            _globalFile = null;
        }
    }

    private void TryCreateLocalSection()
    {
        if (!OperatingSystem.IsWindows() || _local != null) return;
        // Readable by camera apps in this session, including low-integrity ones (browser capture processes).
        var sa = new SecurityAttributes { nLength = Marshal.SizeOf<SecurityAttributes>() };
        if (ConvertStringSecurityDescriptorToSecurityDescriptorW("D:(A;;GA;;;WD)(A;;GA;;;SY)S:(ML;;NW;;;LW)", 1, out var sd, IntPtr.Zero))
            sa.lpSecurityDescriptor = sd;
        try
        {
            var handle = CreateFileMappingW(new IntPtr(-1), ref sa, PAGE_READWRITE, (uint)(SectionSize >> 32), (uint)SectionSize, LocalName);
            if (handle == IntPtr.Zero)
            {
                // Setting the integrity label can be refused by policy; retry with default security.
                handle = CreateFileMappingW(new IntPtr(-1), IntPtr.Zero, PAGE_READWRITE, (uint)(SectionSize >> 32), (uint)SectionSize, LocalName);
            }
            if (handle == IntPtr.Zero) return;
            var view = MapViewOfFile(handle, FILE_MAP_ALL_ACCESS, 0, 0, (UIntPtr)SectionSize);
            if (view == IntPtr.Zero)
            {
                CloseHandle(handle);
                return;
            }
            _localHandle = handle;
            _local = (byte*)view;
        }
        finally
        {
            if (sd != IntPtr.Zero) LocalFree(sd);
        }
    }

    /// <summary>Writes a tightly packed NV12 frame. When <paramref name="paused"/>, the image is dimmed.</summary>
    public void WriteFrame(byte[] nv12, int width, int height, long timestamp, bool paused)
    {
        if (width <= 0 || height <= 0 || width > MaxWidth || height > MaxHeight || (width & 1) != 0 || (height & 1) != 0) return;
        if (!CameraStarted) return;
        TryOpenGlobal();
        if (_local != null) Write(_local, nv12, width, height, timestamp, paused);
        if (_global != null) Write(_global, nv12, width, height, timestamp, paused);
    }

    private static void Write(byte* section, byte[] nv12, int width, int height, long timestamp, bool paused)
    {
        var seq = (long*)(section + 8);
        Interlocked.Increment(ref *seq); // odd: writing

        var ySize = width * height;
        var total = ySize * 3 / 2;
        fixed (byte* src = nv12)
        {
            var dst = section + HeaderSize;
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

        *(uint*)(section + 16) = (uint)width;
        *(uint*)(section + 20) = (uint)height;
        *(long*)(section + 24) = timestamp;
        *(uint*)(section + 40) = paused ? FlagPaused : 0;
        *(uint*)(section + 4) = 1;
        *(uint*)(section + 0) = Magic;

        Interlocked.Increment(ref *seq); // even: stable
        Volatile.Write(ref *(long*)(section + 32), Environment.TickCount64);
    }

    public void Dispose()
    {
        StopCamera();
        if (_globalView != null)
        {
            _globalView.SafeMemoryMappedViewHandle.ReleasePointer();
            _globalView.Dispose();
        }
        _globalFile?.Dispose();
        _global = null;
        if (_local != null)
        {
            UnmapViewOfFile((IntPtr)_local);
            _local = null;
        }
        if (_localHandle != IntPtr.Zero)
        {
            CloseHandle(_localHandle);
            _localHandle = IntPtr.Zero;
        }
    }

    // ---- Win32 ----
    private const uint PAGE_READWRITE = 0x04;
    private const uint FILE_MAP_ALL_ACCESS = 0xF001F;

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        public int bInheritHandle;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileMappingW(IntPtr hFile, ref SecurityAttributes lpAttributes, uint flProtect,
        uint dwMaximumSizeHigh, uint dwMaximumSizeLow, string lpName);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileMappingW(IntPtr hFile, IntPtr lpAttributes, uint flProtect,
        uint dwMaximumSizeHigh, uint dwMaximumSizeLow, string lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr MapViewOfFile(IntPtr hFileMappingObject, uint dwDesiredAccess, uint dwFileOffsetHigh,
        uint dwFileOffsetLow, UIntPtr dwNumberOfBytesToMap);

    [DllImport("kernel32.dll")]
    private static extern bool UnmapViewOfFile(IntPtr lpBaseAddress);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string stringSecurityDescriptor,
        uint stringSdRevision, out IntPtr securityDescriptor, IntPtr securityDescriptorSize);
}
