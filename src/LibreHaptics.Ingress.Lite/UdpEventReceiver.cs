using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using LibreHaptics.Common.ABI;
using LibreHaptics.Loom.Lite;

namespace LibreHaptics.Ingress.Lite;

/// <summary>
/// Lokalny odbiornik UDP (domyślnie 127.0.0.1:19800) dla surowych 64-bajtowych pakietów <see cref="LH_EventPacket"/>
/// wysyłanych przez mody VR (LemonLoader / natywne biblioteki .so).
/// </summary>
public sealed class UdpEventReceiver : IDisposable
{
    public const int DefaultPort = 19800;

    private readonly LoomLiteEngine _engine;
    private readonly int _listenPort;
    private readonly IPAddress _bindAddress;
    private UdpClient? _udpClient;
    private CancellationTokenSource? _cts;
    private Task? _receiveTask;
    private bool _disposed;

    public int BoundPort { get; private set; }
    public long ReceivedPacketCount { get; private set; }
    public bool IsRunning => _receiveTask is { IsCompleted: false };

    /// <summary>
    /// Zdarzenie wywoływane przy odbiorze ramki kontrolnej <see cref="LH_ControlOp.SetActiveGame"/> z identyfikatorem gry.
    /// </summary>
    public event Action<string>? ActiveGameAnnounced;

    public UdpEventReceiver(
        LoomLiteEngine engine,
        int listenPort = DefaultPort,
        IPAddress? bindAddress = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _listenPort = listenPort;
        _bindAddress = bindAddress ?? IPAddress.Loopback;
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_receiveTask != null) return;

        UdpClient? client = null;
        try
        {
            client = new UdpClient(_bindAddress.AddressFamily);
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            client.Client.Bind(new IPEndPoint(_bindAddress, _listenPort));

            _udpClient = client;
            BoundPort = ((IPEndPoint)_udpClient.Client.LocalEndPoint!).Port;
            _cts = new CancellationTokenSource();
            _receiveTask = Task.Run(() => ReceiveLoopAsync(_cts.Token));
        }
        catch
        {
            client?.Dispose();
            _udpClient = null;
            _cts?.Dispose();
            _cts = null;
            _receiveTask = null;
            throw;
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        if (_udpClient == null) return;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await _udpClient.ReceiveAsync(ct).ConfigureAwait(false);
                ProcessDatagram(result.Buffer);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                // Izolacja błędów sieciowych — nigdy nie przerywa pracy silnika DSP
            }
        }
    }

    /// <summary>
    /// Przetwarza datagram zawierający jeden lub wiele 64-bajtowych pakietów LH_EventPacket.
    /// Jeśli wielopakietowa paczka (batch) współdzieli niezerowy <see cref="LH_EventPacket.effect_hash"/>
    /// i pierwszy pakiet został nadpisany przez plik <c>.lhfx</c>, pozostałe pakiety z tym samym hashem
    /// w obrębie tego datagramu są pomijane (zapobiega wielokrotnemu wyzwoleniu jednego zasobu <c>.lhfx</c>).
    /// </summary>
    public int ProcessDatagram(ReadOnlySpan<byte> data)
    {
        int packetSize = LH_EventPacket.PacketSizeBytes;
        int count = data.Length / packetSize;
        HashSet<uint>? overriddenHashesInDatagram = null;

        for (int i = 0; i < count; i++)
        {
            var slice = data.Slice(i * packetSize, packetSize);
            var packet = MemoryMarshal.Read<LH_EventPacket>(slice);

            if (packet.payload_type == LH_PayloadType.Control)
            {
                HandleControlPacket(slice, in packet);
                ReceivedPacketCount++;
                continue;
            }

            if (packet.payload_type is not (LH_PayloadType.Parametric or LH_PayloadType.PcmStream or LH_PayloadType.Legacy))
            {
                // Kompatybilność w przód (Postel's Law): nieznane typy payload_type są bezpiecznie ignorowane
                ReceivedPacketCount++;
                continue;
            }

            uint effectHash = packet.payload_type == LH_PayloadType.Parametric ? packet.effect_hash : 0u;

            if (effectHash != 0u &&
                (packet.flags & LH_Flags.StopByHash) == 0 &&
                overriddenHashesInDatagram != null &&
                overriddenHashesInDatagram.Contains(effectHash))
            {
                ReceivedPacketCount++;
                continue;
            }

            bool overridden = _engine.EnqueuePacketWithAssetOverride(in packet);
            if (overridden && effectHash != 0u)
            {
                overriddenHashesInDatagram ??= new HashSet<uint>(2);
                overriddenHashesInDatagram.Add(effectHash);
            }

            ReceivedPacketCount++;
        }
        return count;
    }

    private void HandleControlPacket(ReadOnlySpan<byte> rawPacket64, in LH_EventPacket packet)
    {
        if (rawPacket64.Length < LH_EventPacket.PacketSizeBytes) return;
        var op = (LH_ControlOp)rawPacket64[36]; // offset 0x24

        switch (op)
        {
            case LH_ControlOp.SetActiveGame:
            {
                // Bajty 0x28..0x3F (24 bajty): nazwa/ID aktywnej gry w ASCII/UTF-8 (null-terminated)
                var idBytes = rawPacket64.Slice(40, 24);
                int nullIdx = idBytes.IndexOf((byte)0);
                if (nullIdx >= 0) idBytes = idBytes.Slice(0, nullIdx);

                string gameId = Encoding.UTF8.GetString(idBytes).Trim();
                if (!string.IsNullOrWhiteSpace(gameId))
                {
                    try
                    {
                        ActiveGameAnnounced?.Invoke(gameId);
                    }
                    catch
                    {
                        // Błąd subskrybenta nie może zakłócać odbiornika UDP
                    }
                }
                break;
            }

            case LH_ControlOp.StopByHash:
            {
                if (packet.effect_hash != 0u)
                {
                    _engine.StopByHash(packet.effect_hash);
                }
                break;
            }
        }
    }

    /// <summary>
    /// Buduje 64-bajtową ramkę kontrolną <see cref="LH_ControlOp.SetActiveGame"/> (przydatne w testach i narzędziach).
    /// </summary>
    public static byte[] BuildSetActiveGameControlPacket(string gameId)
    {
        var buffer = new byte[LH_EventPacket.PacketSizeBytes];
        buffer[13] = (byte)LH_PayloadType.Control; // offset 0x0D
        buffer[36] = (byte)LH_ControlOp.SetActiveGame; // offset 0x24
        if (!string.IsNullOrWhiteSpace(gameId))
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(gameId.Trim());
            int len = Math.Min(utf8.Length, 24);
            Buffer.BlockCopy(utf8, 0, buffer, 40, len);
        }
        return buffer;
    }

    public void Stop()
    {
        _cts?.Cancel();
        _udpClient?.Dispose();
        _udpClient = null;
        try
        {
            _receiveTask?.Wait(300);
        }
        catch
        {
            // Ignorujemy anulowanie zadania
        }
        _receiveTask = null;
        _cts?.Dispose();
        _cts = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
