// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using LibreHaptics.Common.ABI;
using LibreHaptics.HAL;
using LibreHaptics.Loom.Lite;

namespace LibreHaptics.Ingress.Lite;

/// <summary>
/// LAN-only authenticated UDP sender that forwards resolved haptic packets and control frames
/// from a PC host to a remote LibreHaptics <see cref="LanRelayReceiver"/> (e.g. Meta Quest).
/// </summary>
public sealed class LanRelaySender : IDisposable
{
    private const int HeartbeatIntervalMs = 1000;
    private const long PeerTimeoutMs = 4000;

    [ThreadStatic]
    private static byte[]? t_sendBuffer;

    private readonly IPEndPoint _targetEndPoint;
    private readonly byte[] _authKey;
    private readonly string _senderDisplayName;
    private readonly object _stateLock = new();

    private UdpClient? _client;
    private CancellationTokenSource? _cts;
    private Task? _receiveTask;
    private Task? _heartbeatTask;

    private long _sentPacketCount;
    private long _lastPongTickMs;
    private bool _isPeerConnected;
    private bool _authRejectedByRemote;
    private bool _remoteKillSwitchActive;
    private double _rttMs;
    private string _remotePeerName = string.Empty;
    private string _remoteDevicesSummary = string.Empty;
    private bool _disposed;

    public IPEndPoint TargetEndPoint => _targetEndPoint;
    public long SentPacketCount => Interlocked.Read(ref _sentPacketCount);
    public bool IsRunning => _client != null && !_disposed;
    public bool IsPeerConnected
    {
        get
        {
            lock (_stateLock)
                return _isPeerConnected && (Environment.TickCount64 - _lastPongTickMs) <= PeerTimeoutMs;
        }
    }
    public bool AuthRejectedByRemote
    {
        get
        {
            lock (_stateLock)
                return _authRejectedByRemote;
        }
    }

    public event Action? StatusChanged;

    public LanRelaySender(
        string targetHost,
        int targetPort,
        string pin,
        string? senderDisplayName = null)
    {
        if (string.IsNullOrWhiteSpace(targetHost))
            throw new ArgumentException("Target LAN IP address is required.", nameof(targetHost));
        if (targetPort is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(targetPort), "Target port must be between 1 and 65535.");

        string normalizedPin = LanNetworkHelper.NormalizePin(pin);
        if (string.IsNullOrEmpty(normalizedPin))
            throw new ArgumentException("Pairing PIN must not be empty.", nameof(pin));

        IPAddress resolvedIp = ResolveLanTarget(targetHost.Trim());
        _targetEndPoint = new IPEndPoint(resolvedIp, targetPort);
        _authKey = LanRelayProtocol.ComputeAuthKey(normalizedPin);
        _senderDisplayName = string.IsNullOrWhiteSpace(senderDisplayName)
            ? Environment.MachineName
            : senderDisplayName.Trim();
    }

    private static IPAddress ResolveLanTarget(string host)
    {
        if (IPAddress.TryParse(host, out IPAddress? parsed))
        {
            if (!LanNetworkHelper.IsAllowedLanAddress(parsed))
                throw new ArgumentException($"Address '{parsed}' is outside private LAN / loopback ranges.", nameof(host));
            return parsed.IsIPv4MappedToIPv6 ? parsed.MapToIPv4() : parsed;
        }

        IPAddress[] addresses = Dns.GetHostAddresses(host);
        foreach (IPAddress addr in addresses)
        {
            if (addr.AddressFamily == AddressFamily.InterNetwork && LanNetworkHelper.IsAllowedLanAddress(addr))
                return addr;
        }

        foreach (IPAddress addr in addresses)
        {
            if (LanNetworkHelper.IsAllowedLanAddress(addr))
                return addr.IsIPv4MappedToIPv6 ? addr.MapToIPv4() : addr;
        }

        throw new ArgumentException($"Host '{host}' did not resolve to a private LAN / loopback address.", nameof(host));
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_client != null) return;

