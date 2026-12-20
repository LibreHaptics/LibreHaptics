// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.IO.Pipes;
using System.Text;

namespace LibreHaptics.Player.Desktop.Services;

/// <summary>
/// Local named-pipe control server enabling <c>--estop</c> CLI invocations and second-instance
/// window activation (<c>SHOW</c>) without disrupting active haptic output.
/// </summary>
public sealed class DesktopControlPipeServer : IDisposable
{
    public const string PipeName = "librehaptics-player-ctl-v1";

    private readonly object _lock = new();
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private bool _disposed;

    public event Action? EmergencyStopRequested;
    public event Action? ShowWindowRequested;
    public event Action? QuitRequested;

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_lock)
        {
            if (_acceptTask != null)
                return;

            CleanupStaleUnixPipeSocket();

            _cts = new CancellationTokenSource();
            _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }
    }

    public static bool TrySendCommand(string command, int timeoutMs, out string? response)
    {
        response = null;
        int clampedMs = Math.Clamp(timeoutMs, 100, 5000);
        try
        {
            using var cts = new CancellationTokenSource(clampedMs);
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            client.Connect(clampedMs);

            if (client.CanTimeout)
            {
                client.ReadTimeout = clampedMs;
                client.WriteTimeout = clampedMs;
            }

            using var writer = new StreamWriter(client, new UTF8Encoding(false), bufferSize: 256, leaveOpen: true)
            {
                AutoFlush = true
            };
            using var reader = new StreamReader(client, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 256, leaveOpen: true);

            writer.WriteLine(command.Trim());
            response = reader.ReadLineAsync(cts.Token).AsTask().GetAwaiter().GetResult();
            return !string.IsNullOrEmpty(response);
        }
        catch
        {
            return false;
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                NamedPipeServerStream connectedServer = server;
                server = null; // Ownership transferred to client task
                _ = Task.Run(() => HandleClientAsync(connectedServer, ct), ct);
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                break;
            }
            catch
            {
                server?.Dispose();
                try
                {
                    await Task.Delay(150, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream server, CancellationToken ct)
    {
        using (server)
        {
            try
            {
                using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 256, leaveOpen: true);
                using var writer = new StreamWriter(server, new UTF8Encoding(false), bufferSize: 256, leaveOpen: true)
                {
                    AutoFlush = true
                };

                string? rawLine = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                string cmd = rawLine?.Trim().ToUpperInvariant() ?? string.Empty;

                string reply;
                switch (cmd)
                {
                    case "ESTOP":
                        SafeInvoke(EmergencyStopRequested);
                        reply = "OK";
                        break;

                    case "SHOW":
                        SafeInvoke(ShowWindowRequested);
                        reply = "OK";
                        break;

                    case "QUIT":
                        SafeInvoke(QuitRequested);
                        reply = "OK";
                        break;

                    case "PING":
                        reply = "PONG";
                        break;

                    default:
                        reply = "ERR";
                        break;
                }

                await writer.WriteLineAsync(reply).ConfigureAwait(false);
                await writer.FlushAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                // Broken client pipe should never impact the control server
            }
        }
    }

    private static void SafeInvoke(Action? handler)
    {
        try
        {
            handler?.Invoke();
        }
        catch
        {
        }
    }

    private static void CleanupStaleUnixPipeSocket()
    {
        if (OperatingSystem.IsWindows())
            return;

        try
        {
            string socketPath = Path.Combine(Path.GetTempPath(), $"CoreFxPipe_{PipeName}");
            if (Path.Exists(socketPath))
                File.Delete(socketPath);
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        Task? acceptTask;

        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            cts = _cts;
            acceptTask = _acceptTask;
            _cts = null;
            _acceptTask = null;
        }

        try { cts?.Cancel(); } catch { }
        try { acceptTask?.Wait(300); } catch { }
        cts?.Dispose();
        CleanupStaleUnixPipeSocket();
    }
}
