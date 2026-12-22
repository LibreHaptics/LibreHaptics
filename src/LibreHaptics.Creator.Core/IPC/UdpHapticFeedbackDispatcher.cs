// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using LibreHaptics.Common.ABI;

namespace LibreHaptics.Creator.Core.IPC
{
    /// <summary>
    /// Non-blocking sender for raw 64-byte <see cref="LH_EventPacket"/> structs (Little-Endian)
    /// over UDP (default 127.0.0.1:19800). Compatible 1:1 with <c>UdpEventReceiver</c> in LibreHapticsPlayerLite
    /// (including LAN and <c>adb reverse</c> on Meta Quest).
    /// </summary>
    public sealed class UdpHapticFeedbackDispatcher : IHapticFeedbackDispatcher
    {
        private const int MaxTrackedActiveHashes = 64;

        private readonly object _lock = new();
        private readonly System.Collections.Generic.HashSet<uint> _activeEffectHashes = new();
        private Socket? _socket;
        private IPEndPoint? _endpoint;
        private uint _sequence;
        private bool _disposed;

        public string Host { get; private set; }
        public int Port { get; private set; }
        public bool IsConnected { get; private set; }
        public string ChannelName => $"UDP {Host}:{Port}";
        public uint NextSequence => _sequence;

        public UdpHapticFeedbackDispatcher(
            string host = LH_IpcConstants.DefaultUdpHost,
            int port = LH_IpcConstants.DefaultUdpPort)
        {
            Host = string.IsNullOrWhiteSpace(host) ? LH_IpcConstants.DefaultUdpHost : host.Trim();
            Port = port is >= 1 and <= 65535 ? port : LH_IpcConstants.DefaultUdpPort;
        }

        public bool ConfigureEndpoint(string host, int port)
        {
            if (string.IsNullOrWhiteSpace(host) || port < 1 || port > 65535)
                return false;

            lock (_lock)
            {
                if (_disposed) return false;
                Host = host.Trim();
                Port = port;
                CleanupSocket();
                IsConnected = false;
            }

            return TryConnect();
        }

        public bool TryConnect()
        {
            lock (_lock)
            {
                if (_disposed) return false;
                if (IsConnected && _socket != null && _endpoint != null) return true;

                try
                {
                    if (!IPAddress.TryParse(Host, out var ipAddress))
                    {
                        ipAddress = Dns.GetHostAddresses(Host)
                            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                    }

                    if (ipAddress == null)
                    {
                        IsConnected = false;
                        return false;
                    }

                    _endpoint = new IPEndPoint(ipAddress, Port);
                    _socket = new Socket(ipAddress.AddressFamily, SocketType.Dgram, ProtocolType.Udp)
                    {
                        Blocking = false
                    };
                    IsConnected = true;
                    return true;
                }
                catch
                {
                    CleanupSocket();
                    IsConnected = false;
                    return false;
                }
            }
        }

        public bool SendPacket(in LH_EventPacket packet)
        {
            if (!IsConnected || _socket == null || _endpoint == null)
                return false;

            lock (_lock)
            {
                if (!IsConnected || _socket == null || _endpoint == null || _disposed)
                    return false;

                try
                {
                    var packetCopy = packet;
                    if (packetCopy.sequence_id == 0)
                    {
                        packetCopy.sequence_id = Interlocked.Increment(ref _sequence);
                    }

                    Span<byte> buffer = stackalloc byte[LH_EventPacket.PacketSizeBytes];
                    MemoryMarshal.Write(buffer, in packetCopy);
                    int sent = _socket.SendTo(buffer, SocketFlags.None, _endpoint);
                    bool ok = sent == LH_EventPacket.PacketSizeBytes;
                    if (ok && packetCopy.effect_hash != 0u)
                    {
                        if ((packetCopy.flags & LH_Flags.StopByHash) != 0)
                        {
                            _activeEffectHashes.Remove(packetCopy.effect_hash);
                        }
                        else if (_activeEffectHashes.Count < MaxTrackedActiveHashes)
                        {
                            _activeEffectHashes.Add(packetCopy.effect_hash);
                        }
                    }
                    return ok;
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.WouldBlock)
                {
                    // Non-blocking socket buffer full: drop frame without stalling the 60 Hz UI loop
                    return false;
                }
                catch
                {
                    return false;
                }
            }
        }

        public void EmergencyStop()
        {
            if (!IsConnected && !TryConnect()) return;

            uint[] snapshot;
            lock (_lock)
            {
                snapshot = _activeEffectHashes.Count > 0
                    ? new uint[_activeEffectHashes.Count]
                    : Array.Empty<uint>();
                if (snapshot.Length > 0)
                {
                    _activeEffectHashes.CopyTo(snapshot);
                    _activeEffectHashes.Clear();
                }
            }

            var stopPreview = LH_EventPacket.CreateStopByHash(SafeHapticIpcClient.CreatorPreviewEffectHash, asControlPacket: false);
            SendPacket(in stopPreview);

            for (int i = 0; i < snapshot.Length; i++)
            {
                uint hash = snapshot[i];
                if (hash != 0u && hash != SafeHapticIpcClient.CreatorPreviewEffectHash)
                {
                    var stopLayer = LH_EventPacket.CreateStopByHash(hash, asControlPacket: false);
                    SendPacket(in stopLayer);
                }
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                IsConnected = false;
                CleanupSocket();
            }
        }

        private void CleanupSocket()
        {
            try { _socket?.Dispose(); } catch { }
            _socket = null;
            _endpoint = null;
        }
    }
}
