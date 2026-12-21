// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Diagnostics;
using LibreHaptics.Common.ABI;
using LibreHaptics.Loom.Lite;
using LibreHaptics.Player.Core.Abstractions;

namespace LibreHaptics.Player.Core.Runtime;

/// <summary>
/// Cross-platform Audio-to-Haptics v3 runtime runner binding an <see cref="IAudioLoopbackCapturer"/>
/// to <see cref="AudioToHapticsProcessor"/> and <see cref="LoomLiteEngine"/>.
/// Normalizes mono/multichannel PCM16 and sample rates outside 16–96 kHz, handles WASAPI silence
/// windows so meters decay smoothly, and exposes atomic per-window telemetry counters.
/// </summary>
public sealed class DesktopAudioToHapticsRunner : IDisposable
{
    private const int MaxChunkStereoFrames = 512;
    private const int SilenceWindowMs = 100;
    private const int SilencePollPeriodMs = 50;
    private const int SilenceChunkStereoFrames = AudioToHapticsProcessor.HopFrames;

    private readonly LoomLiteEngine _engine;
    private readonly IAudioLoopbackCapturer _capturer;
    private readonly bool _ownsCapturer;
    private readonly object _lifecycleLock = new();
    private readonly object _dspLock = new();

    private readonly LH_EventPacket[] _packetScratch = new LH_EventPacket[32];
    private short[] _stereoScratch = new short[MaxChunkStereoFrames * 2];
    private readonly short[] _silenceZeroBuffer = new short[SilenceChunkStereoFrames * 2];

    private AudioToHapticsProcessor? _processor;
    private AudioToHapticsSettings _settings;
    private Timer? _silenceTimer;

    private volatile bool _isCapturing;
    private volatile bool _hasPendingError;
    private bool _disposed;

    private int _emittedTotalWindow;
    private int _emittedFrontWindow;
    private int _emittedBackWindow;
    private long _lastExternalTelemetryMs = -1_000_000L;
    private long _lastAudioCallbackTicks;

    // Cached snapshot read by RuntimeLoop without stalling audio processing
    private volatile bool _snapAutoPaused;
    private float _snapPeak;
    private float _snapFront;
    private float _snapBack;
    private float _snapSub;
    private float _snapBass;
    private float _snapMid;
    private float _snapHi;
    private float _snapGain = 1.0f;
    private float _snapRmsL;
    private float _snapRmsR;

    public bool IsCapturing => _isCapturing && _capturer.IsCapturing;
    public string? ActiveDeviceId { get; private set; }
    public string? LastError { get; private set; }

    public event Action<string>? Faulted;

