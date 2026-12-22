// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using LibreHaptics.Common.ABI;

namespace LibreHaptics.Creator.Core.IPC
{
    public interface IHapticFeedbackDispatcher : IDisposable
    {
        bool IsConnected { get; }
        string ChannelName { get; }
        bool TryConnect();
        bool SendPacket(in LH_EventPacket packet);
        void EmergencyStop();
    }

    /// <summary>
    /// 128 KB Shared Memory IPC client conforming to the ABI v1.1 contract.
    /// Creator-First design: safe no-op when Core Daemon is not running.
    /// 128 KB layout: [0..255] LH_IPCHeader, [256..65535] SPSC ring (default 1020 x 64 B),
    /// [0x10000..0x1FEFF] PCM Track B buffer, [0x1FF00..0x1FFFF] LH_DeviceTelemetry.
    /// </summary>
    public sealed class SafeHapticIpcClient : IHapticFeedbackDispatcher
    {
        public const string WindowsChannelName = LH_IpcConstants.WindowsChannelName;
        public const string PosixChannelName = LH_IpcConstants.PosixChannelName;

        /// <summary>
        /// Dedicated FNV-1a effect hash reserved for Creator/MCP live preview so repeated frames
        /// replace the active voice via <see cref="LH_Flags.ReplaceByHash"/> and Stop/Kill-Switch
        /// cancel it immediately via <see cref="LH_Flags.StopByHash"/> without Player ABI changes.
        /// </summary>
        public static readonly uint CreatorPreviewEffectHash = LH_EffectHash.ComputeFnv1a32("__lh_creator_live_preview__");

        private const int MaxTrackedActiveHashes = 64;

        /// <summary>
        /// Computes a deterministic per-layer FNV-1a preview hash isolated from game effect IDs.
        /// </summary>
        public static uint ComputePreviewLayerHash(string? layerId) =>
            string.IsNullOrWhiteSpace(layerId)
                ? CreatorPreviewEffectHash
                : LH_EffectHash.ComputeFnv1a32($"__lh_creator_preview__:{layerId.Trim()}");

        private readonly string? _customShmFilePath;
        private MemoryMappedFile? _mmf;
        private MemoryMappedViewAccessor? _accessor;
        private readonly object _lock = new();
        private readonly System.Collections.Generic.HashSet<uint> _activeEffectHashes = new();
        private uint _ringCapacity = LH_IpcConstants.DefaultRingCapacity;
        private uint _sequence;
        private long _droppedPackets;
        private bool _disposed;

        public SafeHapticIpcClient(string? customShmFilePath = null)
        {
            _customShmFilePath = customShmFilePath;
        }

        public bool IsConnected { get; private set; }
        public long DroppedPackets => Interlocked.Read(ref _droppedPackets);

        /// <summary>
        /// Builds a 64-byte <see cref="LH_ControlOp.SetActiveGame"/> control packet ready for SHM/UDP dispatch.
        /// </summary>
        public static LH_EventPacket CreateSetActiveGamePacket(string gameId)
        {
            byte[] bytes = LH_EventPacket.CreateSetActiveGameControlBytes(gameId);
            return MemoryMarshal.Read<LH_EventPacket>(bytes);
        }

