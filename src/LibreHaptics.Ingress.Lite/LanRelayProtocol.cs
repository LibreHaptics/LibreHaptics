// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using LibreHaptics.Common.ABI;
using LibreHaptics.HAL;
using LibreHaptics.Loom.Envelopes;
using LibreHaptics.Loom.Lite;

namespace LibreHaptics.Ingress.Lite;

/// <summary>
/// Operating mode of the PC-to-Quest LAN Wi-Fi relay.
/// </summary>
public enum LanRelayMode : byte
{
    Disabled = 0,
    Receiver = 1,
    Sender = 2
}

/// <summary>
/// Wire message types for the LibreHaptics LAN relay binary protocol (LHR1).
/// </summary>
public enum LanRelayMessageType : byte
{
    HapticEvent = 1,
    Control = 2,
    HeartbeatPing = 3,
    HeartbeatPong = 4,
    DiscoveryProbe = 5,
    DiscoveryAnnounce = 6
}

/// <summary>
/// Remote control operations propagated from relay sender to receiver.
/// </summary>
public enum LanRelayControlOp : byte
{
    StopByHash = 1,
    StopAllVoices = 2,
    KillSwitch = 3,
    ResetKillSwitch = 4,
    SetActiveGame = 5
}

public readonly record struct LanRelayHapticEvent(
    LH_EventPacket Packet,
    double StartDelayMs,
    EmsFrameParameters? EmsOverride,
    VoiceEnvelopeOverride? EnvelopeOverride,
    string? SourceKey);

public readonly record struct LanRelayControlMessage(
    LanRelayControlOp Op,
    uint EffectHash,
    string? GameId);

public readonly record struct LanRelayPingMessage(
    long TimestampTicks,
    string SenderName);

public readonly record struct LanRelayPongMessage(
    long TimestampTicks,
    bool AuthRejected,
    bool ReceiverKillSwitchActive,
    string ReceiverName,
    string ConnectedDevicesSummary);

public readonly record struct LanRelayDiscoveryProbeMessage(
    uint Nonce,
    ushort ReplyPort);

public readonly record struct LanRelayDiscoveryAnnounceMessage(
    uint Nonce,
    ushort RelayPort,
    bool PinRequired,
    bool IsQuest,
    string DeviceName,
    string ConnectedDevicesSummary);

public sealed record DiscoveredRelayHost(
    string IpAddress,
    int Port,
    string DeviceName,
    string ConnectedDevicesSummary,
    bool IsQuest,
    bool PinRequired,
    double RttMs);

public sealed record LanRelayStatusSnapshot(
    LanRelayMode Mode,
    bool IsRunning,
    bool IsPeerConnected,
    string LocalAddressDisplay,
    int BoundPort,
    string PeerAddress,
    string PeerName,
    string RemoteDevicesSummary,
    double RttMs,
    long SentPackets,
    long ReceivedPackets,
    long AuthRejectedCount,
    bool AuthRejectedByRemote,
    string StatusText);

/// <summary>
/// Binary wire encoder/decoder and HMAC-SHA256 authenticator for the LibreHaptics LAN relay protocol (LHR1).
/// All multi-byte fields use explicit little-endian encoding.
/// </summary>
public static class LanRelayProtocol
{
    public const int DefaultRelayPort = 19801;
    public const int DefaultDiscoveryPort = 19802;
    public const byte ProtocolVersion = 1;
    public const int HeaderSizeBytes = 16;
    public const int AuthTagOffset = 8;
    public const int AuthTagSizeBytes = 8;
    public const int MaxSourceKeyBytes = 48;
    public const int MaxNameBytes = 48;
    public const int MaxDevicesSummaryBytes = 96;
    public const int MaxGameIdBytes = 48;
    public const int MaxPacketBytes = 320;

    private const byte Magic0 = (byte)'L';
    private const byte Magic1 = (byte)'H';
    private const byte Magic2 = (byte)'R';
    private const byte Magic3 = (byte)'1';

    private const byte FlagHasEms = 0x01;
    private const byte FlagHasEnvelope = 0x02;
    private const byte FlagHasSourceKey = 0x04;
    private const byte FlagControlHasGameId = 0x01;
    private const byte FlagPongAuthRejected = 0x01;
    private const byte FlagPongKillSwitchActive = 0x02;
    private const byte FlagAnnouncePinRequired = 0x01;
    private const byte FlagAnnounceIsQuest = 0x02;

