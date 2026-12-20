// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using LibreHaptics.Common.ABI;
using LibreHaptics.Loom.Lite;

namespace LibreHaptics.Ingress.Lite;

/// <summary>
/// Shared binary 64-byte <see cref="LH_EventPacket"/> dispatch helpers used by UDP and SHM ingress receivers.
/// Ensures identical control-frame handling and per-batch .lhfx override deduplication.
/// </summary>
internal static class PacketBatchDispatcher
{
    private const int SioUdpConnreset = unchecked((int)0x9800000C); // -1744830452

    /// <summary>
    /// Processes a single raw 64-byte ABI v1.1 event packet inside an active batch context.
    /// </summary>
    public static void DispatchPacket(
        LoomLiteEngine engine,
        ReadOnlySpan<byte> rawPacket64,
        ref HashSet<uint>? overriddenHashesInBatch,
        Action<string>? activeGameAnnounced)
    {
        if (rawPacket64.Length < LH_EventPacket.PacketSizeBytes)
            return;

        var packet = MemoryMarshal.Read<LH_EventPacket>(rawPacket64);

        if (packet.payload_type == LH_PayloadType.Control)
        {
            HandleControlPacket(engine, rawPacket64, in packet, activeGameAnnounced);
            return;
        }

        if (packet.payload_type is not (LH_PayloadType.Parametric or LH_PayloadType.PcmStream or LH_PayloadType.Legacy))
        {
            // Forward compatibility (Postel's Law): ignore unknown payload types safely
            return;
        }

        uint effectHash = packet.payload_type == LH_PayloadType.Parametric ? packet.effect_hash : 0u;

        if (effectHash != 0u &&
            (packet.flags & LH_Flags.StopByHash) == 0 &&
            overriddenHashesInBatch != null &&
            overriddenHashesInBatch.Contains(effectHash))
        {
            return;
        }

        bool overridden = engine.EnqueuePacketWithAssetOverride(in packet);
        if (overridden && effectHash != 0u)
        {
            overriddenHashesInBatch ??= new HashSet<uint>(2);
            overriddenHashesInBatch.Add(effectHash);
        }
    }

    /// <summary>
    /// Disables Windows WSAECONNRESET (ICMP Port Unreachable 10054) errors on connectionless UDP sockets.
    /// </summary>
    public static void DisableWindowsUdpConnReset(Socket socket)
    {
        if (!OperatingSystem.IsWindows())
            return;

        try
        {
            socket.IOControl(SioUdpConnreset, new byte[] { 0, 0, 0, 0 }, null);
        }
        catch
        {
            // Safe fallback if the platform socket provider rejects IOControl
        }
    }

    private static void HandleControlPacket(
        LoomLiteEngine engine,
        ReadOnlySpan<byte> rawPacket64,
        in LH_EventPacket packet,
        Action<string>? activeGameAnnounced)
    {
        var op = (LH_ControlOp)rawPacket64[36]; // offset 0x24

        switch (op)
        {
            case LH_ControlOp.SetActiveGame:
            {
                // Bytes 0x28..0x3F (24 bytes): null-terminated UTF-8 active game ID
                var idBytes = rawPacket64.Slice(40, 24);
                int nullIdx = idBytes.IndexOf((byte)0);
                if (nullIdx >= 0) idBytes = idBytes.Slice(0, nullIdx);

                string gameId = Encoding.UTF8.GetString(idBytes).Trim();
                if (!string.IsNullOrWhiteSpace(gameId))
                {
                    try
                    {
                        activeGameAnnounced?.Invoke(gameId);
                    }
                    catch
                    {
                        // Subscriber errors must never disrupt the ingress loop
                    }
                }
                break;
            }

            case LH_ControlOp.StopByHash:
            {
                if (packet.effect_hash != 0u)
                {
                    engine.StopByHash(packet.effect_hash);
                }
                break;
            }
        }
    }
}
