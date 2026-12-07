using LibreHaptics.Common.ABI;
using LibreHaptics.HAL;
using LibreHaptics.Loom.Lite;
using LibreHaptics.Player.Core;
using LibreHaptics.Player.Core.Abstractions;
using LibreHaptics.Player.Core.Runtime;

namespace LibreHaptics.Player.Tests;

public sealed class DesktopAudioToHapticsRunnerTests
{
    [Fact]
    public void AudioCaptureDeviceInfo_ToString_ReturnsDisplayName()
    {
        var dev = new AudioCaptureDeviceInfo("sink.monitor", "Built-in Audio Stereo", IsDefault: true);
        Assert.Equal("Built-in Audio Stereo", dev.ToString());
    }

    [Fact]
    public void Runner_HandlesMonoUpmix_51Downmix_192And176kHzDecimation_And_RateSwitches()
    {
        using var engine = new LoomLiteEngine();
        using var mock = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40());
        mock.Initialize();
        engine.RegisterBridge(mock);

        var capturer = new FakeAudioLoopbackCapturer();
        using var runner = new DesktopAudioToHapticsRunner(engine, capturer, ownsCapturer: true);

        var settings = new AudioToHapticsSettings(
            Enabled: true,
            Mode: AudioToHapticsMode.BeatPunch360,
            Sensitivity: 0.90f,
            BassGain: 1.50f,
            AllowImpactEms: false,
            AutoPauseOnMod: true);

        Assert.True(runner.Start(null, in settings, out string? error));
        Assert.Null(error);
        Assert.True(runner.IsCapturing);

        // 1. 192 kHz 5.1 (6-channel) loud pulse -> decimated cleanly without ArgumentOutOfRangeException
        short[] frames192Ch6 = CreatePulseFrames(sampleCountPerChannel: 2048, channels: 6, amplitude: 22000);
        capturer.PushFrame(frames192Ch6, 192000, 6);

        // 2. Dynamic switch to 176.4 kHz 7.1 (8-channel)
        short[] frames176Ch8 = CreatePulseFrames(sampleCountPerChannel: 2048, channels: 8, amplitude: 20000);
        capturer.PushFrame(frames176Ch8, 176400, 8);

        // 3. Dynamic switch to 48 kHz Mono (1-channel)
        short[] frames48Mono = CreatePulseFrames(sampleCountPerChannel: 1024, channels: 1, amplitude: 20000);
        capturer.PushFrame(frames48Mono, 48000, 1);

        var snap = runner.GetSnapshot();
        Assert.True(snap.IsCapturing);
        Assert.True(snap.PeakLevel > 0.05f, $"Expected non-zero peak meter across rate switches, got {snap.PeakLevel}");

        var counters = runner.ConsumeTelemetryCounters();
        Assert.True(counters.Total > 0, "Expected emitted packets across rate switches");
        Assert.Equal(counters.Total, counters.Front + counters.Back);