    private const int EmsPayloadBytes = 13;
    private const int EnvelopePayloadBytes = 17;

    /// <summary>
    /// Derives the shared HMAC key bytes from the normalized pairing PIN.
    /// </summary>
    public static byte[] ComputeAuthKey(string? pin)
    {
        string normalized = LanNetworkHelper.NormalizePin(pin);
        return Encoding.UTF8.GetBytes("LH-RELAY-V1:" + normalized);
    }

    /// <summary>
    /// Computes the truncated 8-byte HMAC-SHA256 authentication tag over header[0..8] + payload.
    /// </summary>
    public static void ComputeAuthTag(
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> headerFirst8,
        ReadOnlySpan<byte> payload,
        Span<byte> dest8)
    {
        if (dest8.Length < AuthTagSizeBytes)
            throw new ArgumentException("Destination tag buffer must be at least 8 bytes.", nameof(dest8));

        int totalLen = headerFirst8.Length + payload.Length;
        Span<byte> mac = stackalloc byte[32];

        if (totalLen <= MaxPacketBytes)
        {
            Span<byte> combined = stackalloc byte[totalLen];
            headerFirst8.CopyTo(combined);
            payload.CopyTo(combined[headerFirst8.Length..]);
            HMACSHA256.HashData(key, combined, mac);
        }
        else
        {
            using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
            hmac.AppendData(headerFirst8);
            hmac.AppendData(payload);
            hmac.GetHashAndReset(mac);
        }

        mac[..AuthTagSizeBytes].CopyTo(dest8);
    }

    /// <summary>
    /// Verifies an 8-byte HMAC tag in constant time.
    /// </summary>
    public static bool VerifyAuthTag(
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> headerFirst8,
        ReadOnlySpan<byte> payload,
        ReadOnlySpan<byte> receivedTag8)
    {
        if (receivedTag8.Length != AuthTagSizeBytes)
            return false;

        Span<byte> expected = stackalloc byte[AuthTagSizeBytes];
        ComputeAuthTag(key, headerFirst8, payload, expected);
        return CryptographicOperations.FixedTimeEquals(expected, receivedTag8);
    }

    public static bool TryDecodeHeader(
        ReadOnlySpan<byte> datagram,
        out LanRelayMessageType type,
        out byte flags,
        out ReadOnlySpan<byte> authTag8,
        out ReadOnlySpan<byte> payload)
    {
        type = default;
        flags = 0;
        authTag8 = ReadOnlySpan<byte>.Empty;
        payload = ReadOnlySpan<byte>.Empty;

        if (datagram.Length < HeaderSizeBytes)
            return false;

        if (datagram[0] != Magic0 || datagram[1] != Magic1 || datagram[2] != Magic2 || datagram[3] != Magic3)
            return false;

        if (datagram[4] != ProtocolVersion)
            return false;

        byte rawType = datagram[5];
        if (rawType is < (byte)LanRelayMessageType.HapticEvent or > (byte)LanRelayMessageType.DiscoveryAnnounce)
            return false;

        type = (LanRelayMessageType)rawType;
        flags = datagram[6];
        authTag8 = datagram.Slice(AuthTagOffset, AuthTagSizeBytes);
        payload = datagram[HeaderSizeBytes..];
        return true;
    }

    public static bool TryVerifyAuthenticatedDatagram(ReadOnlySpan<byte> datagram, ReadOnlySpan<byte> authKey)
    {
        if (datagram.Length < HeaderSizeBytes)
            return false;

        return VerifyAuthTag(
            authKey,
            datagram[..8],
            datagram[HeaderSizeBytes..],
            datagram.Slice(AuthTagOffset, AuthTagSizeBytes));
    }

