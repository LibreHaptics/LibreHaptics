// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using LibreHaptics.Common.ABI;

namespace LibreHaptics.Creator.Core.IPC
{
    /// <summary>
    /// Live preview transport mode in LibreHaptics Creator.
    /// </summary>
    public enum LivePreviewTransportMode
    {
        /// <summary>Tries 128 KB SHM (Core Daemon) first; falls back to UDP (PlayerLite) when SHM is unavailable.</summary>
        AutoShmThenUdp = 0,
        /// <summary>128 KB Shared Memory only (Core Daemon PCVR).</summary>
        ShmOnly = 1,
        /// <summary>Non-blocking UDP only (127.0.0.1:19800 or LAN/adb reverse address).</summary>
        UdpOnly = 2
    }

    /// <summary>
    /// Dual-transport live preview dispatcher (128 KB SHM + UDP 127.0.0.1:19800 fallback).
    /// </summary>
    public sealed class AutoHapticFeedbackDispatcher : IHapticFeedbackDispatcher
    {
        private readonly SafeHapticIpcClient _shmClient;
        private readonly UdpHapticFeedbackDispatcher _udpClient;
        private readonly object _lock = new();
        private long _lastShmProbeTickMs;
        private bool _disposed;

        public LivePreviewTransportMode Mode { get; private set; }
        public bool IsShmActive => _shmClient.IsConnected && Mode != LivePreviewTransportMode.UdpOnly;
        public bool IsUdpActive => !IsShmActive && _udpClient.IsConnected && Mode != LivePreviewTransportMode.ShmOnly;

        public string UdpHost => _udpClient.Host;
        public int UdpPort => _udpClient.Port;
        public long ShmDroppedPackets => _shmClient.DroppedPackets;

        public bool IsConnected => Mode switch
        {
            LivePreviewTransportMode.ShmOnly => _shmClient.IsConnected,
            LivePreviewTransportMode.UdpOnly => _udpClient.IsConnected,
            _ => _shmClient.IsConnected || _udpClient.IsConnected
        };

        public string ChannelName => Mode switch
        {
            LivePreviewTransportMode.ShmOnly => _shmClient.ChannelName,
            LivePreviewTransportMode.UdpOnly => _udpClient.ChannelName,
            _ => _shmClient.IsConnected ? _shmClient.ChannelName : _udpClient.ChannelName
        };

        public AutoHapticFeedbackDispatcher(
            LivePreviewTransportMode initialMode = LivePreviewTransportMode.AutoShmThenUdp,
            string udpHost = LH_IpcConstants.DefaultUdpHost,
            int udpPort = LH_IpcConstants.DefaultUdpPort,
            string? customShmFilePath = null)
        {
            Mode = initialMode;
            _shmClient = new SafeHapticIpcClient(customShmFilePath);
            _udpClient = new UdpHapticFeedbackDispatcher(udpHost, udpPort);
        }

        public bool SetMode(LivePreviewTransportMode mode)
        {
            lock (_lock)
            {
                if (_disposed) return false;
                Mode = mode;
            }
            return TryConnect();
        }

        public bool ConfigureUdpEndpoint(string host, int port)
        {
            if (_disposed) return false;
            bool ok = _udpClient.ConfigureEndpoint(host, port);
            return Mode == LivePreviewTransportMode.ShmOnly ? _shmClient.IsConnected : ok || _shmClient.IsConnected;
        }

        public bool TryConnect()
        {
            lock (_lock)
            {
                if (_disposed) return false;
                return Mode switch
                {
                    LivePreviewTransportMode.ShmOnly => _shmClient.TryConnect(),
                    LivePreviewTransportMode.UdpOnly => _udpClient.TryConnect(),
                    _ => _shmClient.TryConnect() || _udpClient.TryConnect()
                };
            }
        }

        public bool SendPacket(in LH_EventPacket packet)
        {
            lock (_lock)
            {
                if (_disposed) return false;
                switch (Mode)
                {
                    case LivePreviewTransportMode.ShmOnly:
                        if (_shmClient.IsConnected && _shmClient.SendPacket(in packet))
                            return true;
                        if (_shmClient.TryConnect() && _shmClient.SendPacket(in packet))
                            return true;
                        return false;

                    case LivePreviewTransportMode.UdpOnly:
                        return (_udpClient.IsConnected || _udpClient.TryConnect()) && _udpClient.SendPacket(in packet);

                    default: // AutoShmThenUdp
                        if (_shmClient.IsConnected)
                        {
                            if (_shmClient.SendPacket(in packet))
                                return true;

                            // Player restarted and invalidated the previous SHM segment: try attaching once immediately.
                            if (!_shmClient.IsConnected && _shmClient.TryConnect() && _shmClient.SendPacket(in packet))
                                return true;
                        }
                        else
                        {
                            long nowMs = Environment.TickCount64;
                            if (nowMs - _lastShmProbeTickMs >= 1000)
                            {
                                _lastShmProbeTickMs = nowMs;
                                if (_shmClient.TryConnect() && _shmClient.SendPacket(in packet))
                                    return true;
                            }
                        }

                        return (_udpClient.IsConnected || _udpClient.TryConnect()) && _udpClient.SendPacket(in packet);
                }
            }
        }

        public bool TryGetTelemetry(out LH_DeviceTelemetry telemetry)
        {
            if (Mode == LivePreviewTransportMode.UdpOnly)
            {
                telemetry = default;
                return false;
            }
            return _shmClient.TryGetTelemetry(out telemetry);
        }

        public void EmergencyStop()
        {
            lock (_lock)
            {
                if (_disposed) return;
                if (Mode != LivePreviewTransportMode.UdpOnly && _shmClient.IsConnected)
                {
                    _shmClient.EmergencyStop();
                }
                if (Mode != LivePreviewTransportMode.ShmOnly && _udpClient.IsConnected)
                {
                    _udpClient.EmergencyStop();
                }
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                _shmClient.Dispose();
                _udpClient.Dispose();
            }
        }
    }
}
