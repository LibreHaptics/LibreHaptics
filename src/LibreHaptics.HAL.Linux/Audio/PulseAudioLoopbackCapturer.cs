// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using LibreHaptics.Player.Core.Abstractions;

namespace LibreHaptics.HAL.Linux.Audio;

/// <summary>
/// Linux PipeWire / PulseAudio system loopback capturer backed by <c>libpulse-simple.so.0</c>
/// with automatic CLI fallback (<c>parec</c> / <c>pw-record</c>) and <c>LC_ALL=C pactl</c> device discovery.
/// </summary>
public sealed class PulseAudioLoopbackCapturer : IAudioLoopbackCapturer
{
    private const int PaStreamRecord = 2;
    private const int PaSampleS16Le = 3;
    private const int TargetSampleRate = 48000;
    private const int TargetChannels = 2;
    private const int ReadStereoFrames = 512; // ~10.67 ms per chunk

    private readonly object _lock = new();
    private Thread? _captureThread;
    private Process? _cliProcess;
    private Pcm16AudioFrameHandler? _onFrame;
    private volatile bool _isCapturing;
    private volatile bool _stopping;
    private bool _disposed;

    public bool IsCapturing => _isCapturing;
    public int SampleRateHz => TargetSampleRate;
    public int Channels => TargetChannels;

    public event Action<string>? CaptureFaulted;

    public IReadOnlyList<AudioCaptureDeviceInfo> EnumerateDevices()
    {
        var list = new List<AudioCaptureDeviceInfo>
        {
            new(string.Empty, "System Default", true)
        };

        if (!OperatingSystem.IsLinux())
            return list;

        string? defaultSink = QueryDefaultSinkName();
        string? defaultMonitor = string.IsNullOrWhiteSpace(defaultSink) ? null : $"{defaultSink}.monitor";

        if (!TryEnumerateSourcesJson(list, defaultMonitor))
        {
            TryEnumerateSourcesShort(list, defaultMonitor);
        }

        return list;
    }

    public bool Start(string? deviceId, Pcm16AudioFrameHandler onFrame, out string? errorMessage)
    {
        ArgumentNullException.ThrowIfNull(onFrame);
        ObjectDisposedException.ThrowIf(_disposed, this);

        errorMessage = null;
        if (!OperatingSystem.IsLinux())
        {
            errorMessage = "Linux PulseAudio/PipeWire loopback is only supported on Linux.";
            return false;
        }

        Stop();

        string? resolvedSource = ResolveMonitorSourceName(deviceId);
        _onFrame = onFrame;
        _stopping = false;

        if (TryOpenPulseSimple(resolvedSource, out IntPtr pulseHandle, out string? pulseError))
        {
            lock (_lock)
            {
                _isCapturing = true;
                _captureThread = new Thread(() => PulseSimpleReadLoop(pulseHandle))
                {
                    Name = "LH-ATH-Linux-Pulse",
                    IsBackground = true,
                    Priority = ThreadPriority.AboveNormal
                };
                _captureThread.Start();
            }
            return true;
        }

        if (TryStartCliProcess(resolvedSource, out Process? proc, out string? cliError))
        {
            lock (_lock)
            {
                _cliProcess = proc;
                _isCapturing = true;
                _captureThread = new Thread(() => CliStdoutReadLoop(proc!))
                {
                    Name = "LH-ATH-Linux-Cli",
                    IsBackground = true,
                    Priority = ThreadPriority.AboveNormal
                };
                _captureThread.Start();
            }
            return true;
        }

        errorMessage = pulseError ?? cliError ?? "No PipeWire or PulseAudio monitor loopback backend is available.";
        return false;
    }

    public void Stop()
    {
        Thread? thread;
        Process? cliProc;

        lock (_lock)
        {
            _stopping = true;
            _isCapturing = false;
            thread = _captureThread;
            cliProc = _cliProcess;
            _captureThread = null;
            _cliProcess = null;
        }

        if (cliProc != null)
        {
            try
            {
                if (!cliProc.HasExited)
                    cliProc.Kill(entireProcessTree: true);
            }
            catch
            {
            }
        }

        if (thread != null)
        {
            try { thread.Join(500); } catch { }
        }

        cliProc?.Dispose();
        _onFrame = null;
    }

