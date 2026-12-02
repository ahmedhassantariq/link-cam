using System.Diagnostics;

namespace LinkCam.Media;

/// <summary>
/// Maps phone capture timestamps (µs) to local playout times, shared by audio and video so they stay in sync.
///
/// transit = localArrival - phoneTimestamp. Its minimum over a sliding window is the "fastest path"
/// (includes the unknown clock offset). The jitter buffer adds the ~95th percentile of extra delay,
/// so most packets arrive before they are due. Playout time = phoneTs + minTransit + jitterDelay.
/// </summary>
public sealed class SyncClock
{
    private const long WindowUs = 10_000_000;
    private long _minDelayUs = 70_000; // >= audio device queue, so audio can be scheduled on time
    private long _maxDelayUs = 400_000;

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Queue<(long At, long Transit)> _samples = new();
    private readonly object _lock = new();
    private long _minTransit = long.MaxValue;
    private long _delayUs = 80_000;
    private long _lastRecompute;

    public long NowUs => _clock.ElapsedTicks * 1_000_000 / Stopwatch.Frequency;

    public int JitterBufferMs
    {
        get { lock (_lock) return (int)(_delayUs / 1000); }
    }

    /// <summary>
    /// Smoothness vs latency. Larger minimum buffer = fewer stutters on busy Wi-Fi, more delay.
    /// </summary>
    public void SetProfile(int minDelayMs, int maxDelayMs)
    {
        lock (_lock)
        {
            _minDelayUs = Math.Max(70, minDelayMs) * 1000L;
            _maxDelayUs = Math.Max(_minDelayUs / 1000 + 50, maxDelayMs) * 1000L;
            _delayUs = Math.Clamp(_delayUs, _minDelayUs, _maxDelayUs);
        }
    }

    /// <summary>
    /// Average extra delay of packets in the last 0.5 s compared with the fastest path seen recently.
    /// Rising queuing delay means the network is buffering: the phone uses this to lower its bitrate early.
    /// </summary>
    public int QueueDelayMs
    {
        get
        {
            lock (_lock)
            {
                if (_minTransit == long.MaxValue || _samples.Count == 0) return 0;
                var now = NowUs;
                long sum = 0;
                var n = 0;
                foreach (var s in _samples)
                {
                    if (now - s.At > 500_000) continue;
                    sum += s.Transit - _minTransit;
                    n++;
                }
                return n == 0 ? 0 : (int)(sum / n / 1000);
            }
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _samples.Clear();
            _minTransit = long.MaxValue;
            _delayUs = _minDelayUs;
        }
    }

    /// <summary>Record a packet arrival. Returns its playout time (local µs).</summary>
    public long Observe(ulong phoneUs)
    {
        var now = NowUs;
        var transit = now - (long)phoneUs;
        lock (_lock)
        {
            // Phone restarted its clock or a huge jump: start over.
            if (_minTransit != long.MaxValue && Math.Abs(transit - _minTransit) > 5_000_000)
            {
                _samples.Clear();
                _minTransit = long.MaxValue;
            }

            _samples.Enqueue((now, transit));
            if (transit < _minTransit) _minTransit = transit;
            while (_samples.Count > 0 && now - _samples.Peek().At > WindowUs) _samples.Dequeue();

            if (now - _lastRecompute > 250_000)
            {
                _lastRecompute = now;
                Recompute();
            }
            return (long)phoneUs + _minTransit + _delayUs;
        }
    }

    public long PlayoutTime(ulong phoneUs)
    {
        lock (_lock)
        {
            return _minTransit == long.MaxValue ? NowUs : (long)phoneUs + _minTransit + _delayUs;
        }
    }

    private void Recompute()
    {
        if (_samples.Count < 10) return;
        var min = long.MaxValue;
        foreach (var s in _samples) min = Math.Min(min, s.Transit);
        _minTransit = min; // lets the minimum follow slow clock drift upward

        // 95th percentile of the extra delay over the last 3 s.
        var now = NowUs;
        var recent = _samples.Where(s => now - s.At < 3_000_000).Select(s => s.Transit - min).ToArray();
        if (recent.Length < 10) return;
        Array.Sort(recent);
        var p95 = recent[(int)(recent.Length * 0.95)];
        var target = Math.Clamp(p95 + 15_000, _minDelayUs, _maxDelayUs);

        // Grow quickly (avoid stutter), shrink slowly (avoid oscillation).
        _delayUs = target > _delayUs ? target : _delayUs - Math.Min(5_000, _delayUs - target);
    }
}