        public string ChannelName
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(_customShmFilePath))
                    return _customShmFilePath!;
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                    return WindowsChannelName;
                string? envPath = Environment.GetEnvironmentVariable("LH_SHM_PATH");
                return !string.IsNullOrWhiteSpace(envPath)
                    ? Path.GetFullPath(envPath.Trim())
                    : PosixChannelName;
            }
        }

        public uint NextSequence => _sequence;

        private string ResolvePosixBackingPath()
        {
            string? envPath = Environment.GetEnvironmentVariable("LH_SHM_PATH");
            return !string.IsNullOrWhiteSpace(envPath)
                ? Path.GetFullPath(envPath.Trim())
                : Path.Combine("/dev/shm", LH_IpcConstants.PosixShmFileName);
        }

        public bool TryConnect()
        {
            lock (_lock)
            {
                if (_disposed) return false;
                if (IsConnected && _accessor != null) return true;

                FileStream? fileStream = null;
                try
                {
                    if (!string.IsNullOrWhiteSpace(_customShmFilePath))
                    {
                        if (!File.Exists(_customShmFilePath))
                        {
                            IsConnected = false;
                            return false;
                        }

                        fileStream = new FileStream(_customShmFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
                        if (fileStream.Length < LH_IpcConstants.TotalMemorySize)
                        {
                            fileStream.Dispose();
                            IsConnected = false;
                            return false;
                        }

                        _mmf = MemoryMappedFile.CreateFromFile(
                            fileStream,
                            mapName: null,
                            capacity: LH_IpcConstants.TotalMemorySize,
                            MemoryMappedFileAccess.ReadWrite,
                            HandleInheritability.None,
                            leaveOpen: false);
                        fileStream = null; // ownership transferred to _mmf
                    }
                    else if (OperatingSystem.IsWindows())
                    {
                        _mmf = MemoryMappedFile.OpenExisting(WindowsChannelName, MemoryMappedFileRights.ReadWrite);
                    }
                    else
                    {
                        string shmPath = ResolvePosixBackingPath();
                        if (!File.Exists(shmPath))
                        {
                            IsConnected = false;
                            return false;
                        }

                        fileStream = new FileStream(shmPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
                        if (fileStream.Length < LH_IpcConstants.TotalMemorySize)
                        {
                            fileStream.Dispose();
                            IsConnected = false;
                            return false;
                        }

                        _mmf = MemoryMappedFile.CreateFromFile(
                            fileStream,
                            mapName: null,
                            capacity: LH_IpcConstants.TotalMemorySize,
                            MemoryMappedFileAccess.ReadWrite,
                            HandleInheritability.None,
                            leaveOpen: false);
                        fileStream = null;
                    }

                    _accessor = _mmf.CreateViewAccessor(0, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.ReadWrite);

                    // Verify LH_IPCHeader before allowing writes (never overwrite an invalid segment)
                    _accessor.Read(0, out LH_IPCHeader header);
                    long maxRingBytes = LH_IpcConstants.PcmBufferOffset - LH_IpcConstants.RingOffset;
                    bool isValidHeader =
                        header.magic_signature == LH_IpcConstants.MagicSignature &&
                        header.ring_capacity > 0 &&
                        (long)header.ring_capacity * LH_EventPacket.PacketSizeBytes <= maxRingBytes;

                    if (!isValidHeader)
                    {
                        IsConnected = false;
                        CleanupResources();
                        return false;
                    }

                    _ringCapacity = header.ring_capacity;
                    IsConnected = true;
                    return true;
                }
                catch
                {
                    try { fileStream?.Dispose(); } catch { }
                    IsConnected = false;
                    CleanupResources();
                    return false;
                }
            }
        }

        public bool SendPacket(in LH_EventPacket packet)
        {
            if (!IsConnected || _accessor == null)
            {
                return false;
            }

            lock (_lock)
            {
                if (!IsConnected || _accessor == null || _disposed)
                {
                    return false;
                }

                try
                {
                    var packetCopy = packet;
                    if (packetCopy.sequence_id == 0)
                    {
                        packetCopy.sequence_id = Interlocked.Increment(ref _sequence);
                    }

                    bool ok = WritePacketSpscUnsafe(in packetCopy, out bool headerInvalidated);
                    if (headerInvalidated)
                    {
                        Interlocked.Increment(ref _droppedPackets);
                        IsConnected = false;
                        CleanupResources();
                        return false;
                    }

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
                catch
                {
                    Interlocked.Increment(ref _droppedPackets);
                    IsConnected = false;
                    CleanupResources();
                    return false;
                }
            }
        }

        /// <summary>
        /// SPSC store-release ordering preventing torn reads on the 1000 Hz consumer:
        /// 1) Re-validate magic_signature at offset 4 (disconnect if consumer invalidated the segment),
        /// 2) Check ring_head (offset 8) vs ring_tail (offset 12); drop and increment dropped_packets (offset 20) if full,
        /// 3) Write full 64 B at 256 + (head % ring_capacity) * 64,
        /// 4) Thread.MemoryBarrier(),
        /// 5) Publish head + 1 to ring_head (Volatile.Write).
        /// </summary>
        private unsafe bool WritePacketSpscUnsafe(in LH_EventPacket packetCopy, out bool headerInvalidated)
        {
            headerInvalidated = false;
            if (_accessor == null) return false;

            byte* basePtr = null;
            _accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref basePtr);
            try
            {
                if (basePtr == null) return false;
                byte* ptr = basePtr + _accessor.PointerOffset;

                uint magic = Volatile.Read(ref Unsafe.AsRef<uint>(ptr + 4));
                if (magic != LH_IpcConstants.MagicSignature)
                {
                    headerInvalidated = true;
                    return false;
                }

                ref uint ringHeadRef = ref Unsafe.AsRef<uint>(ptr + 8);
                ref uint ringTailRef = ref Unsafe.AsRef<uint>(ptr + 12);
                uint currentHead = Volatile.Read(ref ringHeadRef);
                uint currentTail = Volatile.Read(ref ringTailRef);

                if (unchecked(currentHead - currentTail) >= _ringCapacity)
                {
                    ref uint droppedRef = ref Unsafe.AsRef<uint>(ptr + 20);
                    Volatile.Write(ref droppedRef, unchecked(Volatile.Read(ref droppedRef) + 1u));
                    Interlocked.Increment(ref _droppedPackets);
                    return false;
                }

                uint slot = currentHead % _ringCapacity;
                long packetOffset = LH_IpcConstants.RingOffset + (long)slot * LH_EventPacket.PacketSizeBytes;

                Unsafe.WriteUnaligned(ptr + packetOffset, packetCopy);
                Thread.MemoryBarrier();
                Volatile.Write(ref ringHeadRef, unchecked(currentHead + 1u));
                return true;
            }
            finally
            {
                if (basePtr != null)
                {
                    _accessor.SafeMemoryMappedViewHandle.ReleasePointer();
                }
            }
        }

        /// <summary>
        /// Reads compositor feedback telemetry from offset 0x1FF00 (256 B).
        /// Disconnects if the segment header magic signature has been invalidated.
        /// </summary>
        public bool TryGetTelemetry(out LH_DeviceTelemetry telemetry)
        {
            telemetry = default;
            if (!IsConnected || _accessor == null) return false;

            lock (_lock)
            {
                if (!IsConnected || _accessor == null || _disposed) return false;
                try
                {
                    uint magic = _accessor.ReadUInt32(4);
                    if (magic != LH_IpcConstants.MagicSignature)
                    {
                        IsConnected = false;
                        CleanupResources();
                        return false;
                    }

                    _accessor.Read(LH_IpcConstants.TelemetryOffset, out telemetry);
                    return true;
                }
                catch
                {
                    telemetry = default;
                    IsConnected = false;
                    CleanupResources();
                    return false;
                }
            }
        }

        /// <summary>
        /// Emergency Kill-Switch: cancels all active and queued Creator preview voices (including every
        /// tracked per-layer non-zero effect hash sent through this client) via ABI v1.1 <see cref="LH_Flags.StopByHash"/>.
        /// </summary>
        public void EmergencyStop()
        {
            uint[] snapshot;
            lock (_lock)
            {
                if (!IsConnected || _accessor == null || _disposed) return;
                snapshot = _activeEffectHashes.Count > 0
                    ? new uint[_activeEffectHashes.Count]
                    : Array.Empty<uint>();
                if (snapshot.Length > 0)
                {
                    _activeEffectHashes.CopyTo(snapshot);
                    _activeEffectHashes.Clear();
                }
            }

            var stopPreview = LH_EventPacket.CreateStopByHash(CreatorPreviewEffectHash, asControlPacket: false);
            SendPacket(in stopPreview);

            for (int i = 0; i < snapshot.Length; i++)
            {
                uint hash = snapshot[i];
                if (hash != 0u && hash != CreatorPreviewEffectHash)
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
                CleanupResources();
            }
        }

        private void CleanupResources()
        {
            try { _accessor?.Dispose(); } catch { }
            _accessor = null;
            try { _mmf?.Dispose(); } catch { }
            _mmf = null;
        }
    }
}