    public DesktopAudioToHapticsRunner(
        LoomLiteEngine engine,
        IAudioLoopbackCapturer capturer,
        bool ownsCapturer = false)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _capturer = capturer ?? throw new ArgumentNullException(nameof(capturer));
        _ownsCapturer = ownsCapturer;
        _capturer.CaptureFaulted += OnCapturerFaulted;
    }

    public IReadOnlyList<AudioCaptureDeviceInfo> EnumerateDevices()
    {
        if (_disposed)
            return Array.Empty<AudioCaptureDeviceInfo>();

        try
        {
            return _capturer.EnumerateDevices();
        }
        catch
        {
            return Array.Empty<AudioCaptureDeviceInfo>();
        }
    }

    public bool Start(string? deviceId, in AudioToHapticsSettings initialSettings, out string? errorMessage)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        Stop();

        lock (_dspLock)
        {
            _settings = initialSettings;
            _processor = null;
            ResetCachedSnapshotLocked();
        }

        Interlocked.Exchange(ref _emittedTotalWindow, 0);
        Interlocked.Exchange(ref _emittedFrontWindow, 0);
        Interlocked.Exchange(ref _emittedBackWindow, 0);
        Volatile.Write(ref _lastAudioCallbackTicks, Stopwatch.GetTimestamp());
        _hasPendingError = false;
        LastError = null;
        ActiveDeviceId = deviceId ?? string.Empty;

        lock (_lifecycleLock)
        {
            if (!_capturer.Start(deviceId, OnAudioFrameReceived, out errorMessage))
            {
                _isCapturing = false;
                LastError = errorMessage;
                return false;
            }

            _isCapturing = true;
            _silenceTimer = new Timer(OnSilenceTimerTick, null, SilencePollPeriodMs, SilencePollPeriodMs);
        }

        return true;
    }

    public void Stop()
    {
        Timer? timer;
        lock (_lifecycleLock)
        {
            _isCapturing = false;
            timer = _silenceTimer;
            _silenceTimer = null;
        }

        if (timer != null)
        {
            try { timer.Dispose(); } catch { }
        }

        // Stop capturer outside _dspLock so an in-flight audio callback cannot deadlock
        try { _capturer.Stop(); } catch { }

        lock (_dspLock)
        {
            _processor?.Reset();
            ResetCachedSnapshotLocked();
        }

        Interlocked.Exchange(ref _emittedTotalWindow, 0);
        Interlocked.Exchange(ref _emittedFrontWindow, 0);
        Interlocked.Exchange(ref _emittedBackWindow, 0);
    }

    public void UpdateSettings(in AudioToHapticsSettings settings)
    {
        lock (_dspLock)
        {
            _settings = settings;
            _processor?.UpdateSettings(in settings);
            RefreshCachedSnapshotLocked();
        }
    }

    public void NotifyExternalTelemetry(long nowTickMs)
    {
        Interlocked.Exchange(ref _lastExternalTelemetryMs, nowTickMs);
        lock (_dspLock)
        {
            _processor?.NotifyExternalTelemetry(nowTickMs);
        }
    }

    public (int Total, int Front, int Back) ConsumeTelemetryCounters()
    {
        int total = Interlocked.Exchange(ref _emittedTotalWindow, 0);
        int front = Interlocked.Exchange(ref _emittedFrontWindow, 0);
        int back = Interlocked.Exchange(ref _emittedBackWindow, 0);
        return (total, front, back);
    }

    public RuntimeAthSnapshot GetSnapshot()
    {
        if (!_isCapturing)
            return new RuntimeAthSnapshot(false, false, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 1.0f, 0f, 0f);

        return new RuntimeAthSnapshot(
            IsCapturing: true,
            IsAutoPausedByMod: _snapAutoPaused,
            PeakLevel: Volatile.Read(ref _snapPeak),
            FrontLevel: Volatile.Read(ref _snapFront),
            BackLevel: Volatile.Read(ref _snapBack),
            SubLevel: Volatile.Read(ref _snapSub),
            BassLevel: Volatile.Read(ref _snapBass),
            MidLevel: Volatile.Read(ref _snapMid),
            HiLevel: Volatile.Read(ref _snapHi),
            EffectiveGain: Volatile.Read(ref _snapGain),
            LastRmsLeft: Volatile.Read(ref _snapRmsL),
            LastRmsRight: Volatile.Read(ref _snapRmsR));
    }

    private void OnAudioFrameReceived(ReadOnlySpan<short> pcmInterleaved, int sampleRateHz, int channels)
    {
        if (!_isCapturing || _disposed || pcmInterleaved.IsEmpty || sampleRateHz <= 0 || channels <= 0)
            return;

        Volatile.Write(ref _lastAudioCallbackTicks, Stopwatch.GetTimestamp());
        ProcessInputFrames(pcmInterleaved, sampleRateHz, channels, Environment.TickCount64);
    }

    internal void PumpSilenceFramesForTest(long nowTickMs)
    {
        if (!_isCapturing || _disposed)
            return;

        lock (_dspLock)
        {
            if (_processor == null)
                return;

            int count = _processor.ProcessPcm16Stereo(_silenceZeroBuffer, nowTickMs, _packetScratch);
            EmitPackets(count);
            RefreshCachedSnapshotLocked();
        }
    }

    private void OnSilenceTimerTick(object? state)
    {
        if (!_isCapturing || _disposed)
            return;

        long lastTicks = Volatile.Read(ref _lastAudioCallbackTicks);
        double silenceElapsedMs = (Stopwatch.GetTimestamp() - lastTicks) * 1000.0 / Stopwatch.Frequency;
        if (silenceElapsedMs < SilenceWindowMs)
            return;

        if (!Monitor.TryEnter(_dspLock))
            return;

        try
        {
            if (!_isCapturing || _processor == null)
                return;

            int count = _processor.ProcessPcm16Stereo(_silenceZeroBuffer, Environment.TickCount64, _packetScratch);
            EmitPackets(count);
            RefreshCachedSnapshotLocked();
        }
        finally
        {
            Monitor.Exit(_dspLock);
        }
    }

    private void ProcessInputFrames(
        ReadOnlySpan<short> pcmInterleaved,
        int sampleRateHz,
        int channels,
        long nowTickMs)
    {
        ComputeEffectiveSampleRate(sampleRateHz, out int effectiveRate, out int decimation, out int repeatFactor);

        int inputFrames = pcmInterleaved.Length / channels;
        if (inputFrames <= 0)
            return;

        int outputStereoFrames = decimation > 1
            ? inputFrames / decimation
            : inputFrames * repeatFactor;
        if (outputStereoFrames <= 0)
            return;

        lock (_dspLock)
        {
            if (!_isCapturing)
                return;

            if (_processor == null || _processor.SampleRate != effectiveRate)
            {
                _processor = new AudioToHapticsProcessor(effectiveRate);
                _processor.UpdateSettings(in _settings);
                long lastExt = Interlocked.Read(ref _lastExternalTelemetryMs);
                if (lastExt > 0)
                    _processor.NotifyExternalTelemetry(lastExt);
            }

            int requiredShorts = outputStereoFrames * 2;
            if (_stereoScratch.Length < requiredShorts)
                _stereoScratch = new short[requiredShorts];

            NormalizeToStereo(_stereoScratch.AsSpan(0, requiredShorts), pcmInterleaved, inputFrames, channels, decimation, repeatFactor);

            int processedFrames = 0;
            while (processedFrames < outputStereoFrames)
            {
                int chunkFrames = Math.Min(MaxChunkStereoFrames, outputStereoFrames - processedFrames);
                var slice = _stereoScratch.AsSpan(processedFrames * 2, chunkFrames * 2);
                long chunkTickMs = nowTickMs + (processedFrames * 1000L / effectiveRate);
                int emitted = _processor.ProcessPcm16Stereo(slice, chunkTickMs, _packetScratch);
                EmitPackets(emitted);
                processedFrames += chunkFrames;
            }

            RefreshCachedSnapshotLocked();
        }
    }

    private void EmitPackets(int count)
    {
        int delayMs = _processor?.CurrentOutputDelayMs ?? Math.Clamp(_settings.OutputDelayMs, 0, AudioToHapticsProcessor.MaxOutputDelayMs);
        for (int i = 0; i < count; i++)
        {
            ref readonly LH_EventPacket pkt = ref _packetScratch[i];
            _engine.EnqueuePacket(in pkt, startDelayMs: delayMs, sourceKey: AudioToHapticsProcessor.AudioSourceKey);
            Interlocked.Increment(ref _emittedTotalWindow);
            if (pkt.entry_pos_z >= 0f)
                Interlocked.Increment(ref _emittedFrontWindow);
            else
                Interlocked.Increment(ref _emittedBackWindow);
        }
    }

    private static void ComputeEffectiveSampleRate(
        int inputRateHz,
        out int effectiveRateHz,
        out int decimation,
        out int repeatFactor)
    {
        decimation = 1;
        repeatFactor = 1;

        if (inputRateHz > 96000)
        {
            // Box-decimate 192 kHz -> 48 kHz and 176.4 kHz -> 44.1 kHz
            while ((inputRateHz / decimation) > 96000 ||
                   (inputRateHz >= 160000 && (inputRateHz / (decimation * 2)) >= 44100))
            {
                decimation *= 2;
            }

            effectiveRateHz = Math.Clamp(inputRateHz / decimation, 16000, 96000);
            return;
        }

        if (inputRateHz < 16000)
        {
            repeatFactor = Math.Max(1, (int)Math.Ceiling(16000.0 / Math.Max(1, inputRateHz)));
            effectiveRateHz = Math.Clamp(inputRateHz * repeatFactor, 16000, 96000);
            return;
        }

        effectiveRateHz = inputRateHz;
    }

    private static void NormalizeToStereo(
        Span<short> dstStereo,
        ReadOnlySpan<short> src,
        int inputFrames,
        int channels,
        int decimation,
        int repeatFactor)
    {
        if (decimation > 1)
        {
            int outFrames = inputFrames / decimation;
            int outIdx = 0;
            for (int f = 0; f < outFrames; f++)
            {
                int sumL = 0;
                int sumR = 0;
                int baseFrame = f * decimation;
                for (int k = 0; k < decimation; k++)
                {
                    ReadFrameAsStereo(src, (baseFrame + k) * channels, channels, out short l, out short r);
                    sumL += l;
                    sumR += r;
                }
                dstStereo[outIdx++] = (short)(sumL / decimation);
                dstStereo[outIdx++] = (short)(sumR / decimation);
            }
            return;
        }

        if (repeatFactor > 1)
        {
            int outIdx = 0;
            for (int f = 0; f < inputFrames; f++)
            {
                ReadFrameAsStereo(src, f * channels, channels, out short l, out short r);
                for (int k = 0; k < repeatFactor; k++)
                {
                    dstStereo[outIdx++] = l;
                    dstStereo[outIdx++] = r;
                }
            }
            return;
        }

        if (channels == 2)
        {
            src[..(inputFrames * 2)].CopyTo(dstStereo);
            return;
        }

        int idx = 0;
        for (int f = 0; f < inputFrames; f++)
        {
            ReadFrameAsStereo(src, f * channels, channels, out short l, out short r);
            dstStereo[idx++] = l;
            dstStereo[idx++] = r;
        }
    }

    private static void ReadFrameAsStereo(ReadOnlySpan<short> src, int offset, int channels, out short left, out short right)
    {
        if (channels == 1)
        {
            short m = src[offset];
            left = m;
            right = m;
            return;
        }

        if (channels == 2)
        {
            left = src[offset];
            right = src[offset + 1];
            return;
        }

        // Multichannel fold-down (5.1 / 7.1: FL=0, FR=1, FC=2, LFE=3, SL=4, SR=5, RL=6, RR=7)
        float l = src[offset];
        float r = src[offset + 1];
        if (channels >= 3)
        {
            float center = src[offset + 2] * 0.707f;
            l += center;
            r += center;
        }
        if (channels >= 4)
        {
            float lfe = src[offset + 3] * 0.5f;
            l += lfe;
            r += lfe;
        }
        if (channels >= 6)
        {
            l += src[offset + 4] * 0.5f;
            r += src[offset + 5] * 0.5f;
        }
        else if (channels == 5)
        {
            float surround = src[offset + 4] * 0.5f;
            l += surround;
            r += surround;
        }
        if (channels >= 8)
        {
            l += src[offset + 6] * 0.35f;
            r += src[offset + 7] * 0.35f;
        }

        left = (short)Math.Clamp((int)MathF.Round(l), short.MinValue, short.MaxValue);
        right = (short)Math.Clamp((int)MathF.Round(r), short.MinValue, short.MaxValue);
    }

    private void RefreshCachedSnapshotLocked()
    {
        if (_processor == null)
        {
            ResetCachedSnapshotLocked();
            return;
        }

        _snapAutoPaused = _processor.IsAutoPausedByMod;
        Volatile.Write(ref _snapPeak, _processor.CurrentPeakLevel);
        Volatile.Write(ref _snapFront, _processor.CurrentFrontLevel);
        Volatile.Write(ref _snapBack, _processor.CurrentBackLevel);
        Volatile.Write(ref _snapSub, _processor.CurrentSubLevel);
        Volatile.Write(ref _snapBass, _processor.CurrentBassLevel);
        Volatile.Write(ref _snapMid, _processor.CurrentMidLevel);
        Volatile.Write(ref _snapHi, _processor.CurrentHiLevel);
        Volatile.Write(ref _snapGain, _processor.CurrentEffectiveGain);
        Volatile.Write(ref _snapRmsL, _processor.LastRmsLeft);
        Volatile.Write(ref _snapRmsR, _processor.LastRmsRight);
    }

    private void ResetCachedSnapshotLocked()
    {
        _snapAutoPaused = false;
        Volatile.Write(ref _snapPeak, 0f);
        Volatile.Write(ref _snapFront, 0f);
        Volatile.Write(ref _snapBack, 0f);
        Volatile.Write(ref _snapSub, 0f);
        Volatile.Write(ref _snapBass, 0f);
        Volatile.Write(ref _snapMid, 0f);
        Volatile.Write(ref _snapHi, 0f);
        Volatile.Write(ref _snapGain, 1.0f);
        Volatile.Write(ref _snapRmsL, 0f);
        Volatile.Write(ref _snapRmsR, 0f);
    }

    private void OnCapturerFaulted(string message)
    {
        if (_hasPendingError)
            return;
        _hasPendingError = true;
        LastError = message;
        Stop();
        Faulted?.Invoke(message);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _capturer.CaptureFaulted -= OnCapturerFaulted;
        Stop();

        if (_ownsCapturer)
            _capturer.Dispose();
    }
}