        UdpClient? client = null;
        try
        {
            client = new UdpClient(_targetEndPoint.AddressFamily);
            PacketBatchDispatcher.DisableWindowsUdpConnReset(client.Client);
            IPAddress bindAddr = _targetEndPoint.AddressFamily == AddressFamily.InterNetworkV6
                ? IPAddress.IPv6Any
                : IPAddress.Any;
            client.Client.Bind(new IPEndPoint(bindAddr, 0));

            _client = client;
            _cts = new CancellationTokenSource();
            _receiveTask = Task.Run(() => ReceivePongLoopAsync(_cts.Token));
            _heartbeatTask = Task.Run(() => HeartbeatLoopAsync(_cts.Token));
        }
        catch
        {
            client?.Dispose();
            _client = null;
            _cts?.Dispose();
            _cts = null;
            _receiveTask = null;
            _heartbeatTask = null;
            throw;
        }
    }

    public void SendHapticEvent(
        in LH_EventPacket packet,
        EmsFrameParameters? emsOverride,
        double startDelayMs,
        string? sourceKey,
        VoiceEnvelopeOverride? envelopeOverride)
    {
        var client = _client;
        if (client == null || _disposed) return;

        try
        {
            byte[] buf = GetThreadBuffer();
            int len = LanRelayProtocol.EncodeHapticEvent(buf, _authKey, in packet, startDelayMs, emsOverride, envelopeOverride, sourceKey);
            client.Send(buf, len, _targetEndPoint);
            Interlocked.Increment(ref _sentPacketCount);
        }
        catch
        {
            // Never disrupt local DSP enqueueing on transient Wi-Fi drops
        }
    }

    public void SendStopByHash(uint effectHash)
    {
        if (effectHash == 0u) return;
        SendControl(LanRelayControlOp.StopByHash, effectHash, null);
    }

    public void SendStopAllVoices() => SendControl(LanRelayControlOp.StopAllVoices, 0u, null);
    public void SendKillSwitch() => SendControl(LanRelayControlOp.KillSwitch, 0u, null);
    public void SendResetKillSwitch() => SendControl(LanRelayControlOp.ResetKillSwitch, 0u, null);
    public void SendSetActiveGame(string gameId)
    {
        if (!string.IsNullOrWhiteSpace(gameId))
            SendControl(LanRelayControlOp.SetActiveGame, 0u, gameId);
    }

    public LanRelayStatusSnapshot GetSnapshot()
    {
        long nowMs = Environment.TickCount64;
        bool running = IsRunning;
        bool connected;
        bool authRejected;
        bool remoteKill;
        double rtt;
        string remoteName;
        string remoteDevices;
        long sent = Interlocked.Read(ref _sentPacketCount);

        lock (_stateLock)
        {
            connected = running && _isPeerConnected && _lastPongTickMs > 0 && (nowMs - _lastPongTickMs) <= PeerTimeoutMs;
            authRejected = _authRejectedByRemote;
            remoteKill = _remoteKillSwitchActive;
            rtt = _rttMs;
            remoteName = _remotePeerName;
            remoteDevices = _remoteDevicesSummary;
        }

        string targetText = $"{_targetEndPoint.Address}:{_targetEndPoint.Port}";
        string statusText = !running
            ? "Sender stopped"
            : authRejected
                ? $"Wrong PIN rejected by {targetText}"
                : connected
                    ? $"{(string.IsNullOrWhiteSpace(remoteName) ? targetText : remoteName)} · {rtt:F1} ms" + (remoteKill ? " [STOPPED]" : string.Empty)
                    : $"Connecting to {targetText}...";

        return new LanRelayStatusSnapshot(
            Mode: LanRelayMode.Sender,
            IsRunning: running,
            IsPeerConnected: connected,
            LocalAddressDisplay: LanNetworkHelper.GetPrimaryLocalLanIpv4(),
            BoundPort: _targetEndPoint.Port,
            PeerAddress: targetText,
            PeerName: remoteName,
            RemoteDevicesSummary: remoteDevices,
            RttMs: rtt,
            SentPackets: sent,
            ReceivedPackets: 0,
            AuthRejectedCount: 0,
            AuthRejectedByRemote: authRejected,
            StatusText: statusText);
    }

    private void SendControl(LanRelayControlOp op, uint effectHash, string? gameId)
    {
        var client = _client;
        if (client == null || _disposed) return;

        try
        {
            byte[] buf = GetThreadBuffer();
            int len = LanRelayProtocol.EncodeControl(buf, _authKey, op, effectHash, gameId);
            client.Send(buf, len, _targetEndPoint);
        }
        catch
        {
        }
    }

    private void SendHeartbeatPing()
    {
        var client = _client;
        if (client == null || _disposed) return;

        try
        {
            byte[] buf = GetThreadBuffer();
            int len = LanRelayProtocol.EncodeHeartbeatPing(buf, _authKey, Stopwatch.GetTimestamp(), _senderDisplayName);
            client.Send(buf, len, _targetEndPoint);
        }
        catch
        {
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        SendHeartbeatPing();

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(HeartbeatIntervalMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            bool dropped = false;
            long nowMs = Environment.TickCount64;
            lock (_stateLock)
            {
                if (_isPeerConnected && (nowMs - _lastPongTickMs) > PeerTimeoutMs)
                {
                    _isPeerConnected = false;
                    dropped = true;
                }
            }

            if (dropped)
            {
                RaiseStatusChanged();
            }

            SendHeartbeatPing();
        }
    }

    private async Task ReceivePongLoopAsync(CancellationToken ct)
    {
        var client = _client;
        if (client == null) return;

        IPAddress expectedIp = _targetEndPoint.Address;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await client.ReceiveAsync(ct).ConfigureAwait(false);
                IPAddress remoteIp = result.RemoteEndPoint.Address.IsIPv4MappedToIPv6
                    ? result.RemoteEndPoint.Address.MapToIPv4()
                    : result.RemoteEndPoint.Address;

                if (!remoteIp.Equals(expectedIp))
                    continue;

                if (!TryDecodeHeartbeatPongDatagram(result.Buffer, out var pong))
                    continue;

                if (pong.AuthRejected)
                {
                    bool changed;
                    lock (_stateLock)
                    {
                        changed = !_authRejectedByRemote || _isPeerConnected;
                        _authRejectedByRemote = true;
                        _isPeerConnected = false;
                    }
                    if (changed)
                        RaiseStatusChanged();
                    continue;
                }

                if (!LanRelayProtocol.TryVerifyAuthenticatedDatagram(result.Buffer, _authKey))
                    continue;

                double sampleRtt = Math.Clamp(Stopwatch.GetElapsedTime(pong.TimestampTicks).TotalMilliseconds, 0.0, 5000.0);
                bool notify;
                lock (_stateLock)
                {
                    bool wasConnected = _isPeerConnected;
                    bool wasRejected = _authRejectedByRemote;
                    bool summaryChanged = !string.Equals(_remoteDevicesSummary, pong.ConnectedDevicesSummary, StringComparison.Ordinal);
                    bool nameChanged = !string.Equals(_remotePeerName, pong.ReceiverName, StringComparison.Ordinal);
                    bool killChanged = _remoteKillSwitchActive != pong.ReceiverKillSwitchActive;

                    _isPeerConnected = true;
                    _authRejectedByRemote = false;
                    _lastPongTickMs = Environment.TickCount64;
                    _remotePeerName = pong.ReceiverName;
                    _remoteDevicesSummary = pong.ConnectedDevicesSummary;
                    _remoteKillSwitchActive = pong.ReceiverKillSwitchActive;
                    _rttMs = wasConnected ? (_rttMs * 0.7 + sampleRtt * 0.3) : sampleRtt;

                    notify = !wasConnected || wasRejected || summaryChanged || nameChanged || killChanged;
                }

                if (notify)
                    RaiseStatusChanged();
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
            }
        }
    }

    private static bool TryDecodeHeartbeatPongDatagram(byte[] datagram, out LanRelayPongMessage pong)
    {
        pong = default;
        if (!LanRelayProtocol.TryDecodeHeader(datagram, out var msgType, out byte flags, out _, out var payload))
            return false;

        return msgType == LanRelayMessageType.HeartbeatPong &&
               LanRelayProtocol.TryDecodeHeartbeatPong(flags, payload, out pong);
    }

    private static byte[] GetThreadBuffer() => t_sendBuffer ??= new byte[LanRelayProtocol.MaxPacketBytes];

    private void RaiseStatusChanged()
    {
        try
        {
            StatusChanged?.Invoke();
        }
        catch
        {
        }
    }

    public void Stop()
    {
        _cts?.Cancel();
        _client?.Dispose();
        _client = null;
        try { _receiveTask?.Wait(300); } catch { }
        try { _heartbeatTask?.Wait(300); } catch { }
        _receiveTask = null;
        _heartbeatTask = null;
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