    public static int EncodeHapticEvent(
        Span<byte> buffer,
        ReadOnlySpan<byte> authKey,
        in LH_EventPacket packet,
        double startDelayMs,
        EmsFrameParameters? emsOverride,
        VoiceEnvelopeOverride? envelopeOverride,
        string? sourceKey)
    {
        byte flags = 0;
        if (emsOverride.HasValue) flags |= FlagHasEms;
        if (envelopeOverride.HasValue) flags |= FlagHasEnvelope;

        Span<byte> keyUtf8 = stackalloc byte[MaxSourceKeyBytes];
        int keyLen = EncodeUtf8Truncated(sourceKey, keyUtf8);
        if (keyLen > 0) flags |= FlagHasSourceKey;

        int offset = HeaderSizeBytes;
        LH_EventPacket wirePacket = packet;
        wirePacket.target_display_time_ns = 0;
        MemoryMarshal.Write(buffer.Slice(offset, LH_EventPacket.PacketSizeBytes), in wirePacket);
        offset += LH_EventPacket.PacketSizeBytes;

        float safeDelay = double.IsFinite(startDelayMs)
            ? (float)Math.Clamp(startDelayMs, 0.0, 30_000.0)
            : 0f;
        BinaryPrimitives.WriteSingleLittleEndian(buffer.Slice(offset, 4), safeDelay);
        offset += 4;

        if (emsOverride is { } ems)
        {
            BinaryPrimitives.WriteSingleLittleEndian(buffer.Slice(offset, 4), ems.MaxCurrentMa);
            BinaryPrimitives.WriteSingleLittleEndian(buffer.Slice(offset + 4, 4), ems.FrequencyHz);
            BinaryPrimitives.WriteSingleLittleEndian(buffer.Slice(offset + 8, 4), ems.PulseWidthUs);
            buffer[offset + 12] = ems.Enabled ? (byte)1 : (byte)0;
            offset += EmsPayloadBytes;
        }

        if (envelopeOverride is { } env)
        {
            BinaryPrimitives.WriteSingleLittleEndian(buffer.Slice(offset, 4), env.AttackMs);
            BinaryPrimitives.WriteSingleLittleEndian(buffer.Slice(offset + 4, 4), env.DecayMs);
            BinaryPrimitives.WriteSingleLittleEndian(buffer.Slice(offset + 8, 4), env.SustainLevel);
            BinaryPrimitives.WriteSingleLittleEndian(buffer.Slice(offset + 12, 4), env.ReleaseMs);
            buffer[offset + 16] = (byte)env.CurveType;
            offset += EnvelopePayloadBytes;
        }

        if (keyLen > 0)
        {
            buffer[offset++] = (byte)keyLen;
            keyUtf8[..keyLen].CopyTo(buffer.Slice(offset, keyLen));
            offset += keyLen;
        }

        WriteHeader(buffer, LanRelayMessageType.HapticEvent, flags, authKey, authenticated: true, payloadLength: offset - HeaderSizeBytes);
        return offset;
    }

    public static bool TryDecodeHapticEvent(byte flags, ReadOnlySpan<byte> payload, out LanRelayHapticEvent evt)
    {
        evt = default;
        if (payload.Length < LH_EventPacket.PacketSizeBytes + 4)
            return false;

        int offset = 0;
        LH_EventPacket packet = MemoryMarshal.Read<LH_EventPacket>(payload.Slice(offset, LH_EventPacket.PacketSizeBytes));
        packet.target_display_time_ns = 0;
        offset += LH_EventPacket.PacketSizeBytes;

        float delay = BinaryPrimitives.ReadSingleLittleEndian(payload.Slice(offset, 4));
        offset += 4;
        if (!float.IsFinite(delay) || delay < 0f || delay > 30_000f)
            return false;

        EmsFrameParameters? emsOverride = null;
        if ((flags & FlagHasEms) != 0)
        {
            if (payload.Length - offset < EmsPayloadBytes)
                return false;

            float ma = BinaryPrimitives.ReadSingleLittleEndian(payload.Slice(offset, 4));
            float hz = BinaryPrimitives.ReadSingleLittleEndian(payload.Slice(offset + 4, 4));
            float pw = BinaryPrimitives.ReadSingleLittleEndian(payload.Slice(offset + 8, 4));
            byte enabledByte = payload[offset + 12];
            offset += EmsPayloadBytes;

            if (!float.IsFinite(ma) || !float.IsFinite(hz) || !float.IsFinite(pw) || enabledByte > 1)
                return false;

            emsOverride = new EmsFrameParameters(ma, hz, pw, enabledByte == 1);
        }

        VoiceEnvelopeOverride? envOverride = null;
        if ((flags & FlagHasEnvelope) != 0)
        {
            if (payload.Length - offset < EnvelopePayloadBytes)
                return false;

            float atk = BinaryPrimitives.ReadSingleLittleEndian(payload.Slice(offset, 4));
            float dec = BinaryPrimitives.ReadSingleLittleEndian(payload.Slice(offset + 4, 4));
            float sus = BinaryPrimitives.ReadSingleLittleEndian(payload.Slice(offset + 8, 4));
            float rel = BinaryPrimitives.ReadSingleLittleEndian(payload.Slice(offset + 12, 4));
            byte rawCurve = payload[offset + 16];
            offset += EnvelopePayloadBytes;

            if (!float.IsFinite(atk) || !float.IsFinite(dec) || !float.IsFinite(sus) || !float.IsFinite(rel))
                return false;

            var curve = (EnvelopeCurveType)rawCurve;
            if (!Enum.IsDefined(curve))
                return false;

            envOverride = new VoiceEnvelopeOverride(atk, dec, sus, rel, curve);
        }

        string? sourceKey = null;
        if ((flags & FlagHasSourceKey) != 0)
        {
            if (!TryReadLengthPrefixedUtf8(payload, ref offset, MaxSourceKeyBytes, out sourceKey))
                return false;
        }

        evt = new LanRelayHapticEvent(packet, delay, emsOverride, envOverride, sourceKey);
        return true;
    }

