using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LinkCam.Media;

namespace LinkCam.Views;

/// <summary>
/// Small, cheap preview of what the virtual camera is sending: downscaled to ≤ 640 px wide and ~15 fps,
/// converted NV12 → BGR on the playout thread, then blitted on the UI thread.
/// </summary>
public sealed class PreviewRenderer(Image image, Dispatcher dispatcher)
{
    private const int MaxWidth = 640;
    private WriteableBitmap? _bitmap;
    private byte[] _buffer = [];
    private int _busy;
    private long _lastTick;
    private bool _shownAny;

    public event Action? FirstFrameShown;

    /// <summary>Called on the playout thread. Must copy what it needs before returning.</summary>
    public void OnFrame(VideoFrame frame, bool paused)
    {
        var now = Environment.TickCount64;
        if (now - _lastTick < 66) return;
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return; // UI hasn't drawn the previous one yet
        _lastTick = now;

        var step = Math.Max(1, (frame.Width + MaxWidth - 1) / MaxWidth);
        var w = frame.Width / step;
        var h = frame.Height / step;
        if (w <= 0 || h <= 0)
        {
            _busy = 0;
            return;
        }
        if (_buffer.Length < w * h * 4) _buffer = new byte[w * h * 4];
        Convert(frame, step, w, h, _buffer, paused);

        var buffer = _buffer;
        dispatcher.BeginInvoke(() =>
        {
            try
            {
                if (_bitmap == null || _bitmap.PixelWidth != w || _bitmap.PixelHeight != h)
                {
                    _bitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
                    image.Source = _bitmap;
                }
                _bitmap.WritePixels(new Int32Rect(0, 0, w, h), buffer, w * 4, 0);
                if (!_shownAny)
                {
                    _shownAny = true;
                    FirstFrameShown?.Invoke();
                }
            }
            finally
            {
                Interlocked.Exchange(ref _busy, 0);
            }
        });
    }

    public void Clear()
    {
        dispatcher.BeginInvoke(() =>
        {
            image.Source = null;
            _bitmap = null;
            _shownAny = false;
        });
    }

    private static void Convert(VideoFrame f, int step, int w, int h, byte[] dst, bool dim)
    {
        var src = f.Data;
        var stride = f.Width;
        var uvBase = f.Width * f.Height;
        for (var y = 0; y < h; y++)
        {
            var sy = y * step;
            var yRow = sy * stride;
            var uvRow = uvBase + (sy / 2) * stride;
            var o = y * w * 4;
            for (var x = 0; x < w; x++)
            {
                var sx = x * step;
                var c = 298 * (src[yRow + sx] - 16);
                if (dim) c = c * 2 / 5;
                var uvx = uvRow + (sx & ~1);
                var u = src[uvx] - 128;
                var v = src[uvx + 1] - 128;
                dst[o++] = Clamp((c + 516 * u + 128) >> 8);
                dst[o++] = Clamp((c - 100 * u - 208 * v + 128) >> 8);
                dst[o++] = Clamp((c + 409 * v + 128) >> 8);
                dst[o++] = 255;
            }
        }
    }

    private static byte Clamp(int v) => (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
}
