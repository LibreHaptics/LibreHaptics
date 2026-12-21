// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Net;
using System.Net.Sockets;
using LibreHaptics.Loom.Lite;

namespace LibreHaptics.Ingress.Lite;

/// <summary>
/// LAN-only authenticated UDP receiver for Quest (or a secondary PC) that accepts forwarded
/// haptic events and control frames from a remote LibreHaptics sender and injects them into <see cref="LoomLiteEngine"/>.
/// </summary>
public sealed class LanRelayReceiver : IDisposable
{
    private const long PeerTimeoutMs = 4000;
    private const long AuthRejectReplyCooldownMs = 400;

    private readonly LoomLiteEngine _engine;
    private readonly byte[] _authKey;
    private readonly string _deviceDisplayName;
    private readonly bool _isQuestDevice;
    private readonly Func<string>? _connectedDevicesSummaryProvider;
    private readonly Action<string>? _onActiveGameAnnounced;
    private readonly Action? _onRemoteKillSwitch;
    private readonly Action? _onRemoteResetKillSwitch;
    private readonly int _listenPort;
    private readonly int _discoveryPort;
    private readonly IPAddress _bindAddress;
    private readonly bool _enableDiscoveryResponder;

    private readonly object _stateLock = new();
    private UdpClient? _relayClient;
    private UdpClient? _discoveryClient;
    private CancellationTokenSource? _cts;
    private Task? _receiveTask;
    private Task? _discoveryTask;
    private Task? _watchdogTask;

    private long _receivedPacketCount;
    private long _authRejectedCount;
    private long _lastPeerSeenTickMs;
    private long _lastAuthRejectReplyTickMs;
    private bool _lastReportedPeerConnected;
    private string _lastPeerAddress = string.Empty;
    private string _lastPeerName = string.Empty;
    private bool _disposed;

    public int BoundPort { get; private set; }
    public int BoundDiscoveryPort { get; private set; }
    public long ReceivedPacketCount => Interlocked.Read(ref _receivedPacketCount);
    public long AuthRejectedCount => Interlocked.Read(ref _authRejectedCount);
    public bool IsRunning => _receiveTask is { IsCompleted: false };

    public event Action? StatusChanged;

    public LanRelayReceiver(
        LoomLiteEngine engine,
        string pin,
        string deviceDisplayName,
        bool isQuestDevice,
        Func<string>? connectedDevicesSummaryProvider = null,
        Action<string>? onActiveGameAnnounced = null,
        Action? onRemoteKillSwitch = null,
        Action? onRemoteResetKillSwitch = null,
        int listenPort = LanRelayProtocol.DefaultRelayPort,
        int discoveryPort = LanRelayProtocol.DefaultDiscoveryPort,
        IPAddress? bindAddress = null,
        bool enableDiscoveryResponder = true)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        string normalizedPin = LanNetworkHelper.NormalizePin(pin);
        if (string.IsNullOrEmpty(normalizedPin))
            throw new ArgumentException("Pairing PIN must not be empty.", nameof(pin));

