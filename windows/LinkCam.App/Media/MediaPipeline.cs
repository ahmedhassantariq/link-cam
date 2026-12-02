using System.Collections.Concurrent;
using LinkCam.Core;

namespace LinkCam.Media;

/// <summary>
/// Receives encoded video + PCM audio from the phone, decodes video, and releases both at their
/// scheduled playout time (jitter buffer + A/V sync) to the virtual camera, preview and audio output.
/// </summary>
public sealed class MediaPipeline : IDisposable
{
    private sealed record VideoPacket(ulong TimestampUs, bool Keyframe, byte[] Data);
    private sealed record AudioChunk(long DueUs, byte[] Pcm);

    public SyncClock Clock { get; } = new();

    /// <summary>Raised on the playout thread for each frame shown. Handlers must not keep the frame.</summary>
    public event Action<VideoFrame, bool>? FramePresented;
    /// <summary>Ask the phone for a keyframe (decoder lost sync or fell behind).</summary>
    public event Action? KeyframeNeeded;
    public event Action<string>? Error;

    /// <summary>Positive delays audio, negative delays video (ms).</summary>
    public int AvOffsetMs { get; set; }
    public bool Paused { get; set; }

    // Stats
    public int PresentedFps { get; private set; }
    public int LateFrames { get; private set; }
    public int DroppedPackets { get; private set; }
    public int DecodeErrors { get; private set; }
    public int WatchdogResets { get; private set; }
    public int AudioBufferedMs => _audio?.BufferedMs ?? 0;

    private readonly VirtualCameraSink _sink;
    private readonly BlockingCollection<VideoPacket> _decodeQueue = new(boundedCapacity: 90);
    private readonly List<VideoFrame> _videoOut = new();
    private readonly Queue<AudioChunk> _audioOut = new();
    private readonly object _outLock = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _decodeThread;
    private readonly Thread _playoutThread;
    private WaveOutPlayer? _audio;
    private volatile bool _needKeyframe = true;
    private volatile bool _flushDecoder;
    private volatile bool _clearRequested;
    private VideoFrame? _lastFrame;
    private long _lastWriteUs;
    private int _presentedThisSecond;
    private long _fpsWindowStart;
    private long _lastPacketUs;
    private long _lastDecodedUs;
    private long _lastWatchdogUs;

    public MediaPipeline(VirtualCameraSink sink)
    {
        _sink = sink;
        Native.timeBeginPeriod(1); // 1 ms scheduling granularity for the playout thread
        _decodeThread = new Thread(DecodeLoop) { IsBackground = true, Name = "LinkCam decode", Priority = ThreadPriority.AboveNormal };
        _playoutThread = new Thread(PlayoutLoop) { IsBackground = true, Name = "LinkCam playout", Priority = ThreadPriority.Highest };
        _decodeThread.Start();
        _playoutThread.Start();
    }

    /// <summary>Swap the audio output device (null = no audio).</summary>
    public void SetAudioOutput(WaveOutPlayer? player)
    {
        var old = Interlocked.Exchange(ref _audio, player);
        old?.Dispose();
    }

    /// <summary>Call when a new connection starts: timestamps restart.</summary>
    public void Reset()
    {
        Clock.Reset();
        while (_decodeQueue.TryTake(out _)) { }
        lock (_outLock)
        {
            foreach (var f in _videoOut) FramePool.Return(f.Data);
            _videoOut.Clear();
            _audioOut.Clear();
        }
        _audio?.Clear();
        _needKeyframe = true;
        _flushDecoder = true;
        LateFrames = 0;
        DroppedPackets = 0;
        DecodeErrors = 0;
        WatchdogResets = 0;
        _lastDecodedUs = Clock.NowUs;
    }

    public void OnVideo(ulong timestampUs, bool keyframe, byte[] annexB)
    {
        Clock.Observe(timestampUs);
        _lastPacketUs = Clock.NowUs;
        if (!_decodeQueue.TryAdd(new VideoPacket(timestampUs, keyframe, annexB)))
        {
            // Decoder can't keep up: throw away the backlog and restart from the next keyframe.
            while (_decodeQueue.TryTake(out _)) { }
            DroppedPackets++;
            _needKeyframe = true;
            Log.Write("Decoder fell behind: dropped queued video, requesting keyframe");
            KeyframeNeeded?.Invoke();
        }
    }

    public void OnAudio(ulong timestampUs, byte[] pcm)
    {
        var due = Clock.Observe(timestampUs) + Math.Max(0, AvOffsetMs) * 1000L - WaveOutPlayer.DeviceLatencyMs * 1000L;
        lock (_outLock)
        {
            _audioOut.Enqueue(new AudioChunk(due, pcm));
            while (_audioOut.Count > 200) _audioOut.Dequeue();
        }
    }