    public static int EncodeControl(
        Span<byte> buffer,
        ReadOnlySpan<byte> authKey,
        LanRelayControlOp op,
        uint effectHash = 0u,
        string? gameId = null)
    {
        Span<byte> gameUtf8 = stackalloc byte[MaxGameIdBytes];
        int gameLen = EncodeUtf8Truncated(gameId, gameUtf8);
        byte flags = gameLen > 0 ? FlagControlHasGameId : (byte)0;

        int offset = HeaderSizeBytes;
        buffer[offset++] = (byte)op;
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.Slice(offset, 4), effectHash);
        offset += 4;

        if (gameLen > 0)
        {
            buffer[offset++] = (byte)gameLen;
            gameUtf8[..gameLen].CopyTo(buffer.Slice(offset, gameLen));
            offset += gameLen;
        }

        WriteHeader(buffer, LanRelayMessageType.Control, flags, authKey, authenticated: true, payloadLength: offset - HeaderSizeBytes);
        return offset;
    }

    public static bool TryDecodeControl(byte flags, ReadOnlySpan<byte> payload, out LanRelayControlMessage msg)
    {
        msg = default;
        if (payload.Length < 5)
            return false;

        var op = (LanRelayControlOp)payload[0];
        if (!Enum.IsDefined(op))
            return false;

        uint effectHash = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(1, 4));
        int offset = 5;
        string? gameId = null;

        if ((flags & FlagControlHasGameId) != 0)
        {
            if (!TryReadLengthPrefixedUtf8(payload, ref offset, MaxGameIdBytes, out gameId))
                return false;
        }

        msg = new LanRelayControlMessage(op, effectHash, gameId);
        return true;
    }

    public static int EncodeHeartbeatPing(
        Span<byte> buffer,
        ReadOnlySpan<byte> authKey,
        long timestampTicks,
        string? senderName)
    {
        Span<byte> nameUtf8 = stackalloc byte[MaxNameBytes];
        int nameLen = EncodeUtf8Truncated(senderName, nameUtf8);

        int offset = HeaderSizeBytes;
        BinaryPrimitives.WriteInt64LittleEndian(buffer.Slice(offset, 8), timestampTicks);
        offset += 8;
        buffer[offset++] = (byte)nameLen;
        if (nameLen > 0)
        {
            nameUtf8[..nameLen].CopyTo(buffer.Slice(offset, nameLen));
            offset += nameLen;
        }

        WriteHeader(buffer, LanRelayMessageType.HeartbeatPing, 0, authKey, authenticated: true, payloadLength: offset - HeaderSizeBytes);
        return offset;
    }

    public static bool TryDecodeHeartbeatPing(ReadOnlySpan<byte> payload, out LanRelayPingMessage msg)
    {
        msg = default;
        if (payload.Length < 9)
            return false;

        long ticks = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(0, 8));
        int offset = 8;
        if (!TryReadLengthPrefixedUtf8(payload, ref offset, MaxNameBytes, out string? name))
            return false;

        msg = new LanRelayPingMessage(ticks, name ?? string.Empty);
        return true;
    }

    public static int EncodeHeartbeatPong(
        Span<byte> buffer,
        ReadOnlySpan<byte> authKey,
        long timestampTicks,
        bool authRejected,
        bool receiverKillSwitchActive,
        string? receiverName,
        string? connectedDevicesSummary)
    {
        byte flags = 0;
        if (authRejected) flags |= FlagPongAuthRejected;
        if (receiverKillSwitchActive) flags |= FlagPongKillSwitchActive;

        Span<byte> nameUtf8 = stackalloc byte[MaxNameBytes];
        int nameLen = EncodeUtf8Truncated(receiverName, nameUtf8);

        Span<byte> devicesUtf8 = stackalloc byte[MaxDevicesSummaryBytes];
        int devLen = EncodeUtf8Truncated(authRejected ? string.Empty : connectedDevicesSummary, devicesUtf8);

        int offset = HeaderSizeBytes;
        BinaryPrimitives.WriteInt64LittleEndian(buffer.Slice(offset, 8), timestampTicks);
        offset += 8;

        buffer[offset++] = (byte)nameLen;
        if (nameLen > 0)
        {
            nameUtf8[..nameLen].CopyTo(buffer.Slice(offset, nameLen));
            offset += nameLen;
        }

        buffer[offset++] = (byte)devLen;
        if (devLen > 0)
        {
            devicesUtf8[..devLen].CopyTo(buffer.Slice(offset, devLen));
            offset += devLen;
        }

        WriteHeader(buffer, LanRelayMessageType.HeartbeatPong, flags, authKey, authenticated: !authRejected, payloadLength: offset - HeaderSizeBytes);
        return offset;
    }

    public static bool TryDecodeHeartbeatPong(byte flags, ReadOnlySpan<byte> payload, out LanRelayPongMessage msg)
    {
        msg = default;
        if (payload.Length < 10)
            return false;

        long ticks = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(0, 8));
        int offset = 8;
        if (!TryReadLengthPrefixedUtf8(payload, ref offset, MaxNameBytes, out string? name))
            return false;
        if (!TryReadLengthPrefixedUtf8(payload, ref offset, MaxDevicesSummaryBytes, out string? devices))
            return false;

        msg = new LanRelayPongMessage(
            ticks,
            AuthRejected: (flags & FlagPongAuthRejected) != 0,
            ReceiverKillSwitchActive: (flags & FlagPongKillSwitchActive) != 0,
            ReceiverName: name ?? string.Empty,
            ConnectedDevicesSummary: devices ?? string.Empty);
        return true;
    }

    public static int EncodeDiscoveryProbe(Span<byte> buffer, uint nonce, ushort replyPort)
    {
        int offset = HeaderSizeBytes;
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.Slice(offset, 4), nonce);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.Slice(offset + 4, 2), replyPort);
        offset += 6;

        WriteHeader(buffer, LanRelayMessageType.DiscoveryProbe, 0, ReadOnlySpan<byte>.Empty, authenticated: false, payloadLength: offset - HeaderSizeBytes);
        return offset;
    }

    public static bool TryDecodeDiscoveryProbe(ReadOnlySpan<byte> payload, out LanRelayDiscoveryProbeMessage msg)
    {
        msg = default;
        if (payload.Length < 6)
            return false;

        uint nonce = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
        ushort replyPort = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(4, 2));
        msg = new LanRelayDiscoveryProbeMessage(nonce, replyPort);
        return true;
    }

    public static int EncodeDiscoveryAnnounce(
        Span<byte> buffer,
        uint nonce,
        ushort relayPort,
        bool pinRequired,
        bool isQuest,
        string? deviceName,
        string? connectedDevicesSummary)
    {
        byte flags = 0;
        if (pinRequired) flags |= FlagAnnouncePinRequired;
        if (isQuest) flags |= FlagAnnounceIsQuest;

        Span<byte> nameUtf8 = stackalloc byte[MaxNameBytes];
        int nameLen = EncodeUtf8Truncated(deviceName, nameUtf8);

        Span<byte> devicesUtf8 = stackalloc byte[MaxDevicesSummaryBytes];
        int devLen = EncodeUtf8Truncated(connectedDevicesSummary, devicesUtf8);

        int offset = HeaderSizeBytes;
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.Slice(offset, 4), nonce);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.Slice(offset + 4, 2), relayPort);
        offset += 6;

        buffer[offset++] = (byte)nameLen;
        if (nameLen > 0)
        {
            nameUtf8[..nameLen].CopyTo(buffer.Slice(offset, nameLen));
            offset += nameLen;
        }

        buffer[offset++] = (byte)devLen;
        if (devLen > 0)
        {
            devicesUtf8[..devLen].CopyTo(buffer.Slice(offset, devLen));
            offset += devLen;
        }

        WriteHeader(buffer, LanRelayMessageType.DiscoveryAnnounce, flags, ReadOnlySpan<byte>.Empty, authenticated: false, payloadLength: offset - HeaderSizeBytes);
        return offset;
    }

    public static bool TryDecodeDiscoveryAnnounce(byte flags, ReadOnlySpan<byte> payload, out LanRelayDiscoveryAnnounceMessage msg)
    {
        msg = default;
        if (payload.Length < 8)
            return false;

        uint nonce = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
        ushort relayPort = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(4, 2));
        int offset = 6;
        if (!TryReadLengthPrefixedUtf8(payload, ref offset, MaxNameBytes, out string? name))
            return false;
        if (!TryReadLengthPrefixedUtf8(payload, ref offset, MaxDevicesSummaryBytes, out string? devices))
            return false;

        msg = new LanRelayDiscoveryAnnounceMessage(
            nonce,
            relayPort,
            PinRequired: (flags & FlagAnnouncePinRequired) != 0,
            IsQuest: (flags & FlagAnnounceIsQuest) != 0,
            DeviceName: name ?? string.Empty,
            ConnectedDevicesSummary: devices ?? string.Empty);
        return true;
    }

    private static void WriteHeader(
        Span<byte> buffer,
        LanRelayMessageType type,
        byte flags,
        ReadOnlySpan<byte> authKey,
        bool authenticated,
        int payloadLength)
    {
        buffer[0] = Magic0;
        buffer[1] = Magic1;
        buffer[2] = Magic2;
        buffer[3] = Magic3;
        buffer[4] = ProtocolVersion;
        buffer[5] = (byte)type;
        buffer[6] = flags;
        buffer[7] = 0;

        Span<byte> tagSlice = buffer.Slice(AuthTagOffset, AuthTagSizeBytes);
        if (authenticated)
        {
            ComputeAuthTag(authKey, buffer[..8], buffer.Slice(HeaderSizeBytes, payloadLength), tagSlice);
        }
        else
        {
            tagSlice.Clear();
        }
    }

    private static int EncodeUtf8Truncated(string? text, Span<byte> dest)
    {
        if (string.IsNullOrEmpty(text) || dest.Length == 0)
            return 0;

        string trimmed = text.Trim();
        if (trimmed.Length == 0)
            return 0;

        int maxBytes = dest.Length;
        int charLen = Math.Min(trimmed.Length, maxBytes);
        while (charLen > 0)
        {
            // Avoid splitting a UTF-16 surrogate pair
            if (charLen < trimmed.Length && char.IsHighSurrogate(trimmed[charLen - 1]))
            {
                charLen--;
                continue;
            }

            int byteCount = Encoding.UTF8.GetByteCount(trimmed.AsSpan(0, charLen));
            if (byteCount <= maxBytes)
            {
                return Encoding.UTF8.GetBytes(trimmed.AsSpan(0, charLen), dest);
            }

            charLen--;
        }

        return 0;
    }

    private static bool TryReadLengthPrefixedUtf8(
        ReadOnlySpan<byte> payload,
        ref int offset,
        int maxBytes,
        out string? result)
    {
        result = null;
        if (offset >= payload.Length)
            return false;

        int len = payload[offset++];
        if (len > maxBytes || payload.Length - offset < len)
            return false;

        result = len == 0 ? string.Empty : Encoding.UTF8.GetString(payload.Slice(offset, len));
        offset += len;
        return true;
    }
}