        // Counters must reset atomically after read
        var emptyAfterRead = runner.ConsumeTelemetryCounters();
        Assert.Equal(0, emptyAfterRead.Total);
    }

    [Fact]
    public void Runner_SilencePump_DecaysMeters_And_AutoPauseIgnoresSelfPackets()
    {
        using var engine = new LoomLiteEngine();
        var capturer = new FakeAudioLoopbackCapturer();
        using var runner = new DesktopAudioToHapticsRunner(engine, capturer, ownsCapturer: true);

        var settings = new AudioToHapticsSettings(
            Enabled: true,
            Mode: AudioToHapticsMode.BeatPunch360,
            Sensitivity: 0.90f,
            BassGain: 1.50f,
            AllowImpactEms: false,
            AutoPauseOnMod: true);

        Assert.True(runner.Start("sink.monitor", in settings, out _));

        // Pump active audio first
        short[] loudStereo = CreatePulseFrames(sampleCountPerChannel: 1024, channels: 2, amplitude: 26000);
        capturer.PushFrame(loudStereo, 48000, 2);
        _ = runner.ConsumeTelemetryCounters();

        float peakBeforeSilence = runner.GetSnapshot().PeakLevel;
        Assert.True(peakBeforeSilence > 0.1f);

        // Pump silence frames (simulating WASAPI silence gap timer)
        long t = Environment.TickCount64 + 200;
        for (int i = 0; i < 40; i++)
        {
            runner.PumpSilenceFramesForTest(t + i * 20);
        }

        float peakAfterSilence = runner.GetSnapshot().PeakLevel;
        Assert.True(peakAfterSilence < peakBeforeSilence * 0.25f,
            $"Expected peak meter decay in silence ({peakBeforeSilence} -> {peakAfterSilence})");

        // Self ATH packets on Engine.PacketEnqueued must NOT pause ATH, whereas external game packet MUST pause
        int externalNotifications = 0;
        engine.PacketEnqueued += sourceKey =>
        {
            if (!string.Equals(sourceKey, AudioToHapticsProcessor.AudioSourceKey, StringComparison.Ordinal))
            {
                Interlocked.Increment(ref externalNotifications);
                runner.NotifyExternalTelemetry(Environment.TickCount64);
            }
        };

        var gamePacket = LH_EventPacket.CreateKinetic(new System.Numerics.Vector3(0f, 0f, 1f), 0.8f, 0.8f, 120f, 120f, 0.3f);
        engine.EnqueuePacket(in gamePacket, sourceKey: "UDP:19800");
        Assert.Equal(1, externalNotifications);

        _ = runner.ConsumeTelemetryCounters();
        capturer.PushFrame(loudStereo, 48000, 2);
        var pausedCounters = runner.ConsumeTelemetryCounters();
        Assert.Equal(0, pausedCounters.Total);
        Assert.True(runner.GetSnapshot().IsAutoPausedByMod);
    }

    [Fact]
    public void Runner_SelectedAudioDeviceId_PersistsInPlayerConfigStore()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"lh_ath_cfg_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var caps = PlatformCapabilities.CreateDesktop(isWindows: false, dir);
            var cfg = PlayerConfigStore.CreateDefault(caps, dir);
            cfg.SelectedAudioDeviceId = "alsa_output.pci.analog-stereo.monitor";
            PlayerConfigStore.Save(dir, cfg);

            var reloaded = PlayerConfigStore.Load(dir, caps, dir);
            Assert.Equal("alsa_output.pci.analog-stereo.monitor", reloaded.SelectedAudioDeviceId);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static short[] CreatePulseFrames(int sampleCountPerChannel, int channels, short amplitude)
    {
        short[] data = new short[sampleCountPerChannel * channels];
        for (int i = 0; i < sampleCountPerChannel; i++)
        {
            double angle = 2.0 * Math.PI * 80.0 * i / 48000.0;
            short sample = (short)(Math.Sin(angle) * amplitude);
            for (int c = 0; c < channels; c++)
            {
                data[i * channels + c] = sample;
            }
        }
        return data;
    }

    private sealed class FakeAudioLoopbackCapturer : IAudioLoopbackCapturer
    {
        private Pcm16AudioFrameHandler? _handler;

        public bool IsCapturing { get; private set; }
        public int SampleRateHz { get; private set; } = 48000;
        public int Channels { get; private set; } = 2;

#pragma warning disable CS0067
        public event Action<string>? CaptureFaulted;
#pragma warning restore CS0067

        public IReadOnlyList<AudioCaptureDeviceInfo> EnumerateDevices() =>
            [new(string.Empty, "System Default", true)];

        public bool Start(string? deviceId, Pcm16AudioFrameHandler onFrame, out string? errorMessage)
        {
            errorMessage = null;
            _handler = onFrame;
            IsCapturing = true;
            return true;
        }

        public void PushFrame(ReadOnlySpan<short> pcm, int sampleRate, int channels)
        {
            SampleRateHz = sampleRate;
            Channels = channels;
            _handler?.Invoke(pcm, sampleRate, channels);
        }

        public void Stop()
        {
            IsCapturing = false;
            _handler = null;
        }

        public void Dispose() => Stop();
    }
}
