// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using LibreHaptics.Player.Core.Abstractions;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace LibreHaptics.HAL.Windows.Audio;

/// <summary>
/// Windows WASAPI shared-mode render loopback capturer using <see cref="WasapiLoopbackCapture"/>.
/// Supports IEEE Float 32-bit and PCM 16/24/32-bit endpoint formats with explicit COM disposal.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WasapiAudioLoopbackCapturer : IAudioLoopbackCapturer
{
    private readonly object _lock = new();
    private WasapiLoopbackCapture? _capture;
    private Pcm16AudioFrameHandler? _onFrame;
    private short[] _pcmScratch = new short[4096];
    private volatile bool _isCapturing;
    private volatile bool _stopping;
    private bool _disposed;

    public bool IsCapturing => _isCapturing;
    public int SampleRateHz { get; private set; } = 48000;
    public int Channels { get; private set; } = 2;

    public event Action<string>? CaptureFaulted;

    public IReadOnlyList<AudioCaptureDeviceInfo> EnumerateDevices()
    {
        var result = new List<AudioCaptureDeviceInfo>
        {
            new(string.Empty, "System Default", true)
        };

        if (!OperatingSystem.IsWindows())
            return result;

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string? defaultId = null;
            try
            {
                using MMDevice defaultDev = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                defaultId = defaultDev.ID;
            }
            catch
            {
            }

            MMDeviceCollection endpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            foreach (MMDevice endpoint in endpoints)
            {
                using (endpoint)
                {
                    try
                    {
                        bool isDefault = string.Equals(endpoint.ID, defaultId, StringComparison.OrdinalIgnoreCase);
                        result.Add(new AudioCaptureDeviceInfo(endpoint.ID, endpoint.FriendlyName, isDefault));
                    }
                    catch
                    {
                    }
                }
            }
        }
        catch
        {
        }

        return result;
    }

    public bool Start(string? deviceId, Pcm16AudioFrameHandler onFrame, out string? errorMessage)
    {
        ArgumentNullException.ThrowIfNull(onFrame);
        ObjectDisposedException.ThrowIf(_disposed, this);

        errorMessage = null;
        if (!OperatingSystem.IsWindows())
        {
            errorMessage = "WASAPI loopback capture is only supported on Windows.";
            return false;
        }

        Stop();

        MMDevice? selectedDevice = null;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            if (!string.IsNullOrWhiteSpace(deviceId))
            {
                selectedDevice = enumerator.GetDevice(deviceId.Trim());
            }
            else
            {
                selectedDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            }

            if (selectedDevice == null)
            {
                errorMessage = "No active Windows audio render device was found.";
                return false;
            }

            var capture = new WasapiLoopbackCapture(selectedDevice);
            WaveFormat fmt = capture.WaveFormat;
            SampleRateHz = fmt.SampleRate;
            Channels = fmt.Channels;

            lock (_lock)
            {
                _onFrame = onFrame;
                _stopping = false;
                _capture = capture;
                capture.DataAvailable += OnWasapiDataAvailable;
                capture.RecordingStopped += OnWasapiRecordingStopped;
                capture.StartRecording();
                _isCapturing = true;
            }

            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"Unable to start WASAPI loopback: {ex.Message}";
            Stop();
            return false;
        }
        finally
        {
            selectedDevice?.Dispose();
        }
    }

    public void Stop()
    {
        WasapiLoopbackCapture? capture;
        lock (_lock)
        {
            _stopping = true;
            _isCapturing = false;
            capture = _capture;
            _capture = null;
            _onFrame = null;
        }

        if (capture != null)
        {
            capture.DataAvailable -= OnWasapiDataAvailable;
            capture.RecordingStopped -= OnWasapiRecordingStopped;
            try { capture.StopRecording(); } catch { }
            try { capture.Dispose(); } catch { }
        }
    }

    private void OnWasapiDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (!_isCapturing || _stopping || e.BytesRecorded <= 0)
            return;

        if (sender is not WasapiLoopbackCapture capture)
            return;

        WaveFormat fmt = capture.WaveFormat;
        int bytesPerSample = Math.Max(1, fmt.BitsPerSample / 8);
        int sampleCount = e.BytesRecorded / bytesPerSample;
        if (sampleCount <= 0)
            return;

        if (_pcmScratch.Length < sampleCount)
            _pcmScratch = new short[sampleCount];

        ReadOnlySpan<byte> src = e.Buffer.AsSpan(0, sampleCount * bytesPerSample);
        bool isFloat = fmt.Encoding == WaveFormatEncoding.IeeeFloat ||
                       (fmt is WaveFormatExtensible ext && ext.SubFormat == NAudio.MediaFoundation.AudioSubtypes.MFAudioFormat_Float);

        if (isFloat && fmt.BitsPerSample == 32)
        {
            ReadOnlySpan<float> floats = MemoryMarshal.Cast<byte, float>(src);
            for (int i = 0; i < sampleCount; i++)
            {
                float v = float.IsFinite(floats[i]) ? Math.Clamp(floats[i], -1f, 1f) : 0f;
                _pcmScratch[i] = (short)MathF.Round(v * 32767f);
            }
        }
        else if (fmt.BitsPerSample == 16)
        {
            MemoryMarshal.Cast<byte, short>(src).CopyTo(_pcmScratch);
        }
        else if (fmt.BitsPerSample == 24)
        {
            for (int i = 0; i < sampleCount; i++)
            {
                int b = i * 3;
                int raw24 = (src[b] << 8) | (src[b + 1] << 16) | (src[b + 2] << 24);
                _pcmScratch[i] = (short)(raw24 >> 16);
            }
        }
        else if (fmt.BitsPerSample == 32)
        {
            ReadOnlySpan<int> ints = MemoryMarshal.Cast<byte, int>(src);
            for (int i = 0; i < sampleCount; i++)
                _pcmScratch[i] = (short)(ints[i] >> 16);
        }
        else
        {
            return;
        }

        _onFrame?.Invoke(_pcmScratch.AsSpan(0, sampleCount), fmt.SampleRate, fmt.Channels);
    }

    private void OnWasapiRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (_stopping)
            return;

        _isCapturing = false;
        string reason = e.Exception != null
            ? $"WASAPI loopback stopped ({e.Exception.Message})."
            : "WASAPI audio endpoint was disconnected or invalidated.";
        CaptureFaulted?.Invoke(reason);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Stop();
    }
}