        _authKey = LanRelayProtocol.ComputeAuthKey(normalizedPin);
        _deviceDisplayName = string.IsNullOrWhiteSpace(deviceDisplayName) ? "LibreHaptics Receiver" : deviceDisplayName.Trim();
        _isQuestDevice = isQuestDevice;
        _connectedDevicesSummaryProvider = connectedDevicesSummaryProvider;
        _onActiveGameAnnounced = onActiveGameAnnounced;
        _onRemoteKillSwitch = onRemoteKillSwitch;
        _onRemoteResetKillSwitch = onRemoteResetKillSwitch;
        _listenPort = listenPort is >= 0 and <= 65535 ? listenPort : LanRelayProtocol.DefaultRelayPort;
        _discoveryPort = discoveryPort is >= 0 and <= 65535 ? discoveryPort : LanRelayProtocol.DefaultDiscoveryPort;
        _bindAddress = bindAddress ?? IPAddress.Any;
        _enableDiscoveryResponder = enableDiscoveryResponder;
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_receiveTask != null) return;

        UdpClient? relayClient = null;
        try
        {
            relayClient = new UdpClient(_bindAddress.AddressFamily);
            PacketBatchDispatcher.DisableWindowsUdpConnReset(relayClient.Client);
            relayClient.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            relayClient.Client.Bind(new IPEndPoint(_bindAddress, _listenPort));

            _relayClient = relayClient;
            BoundPort = ((IPEndPoint)_relayClient.Client.LocalEndPoint!).Port;
            _cts = new CancellationTokenSource();
            _receiveTask = Task.Run(() => ReceiveLoopAsync(_cts.Token));
            _watchdogTask = Task.Run(() => WatchdogLoopAsync(_cts.Token));
        }
        catch
        {
            relayClient?.Dispose();
            _relayClient = null;
            _cts?.Dispose();
            _cts = null;
            _receiveTask = null;
            _watchdogTask = null;
            throw;
        }

        if (_enableDiscoveryResponder)
        {
            try
            {
                var discoveryClient = new UdpClient(AddressFamily.InterNetwork);
                PacketBatchDispatcher.DisableWindowsUdpConnReset(discoveryClient.Client);
                discoveryClient.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                discoveryClient.Client.Bind(new IPEndPoint(IPAddress.Any, _discoveryPort));
                _discoveryClient = discoveryClient;
                BoundDiscoveryPort = ((IPEndPoint)discoveryClient.Client.LocalEndPoint!).Port;
                _discoveryTask = Task.Run(() => DiscoveryLoopAsync(_cts!.Token));
            }
            catch
            {
                // Discovery responder is optional; main relay receiver continues if port is busy
                _discoveryClient?.Dispose();
                _discoveryClient = null;
                BoundDiscoveryPort = 0;
            }
        }
    }

    public LanRelayStatusSnapshot GetSnapshot()
    {
        long nowMs = Environment.TickCount64;
        bool running = IsRunning;
        bool peerConnected;
        string peerAddress;
        string peerName;
        long rejected = Interlocked.Read(ref _authRejectedCount);
        long received = Interlocked.Read(ref _receivedPacketCount);

        lock (_stateLock)
        {
            peerConnected = running && _lastPeerSeenTickMs > 0 && (nowMs - _lastPeerSeenTickMs) <= PeerTimeoutMs;
            peerAddress = _lastPeerAddress;
            peerName = _lastPeerName;
        }

        string localIp = _bindAddress.Equals(IPAddress.Any)
            ? LanNetworkHelper.GetPrimaryLocalLanIpv4()
            : _bindAddress.ToString();
        string localDisplay = BoundPort > 0 ? $"{localIp}:{BoundPort}" : localIp;

        string statusText = !running
            ? "Receiver stopped"
            : peerConnected
                ? $"Connected to {(string.IsNullOrWhiteSpace(peerName) ? peerAddress : peerName)} ({peerAddress})"
                : rejected > 0
                    ? $"Waiting on {localDisplay} (rejected {rejected} bad PIN)"
                    : $"Waiting for PC sender on {localDisplay}";

        return new LanRelayStatusSnapshot(
            Mode: LanRelayMode.Receiver,
            IsRunning: running,
            IsPeerConnected: peerConnected,
            LocalAddressDisplay: localDisplay,
            BoundPort: BoundPort,
            PeerAddress: peerAddress,
            PeerName: peerName,
            RemoteDevicesSummary: _connectedDevicesSummaryProvider?.Invoke() ?? string.Empty,
            RttMs: 0.0,
            SentPackets: 0,
            ReceivedPackets: received,
            AuthRejectedCount: rejected,
            AuthRejectedByRemote: false,
            StatusText: statusText);
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var client = _relayClient;
        if (client == null) return;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await client.ReceiveAsync(ct).ConfigureAwait(false);
                if (!LanNetworkHelper.IsAllowedLanAddress(result.RemoteEndPoint.Address))
                    continue;

                await ProcessRelayDatagramAsync(client, result.Buffer, result.RemoteEndPoint, ct).ConfigureAwait(false);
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
                // Isolate malformed packets and socket errors from DSP engine
            }
        }
    }

    private async Task ProcessRelayDatagramAsync(
        UdpClient client,
        byte[] datagram,
        IPEndPoint remoteEndPoint,
        CancellationToken ct)
    {
        if (!TryDecodeAndAuthenticateRelayDatagram(
                datagram,
                out var msgType,
                out bool authValid,
                out var hapticEvt,
                out var ctrlMsg,
                out var pingMsg))
        {
            return;
        }

        if (!authValid)
        {
            Interlocked.Increment(ref _authRejectedCount);
            RaiseStatusChanged();

            if (msgType == LanRelayMessageType.HeartbeatPing)
            {
                long nowMs = Environment.TickCount64;
                long prevReply = Interlocked.Read(ref _lastAuthRejectReplyTickMs);
                if (nowMs - prevReply >= AuthRejectReplyCooldownMs &&
                    Interlocked.CompareExchange(ref _lastAuthRejectReplyTickMs, nowMs, prevReply) == prevReply)
                {
                    byte[] reply = new byte[LanRelayProtocol.MaxPacketBytes];
                    int len = LanRelayProtocol.EncodeHeartbeatPong(
                        reply,
                        _authKey,
                        pingMsg.TimestampTicks,
                        authRejected: true,
                        receiverKillSwitchActive: false,
                        receiverName: _deviceDisplayName,
                        connectedDevicesSummary: string.Empty);
                    await client.SendAsync(reply.AsMemory(0, len), remoteEndPoint, ct).ConfigureAwait(false);
                }
            }

            return;
        }

        bool notifyConnected = false;
        long seenNow = Environment.TickCount64;
        string remoteIp = remoteEndPoint.Address.IsIPv4MappedToIPv6
            ? remoteEndPoint.Address.MapToIPv4().ToString()
            : remoteEndPoint.Address.ToString();

        lock (_stateLock)
        {
            bool wasConnected = _lastReportedPeerConnected && (seenNow - _lastPeerSeenTickMs) <= PeerTimeoutMs;
            bool ipChanged = !string.Equals(_lastPeerAddress, remoteIp, StringComparison.Ordinal);
            _lastPeerAddress = remoteIp;
            _lastPeerSeenTickMs = seenNow;
            if (!wasConnected || ipChanged)
            {
                _lastReportedPeerConnected = true;
                notifyConnected = true;
            }
        }

        switch (msgType)
        {
            case LanRelayMessageType.HapticEvent:
            {
                var pkt = hapticEvt.Packet;
                _engine.EnqueueFromRelay(
                    in pkt,
                    hapticEvt.EmsOverride,
                    hapticEvt.StartDelayMs,
                    hapticEvt.SourceKey,
                    hapticEvt.EnvelopeOverride);
                Interlocked.Increment(ref _receivedPacketCount);
                break;
            }

            case LanRelayMessageType.Control:
                HandleControl(in ctrlMsg);
                break;

            case LanRelayMessageType.HeartbeatPing:
            {
                lock (_stateLock)
                {
                    if (!string.Equals(_lastPeerName, pingMsg.SenderName, StringComparison.Ordinal))
                    {
                        _lastPeerName = pingMsg.SenderName;
                        notifyConnected = true;
                    }
                }

                string summary = SafeGetDevicesSummary();
                byte[] pong = new byte[LanRelayProtocol.MaxPacketBytes];
                int pongLen = LanRelayProtocol.EncodeHeartbeatPong(
                    pong,
                    _authKey,
                    pingMsg.TimestampTicks,
                    authRejected: false,
                    receiverKillSwitchActive: _engine.Safety.IsKillSwitchActive,
                    receiverName: _deviceDisplayName,
                    connectedDevicesSummary: summary);
                await client.SendAsync(pong.AsMemory(0, pongLen), remoteEndPoint, ct).ConfigureAwait(false);
                break;
            }
        }

        if (notifyConnected)
        {
            RaiseStatusChanged();
        }
    }

    private bool TryDecodeAndAuthenticateRelayDatagram(
        byte[] datagram,
        out LanRelayMessageType msgType,
        out bool authValid,
        out LanRelayHapticEvent hapticEvt,
        out LanRelayControlMessage ctrlMsg,
        out LanRelayPingMessage pingMsg)
    {
        msgType = default;
        authValid = false;
        hapticEvt = default;
        ctrlMsg = default;
        pingMsg = default;

        if (!LanRelayProtocol.TryDecodeHeader(datagram, out msgType, out byte flags, out _, out var payload))
            return false;

        if (msgType is LanRelayMessageType.DiscoveryProbe or LanRelayMessageType.DiscoveryAnnounce or LanRelayMessageType.HeartbeatPong)
            return false;

        authValid = LanRelayProtocol.TryVerifyAuthenticatedDatagram(datagram, _authKey);
        if (!authValid)
        {
            if (msgType == LanRelayMessageType.HeartbeatPing)
            {
                _ = LanRelayProtocol.TryDecodeHeartbeatPing(payload, out pingMsg);
            }
            return true;
        }

        return msgType switch
        {
            LanRelayMessageType.HapticEvent => LanRelayProtocol.TryDecodeHapticEvent(flags, payload, out hapticEvt),
            LanRelayMessageType.Control => LanRelayProtocol.TryDecodeControl(flags, payload, out ctrlMsg),
            LanRelayMessageType.HeartbeatPing => LanRelayProtocol.TryDecodeHeartbeatPing(payload, out pingMsg),
            _ => false
        };
    }

    private void HandleControl(in LanRelayControlMessage ctrl)
    {
        try
        {
            switch (ctrl.Op)
            {
                case LanRelayControlOp.StopByHash:
                    if (ctrl.EffectHash != 0u)
                        _engine.StopByHashFromRelay(ctrl.EffectHash);
                    break;

                case LanRelayControlOp.StopAllVoices:
                    _engine.StopAllVoices();
                    break;

                case LanRelayControlOp.KillSwitch:
                    if (_onRemoteKillSwitch != null)
                        _onRemoteKillSwitch();
                    else
                        _engine.Safety.TriggerEmergencyKillSwitch();
                    RaiseStatusChanged();
                    break;

                case LanRelayControlOp.ResetKillSwitch:
                    if (_onRemoteResetKillSwitch != null)
                        _onRemoteResetKillSwitch();
                    else
                        _engine.Safety.ResetKillSwitch();
                    RaiseStatusChanged();
                    break;

                case LanRelayControlOp.SetActiveGame:
                    if (!string.IsNullOrWhiteSpace(ctrl.GameId))
                        _onActiveGameAnnounced?.Invoke(ctrl.GameId);
                    break;
            }
        }
        catch
        {
        }
    }

    private async Task DiscoveryLoopAsync(CancellationToken ct)
    {
        var client = _discoveryClient;
        if (client == null) return;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await client.ReceiveAsync(ct).ConfigureAwait(false);
                if (!LanNetworkHelper.IsAllowedLanAddress(result.RemoteEndPoint.Address))
                    continue;

                if (!TryDecodeDiscoveryProbeDatagram(result.Buffer, out var probe))
                    continue;

                int replyPort = probe.ReplyPort > 0 ? probe.ReplyPort : result.RemoteEndPoint.Port;
                var replyEndPoint = new IPEndPoint(result.RemoteEndPoint.Address, replyPort);

                byte[] announce = new byte[LanRelayProtocol.MaxPacketBytes];
                int len = LanRelayProtocol.EncodeDiscoveryAnnounce(
                    announce,
                    probe.Nonce,
                    (ushort)Math.Clamp(BoundPort, 0, ushort.MaxValue),
                    pinRequired: true,
                    isQuest: _isQuestDevice,
                    deviceName: _deviceDisplayName,
                    connectedDevicesSummary: SafeGetDevicesSummary());
                await client.SendAsync(announce.AsMemory(0, len), replyEndPoint, ct).ConfigureAwait(false);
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

    private async Task WatchdogLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            bool dropped = false;
            long nowMs = Environment.TickCount64;
            lock (_stateLock)
            {
                if (_lastReportedPeerConnected && (nowMs - _lastPeerSeenTickMs) > PeerTimeoutMs)
                {
                    _lastReportedPeerConnected = false;
                    dropped = true;
                }
            }

            if (dropped)
            {
                RaiseStatusChanged();
            }
        }
    }

    private static bool TryDecodeDiscoveryProbeDatagram(byte[] datagram, out LanRelayDiscoveryProbeMessage probe)
    {
        probe = default;
        if (!LanRelayProtocol.TryDecodeHeader(datagram, out var msgType, out _, out _, out var payload))
            return false;

        return msgType == LanRelayMessageType.DiscoveryProbe &&
               LanRelayProtocol.TryDecodeDiscoveryProbe(payload, out probe);
    }

    private string SafeGetDevicesSummary()
    {
        try
        {
            return _connectedDevicesSummaryProvider?.Invoke() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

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
        _relayClient?.Dispose();
        _relayClient = null;
        _discoveryClient?.Dispose();
        _discoveryClient = null;

        try { _receiveTask?.Wait(300); } catch { }
        try { _discoveryTask?.Wait(300); } catch { }
        try { _watchdogTask?.Wait(300); } catch { }

        _receiveTask = null;
        _discoveryTask = null;
        _watchdogTask = null;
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
