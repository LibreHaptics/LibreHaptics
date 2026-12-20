// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

namespace LibreHaptics.Player.Core.Abstractions;

public readonly record struct AudioCaptureDeviceInfo(string Id, string DisplayName, bool IsDefault)
{
    public override string ToString() => DisplayName;
}

/// <summary>
/// Interleaved PCM16 frames handler used by desktop loopback audio capture backends.
/// </summary>
public delegate void Pcm16AudioFrameHandler(ReadOnlySpan<short> pcmInterleaved, int sampleRateHz, int channels);

/// <summary>
/// Platform-specific system audio loopback capturer for Audio-to-Haptics v3.
/// </summary>
public interface IAudioLoopbackCapturer : IDisposable
{
    bool IsCapturing { get; }
    int SampleRateHz { get; }
    int Channels { get; }

    event Action<string>? CaptureFaulted;

    IReadOnlyList<AudioCaptureDeviceInfo> EnumerateDevices();
    bool Start(string? deviceId, Pcm16AudioFrameHandler onFrame, out string? errorMessage);
    void Stop();
}