    private void DecodeLoop()
    {
        H264Decoder? decoder = null;
        try
        {
            decoder = new H264Decoder();
            foreach (var packet in _decodeQueue.GetConsumingEnumerable(_cts.Token))
            {
                if (_flushDecoder)
                {
                    _flushDecoder = false;
                    decoder.Flush();
                }
                if (_needKeyframe && !packet.Keyframe) continue;
                _needKeyframe = false;

                var hr = decoder.Decode(packet.Data, packet.TimestampUs);
                if (hr < 0)
                {
                    DecodeErrors++;
                    Log.Write($"H.264 decode error 0x{hr:X8} ({packet.Data.Length} bytes, key={packet.Keyframe}); requesting keyframe");
                    _needKeyframe = true;
                    _flushDecoder = true;
                    KeyframeNeeded?.Invoke();
                    continue;
                }

                while (decoder.Receive() is { } frame)
                {
                    _lastDecodedUs = Clock.NowUs;
                    var ts = frame.TimestampUs != 0 ? frame.TimestampUs : packet.TimestampUs;
                    frame.DueUs = Clock.PlayoutTime(ts) + Math.Max(0, -AvOffsetMs) * 1000L;
                    lock (_outLock)
                    {
                        _videoOut.Add(frame);
                        if (_videoOut.Count > 30)
                        {
                            FramePool.Return(_videoOut[0].Data);
                            _videoOut.RemoveAt(0);
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            Error?.Invoke(e.Message);
        }
        finally
        {
            decoder?.Dispose();
        }
    }

    private void PlayoutLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            if (_clearRequested)
            {
                _clearRequested = false;
                if (_lastFrame != null) FramePool.Return(_lastFrame.Data);
                _lastFrame = null;
            }

            var now = Clock.NowUs;
            VideoFrame? show = null;
            var audioBatch = new List<byte[]>();

            lock (_outLock)
            {
                // Newest frame that is due; older due frames are skipped (we're late).
                while (_videoOut.Count > 0 && _videoOut[0].DueUs <= now)
                {
                    if (show != null)
                    {
                        FramePool.Return(show.Data);
                        LateFrames++;
                    }
                    show = _videoOut[0];
                    _videoOut.RemoveAt(0);
                }
                while (_audioOut.Count > 0 && _audioOut.Peek().DueUs <= now)
                    audioBatch.Add(_audioOut.Dequeue().Pcm);
            }

            var player = _audio;
            if (player != null)
            {
                foreach (var pcm in audioBatch) player.Enqueue(pcm);
            }

            if (show != null)
            {
                Present(show, now);
                if (_lastFrame != null) FramePool.Return(_lastFrame.Data);
                _lastFrame = show; // kept for the "paused" image
            }
            else if (_lastFrame != null && now - _lastWriteUs > 500_000)
            {
                // No new frames (phone paused by iOS, or stalled): keep the camera alive with the last image, dimmed when paused.
                Present(_lastFrame, now, countFps: false);
            }

            // Watchdog: video keeps arriving but nothing decodes for 1 s -> reset decoder and ask for a keyframe.
            if (_lastPacketUs != 0 && now - _lastPacketUs < 500_000 && now - _lastDecodedUs > 1_000_000
                && now - _lastWatchdogUs > 1_500_000)
            {
                _lastWatchdogUs = now;
                WatchdogResets++;
                _flushDecoder = true;
                _needKeyframe = true;
                Log.Write("Watchdog: packets arriving but no decoded frames for 1 s; resetting decoder");
                KeyframeNeeded?.Invoke();
            }

            if (now - _fpsWindowStart >= 1_000_000)
            {
                PresentedFps = _presentedThisSecond;
                _presentedThisSecond = 0;
                _fpsWindowStart = now;
            }

            Thread.Sleep(2);
        }
    }

    private void Present(VideoFrame frame, long now, bool countFps = true)
    {
        try
        {
            _sink.WriteFrame(frame.Data, frame.Width, frame.Height, (long)frame.TimestampUs * 10, Paused);
            FramePresented?.Invoke(frame, Paused);
        }
        catch (Exception e)
        {
            Error?.Invoke(e.Message);
        }
        _lastWriteUs = now;
        if (countFps) _presentedThisSecond++;
    }

    /// <summary>Forget the last image (phone disconnected) so the camera falls back to its placeholder.</summary>
    public void ClearLastFrame()
    {
        // Picked up by the playout thread; it owns _lastFrame, so just stop refreshing it.
        Paused = false;
        _clearRequested = true;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _decodeQueue.CompleteAdding();
        _decodeThread.Join(1000);
        _playoutThread.Join(1000);
        SetAudioOutput(null);
        Native.timeEndPeriod(1);
    }
}