    private void PulseSimpleReadLoop(IntPtr pulseHandle)
    {
        short[] pcmScratch = new short[ReadStereoFrames * TargetChannels];
        nuint byteCount = (nuint)(pcmScratch.Length * sizeof(short));
        string? faultMsg = null;

        try
        {
            while (!_stopping)
            {
                int res = pa_simple_read(pulseHandle, pcmScratch, byteCount, out int errCode);
                if (res < 0)
                {
                    if (!_stopping)
                        faultMsg = $"PulseAudio/PipeWire stream read error ({GetPulseErrorText(errCode)}).";
                    break;
                }

                _onFrame?.Invoke(pcmScratch.AsSpan(), TargetSampleRate, TargetChannels);
            }
        }
        catch (Exception ex) when (!_stopping)
        {
            faultMsg = $"Audio loopback failed: {ex.Message}";
        }
        finally
        {
            _isCapturing = false;
            try { pa_simple_free(pulseHandle); } catch { }
        }

        if (!_stopping && !string.IsNullOrEmpty(faultMsg))
        {
            CaptureFaulted?.Invoke(faultMsg);
        }
    }

    private void CliStdoutReadLoop(Process proc)
    {
        byte[] byteBuffer = new byte[ReadStereoFrames * TargetChannels * sizeof(short)];
        short[] shortBuffer = new short[ReadStereoFrames * TargetChannels];
        string? faultMsg = null;

        try
        {
            Stream stdout = proc.StandardOutput.BaseStream;
            while (!_stopping)
            {
                int filled = 0;
                while (filled < byteBuffer.Length && !_stopping)
                {
                    int read = stdout.Read(byteBuffer, filled, byteBuffer.Length - filled);
                    if (read <= 0)
                    {
                        filled = 0;
                        break;
                    }
                    filled += read;
                }

                if (filled == 0)
                {
                    if (!_stopping)
                        faultMsg = $"Audio loopback helper '{proc.StartInfo.FileName}' closed unexpectedly.";
                    break;
                }

                Buffer.BlockCopy(byteBuffer, 0, shortBuffer, 0, byteBuffer.Length);
                _onFrame?.Invoke(shortBuffer.AsSpan(), TargetSampleRate, TargetChannels);
            }
        }
        catch (Exception ex) when (!_stopping)
        {
            faultMsg = $"Audio loopback CLI read failed: {ex.Message}";
        }
        finally
        {
            _isCapturing = false;
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch
            {
            }
            proc.Dispose();
        }

        if (!_stopping && !string.IsNullOrEmpty(faultMsg))
        {
            CaptureFaulted?.Invoke(faultMsg);
        }
    }

    private static bool TryOpenPulseSimple(string? sourceName, out IntPtr handle, out string? errorMessage)
    {
        handle = IntPtr.Zero;
        errorMessage = null;

        try
        {
            var spec = new PaSampleSpec
            {
                Format = PaSampleS16Le,
                Rate = TargetSampleRate,
                Channels = TargetChannels
            };
            var attr = new PaBufferAttr
            {
                MaxLength = uint.MaxValue,
                TLength = uint.MaxValue,
                PreBuf = uint.MaxValue,
                MinReq = uint.MaxValue,
                FragSize = (uint)(ReadStereoFrames * TargetChannels * sizeof(short))
            };

            handle = pa_simple_new(
                server: null,
                name: "LibreHaptics",
                dir: PaStreamRecord,
                dev: string.IsNullOrWhiteSpace(sourceName) ? null : sourceName,
                streamName: "AudioToHaptics",
                ss: ref spec,
                map: IntPtr.Zero,
                attr: ref attr,
                error: out int errCode);

            if (handle == IntPtr.Zero)
            {
                errorMessage = $"Unable to open PulseAudio/PipeWire loopback ({GetPulseErrorText(errCode)}).";
                return false;
            }

            return true;
        }
        catch (DllNotFoundException)
        {
            errorMessage = "libpulse-simple.so.0 was not found.";
            return false;
        }
        catch (Exception ex)
        {
            errorMessage = $"Failed to open libpulse-simple: {ex.Message}";
            return false;
        }
    }

    private static bool TryStartCliProcess(string? sourceName, out Process? process, out string? errorMessage)
    {
        process = null;
        errorMessage = null;

        string[] candidates = ["parec", "pw-record"];
        foreach (string exe in candidates)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.Environment["LC_ALL"] = "C";

                if (exe == "parec")
                {
                    psi.ArgumentList.Add("--format=s16le");
                    psi.ArgumentList.Add($"--rate={TargetSampleRate}");
                    psi.ArgumentList.Add($"--channels={TargetChannels}");
                    psi.ArgumentList.Add("--latency-msec=12");
                    if (!string.IsNullOrWhiteSpace(sourceName))
                    {
                        psi.ArgumentList.Add("-d");
                        psi.ArgumentList.Add(sourceName);
                    }
                }
                else
                {
                    psi.ArgumentList.Add("--format=s16");
                    psi.ArgumentList.Add($"--rate={TargetSampleRate}");
                    psi.ArgumentList.Add($"--channels={TargetChannels}");
                    if (!string.IsNullOrWhiteSpace(sourceName))
                    {
                        psi.ArgumentList.Add($"--target={sourceName}");
                    }
                    psi.ArgumentList.Add("-");
                }

                Process? started = Process.Start(psi);
                if (started != null)
                {
                    process = started;
                    return true;
                }
            }
            catch
            {
            }
        }

        errorMessage = "Neither libpulse-simple.so.0, parec, nor pw-record could be launched.";
        return false;
    }

    private string? ResolveMonitorSourceName(string? deviceId)
    {
        if (!string.IsNullOrWhiteSpace(deviceId))
            return deviceId.Trim();

        string? defaultSink = QueryDefaultSinkName();
        if (!string.IsNullOrWhiteSpace(defaultSink))
            return $"{defaultSink}.monitor";

        IReadOnlyList<AudioCaptureDeviceInfo> devices = EnumerateDevices();
        return devices.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d.Id)).Id;
    }

    private static string? QueryDefaultSinkName()
    {
        string? output = RunPactl(["get-default-sink"]);
        if (string.IsNullOrWhiteSpace(output))
            return null;

        string sink = output.Trim();
        return sink.StartsWith('@') ? null : sink;
    }

    private static bool TryEnumerateSourcesJson(List<AudioCaptureDeviceInfo> list, string? defaultMonitor)
    {
        string? json = RunPactl(["--format=json", "list", "sources"]);
        if (string.IsNullOrWhiteSpace(json))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return false;

            foreach (JsonElement el in doc.RootElement.EnumerateArray())
            {
                string name = el.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? string.Empty) : string.Empty;
                if (string.IsNullOrWhiteSpace(name) || !name.EndsWith(".monitor", StringComparison.Ordinal))
                    continue;

                string desc = el.TryGetProperty("description", out var dEl) ? (dEl.GetString() ?? string.Empty) : string.Empty;
                if (string.IsNullOrWhiteSpace(desc))
                    desc = name;

                bool isDef = string.Equals(name, defaultMonitor, StringComparison.Ordinal);
                list.Add(new AudioCaptureDeviceInfo(name, desc, isDef));
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void TryEnumerateSourcesShort(List<AudioCaptureDeviceInfo> list, string? defaultMonitor)
    {
        string? output = RunPactl(["list", "short", "sources"]);
        if (string.IsNullOrWhiteSpace(output))
            return;

        foreach (string line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] cols = line.Split('\t');
            if (cols.Length < 2)
                continue;

            string name = cols[1].Trim();
            if (!name.EndsWith(".monitor", StringComparison.Ordinal))
                continue;

            string display = name.StartsWith("Monitor of ", StringComparison.OrdinalIgnoreCase)
                ? name
                : $"Monitor: {name}";
            bool isDef = string.Equals(name, defaultMonitor, StringComparison.Ordinal);
            list.Add(new AudioCaptureDeviceInfo(name, display, isDef));
        }
    }

    private static string? RunPactl(string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "pactl",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.Environment["LC_ALL"] = "C";
            foreach (string arg in args)
                psi.ArgumentList.Add(arg);

            using Process? proc = Process.Start(psi);
            if (proc == null)
                return null;

            string stdout = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(1500))
            {
                try { proc.Kill(); } catch { }
                return null;
            }

            return proc.ExitCode == 0 ? stdout : null;
        }
        catch
        {
            return null;
        }
    }

    private static string GetPulseErrorText(int errorCode)
    {
        try
        {
            IntPtr ptr = pa_strerror(errorCode);
            return ptr != IntPtr.Zero ? (Marshal.PtrToStringUTF8(ptr) ?? $"code {errorCode}") : $"code {errorCode}";
        }
        catch
        {
            return $"code {errorCode}";
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PaSampleSpec
    {
        public int Format;
        public uint Rate;
        public byte Channels;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PaBufferAttr
    {
        public uint MaxLength;
        public uint TLength;
        public uint PreBuf;
        public uint MinReq;
        public uint FragSize;
    }

    [DllImport("libpulse-simple.so.0", EntryPoint = "pa_simple_new", CharSet = CharSet.Ansi)]
    private static extern IntPtr pa_simple_new(
        string? server,
        string name,
        int dir,
        string? dev,
        string streamName,
        ref PaSampleSpec ss,
        IntPtr map,
        ref PaBufferAttr attr,
        out int error);

    [DllImport("libpulse-simple.so.0", EntryPoint = "pa_simple_read")]
    private static extern int pa_simple_read(
        IntPtr s,
        [Out] short[] data,
        nuint bytes,
        out int error);

    [DllImport("libpulse-simple.so.0", EntryPoint = "pa_simple_free")]
    private static extern void pa_simple_free(IntPtr s);

    [DllImport("libpulse.so.0", EntryPoint = "pa_strerror")]
    private static extern IntPtr pa_strerror(int error);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Stop();
    }
}
