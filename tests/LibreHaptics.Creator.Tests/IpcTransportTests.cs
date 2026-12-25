// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Runtime.InteropServices;
using LibreHaptics.Common.ABI;
using LibreHaptics.Creator.App.ViewModels;
using LibreHaptics.Creator.Core.IPC;
using Xunit;

namespace LibreHaptics.Tests
{
    public sealed class IpcTransportTests
    {
        [Fact]
        public void SafeHapticIpcClient_128KBShm_RejectsInvalidMagicWithoutOverwriting()
        {
            string shmFile = Path.Combine(Path.GetTempPath(), $"lh_shm_bad_{Guid.NewGuid():N}.bin");
            try
            {
                using (var fs = new FileStream(shmFile, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite))
                {
                    fs.SetLength(LH_IpcConstants.TotalMemorySize);
                    fs.Write(BitConverter.GetBytes(0xDEADBEEFu));
                    fs.Write(BitConverter.GetBytes(0x12345678u)); // invalid signature
                }

                using var client = new SafeHapticIpcClient(shmFile);
                Assert.False(client.TryConnect());
                Assert.False(client.IsConnected);

                // Header must remain untouched
                byte[] headerBytes = new byte[8];
                using (var fs = new FileStream(shmFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    Assert.Equal(8, fs.Read(headerBytes, 0, 8));
                }
                Assert.Equal(0xDEADBEEFu, BitConverter.ToUInt32(headerBytes, 0));
                Assert.Equal(0x12345678u, BitConverter.ToUInt32(headerBytes, 4));
            }
            finally
            {
                if (File.Exists(shmFile)) File.Delete(shmFile);
            }
        }

        [Fact]
        public void SafeHapticIpcClient_128KBShm_WritesRingAtOffset256_IncrementsHead_ReadsTelemetry()
        {
            string shmFile = Path.Combine(Path.GetTempPath(), $"lh_shm_ok_{Guid.NewGuid():N}.bin");
            try
            {
                // Prepare a mock 128 KB SHM segment with 'LOOM' header and telemetry at 0x1FF00
                using (var fs = new FileStream(shmFile, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite))
                {
                    fs.SetLength(LH_IpcConstants.TotalMemorySize);
                    using var mmf = MemoryMappedFile.CreateFromFile(fs, null, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
                    using var accessor = mmf.CreateViewAccessor(0, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.ReadWrite);

                    var header = new LH_IPCHeader
                    {
                        protocol_version = LH_IpcConstants.ProtocolVersion,
                        magic_signature = LH_IpcConstants.MagicSignature,
                        ring_head = 0,
                        ring_tail = 0,
                        ring_capacity = LH_IpcConstants.DefaultRingCapacity,
                        dropped_packets = 0,
                        pcm_write_head = 0
                    };
                    accessor.Write(0, ref header);

                    var telemetry = new LH_DeviceTelemetry
                    {
                        compositor_version = 0x00010100u,
                        active_hardware_mask = 0x00000005u,
                        mixer_saturation_pct = 42,
                        thermal_throttle_pct = 3,
                        battery_charge_pct = 87,
                        active_actuator_count = 40,
                        measured_ipc_latency_us = 18.5f,
                        estimated_output_latency_ms = 6.25f
                    };
                    accessor.Write(LH_IpcConstants.TelemetryOffset, ref telemetry);
                }

                using var client = new SafeHapticIpcClient(shmFile);
                Assert.True(client.TryConnect());
                Assert.True(client.IsConnected);

                var sentPacket = LH_EventPacket.CreateKinetic(
                    new Vector3(0.25f, 0.50f, 1.0f),
                    energy: 0.90f,
                    sharpness: 0.75f,
                    baseFreqHz: 185f,
                    decayMs: 65f,
                    spreadRadius: 2.15f,
                    bus: LH_BusID.UiFeedback,
                    zone: LH_ZoneHint.Torso,
                    flags: LH_Flags.BypassLimiter | LH_Flags.SuppressEms);

                Assert.True(client.SendPacket(in sentPacket));

                // Verify raw segment: header untouched, ring_head == 1, packet at offset 256 + 0
                using (var fs = new FileStream(shmFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var mmf = MemoryMappedFile.CreateFromFile(fs, null, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true))
                using (var accessor = mmf.CreateViewAccessor(0, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.Read))
                {
                    accessor.Read(0, out LH_IPCHeader afterHeader);
                    Assert.Equal(LH_IpcConstants.ProtocolVersion, afterHeader.protocol_version);
                    Assert.Equal(LH_IpcConstants.MagicSignature, afterHeader.magic_signature);
                    Assert.Equal(1u, afterHeader.ring_head);
                    Assert.Equal(0u, afterHeader.ring_tail);
                    Assert.Equal((uint)LH_IpcConstants.DefaultRingCapacity, afterHeader.ring_capacity);

                    accessor.Read(LH_IpcConstants.RingOffset, out LH_EventPacket storedPacket);
                    Assert.Equal(1u, storedPacket.sequence_id);
                    Assert.Equal(LH_BusID.UiFeedback, storedPacket.bus_id);
                    Assert.Equal(LH_Flags.BypassLimiter | LH_Flags.SuppressEms, storedPacket.flags);
                    Assert.Equal(0.25f, storedPacket.entry_pos_x, 3);
                    Assert.Equal(2.15f, storedPacket.spread_radius, 3);
                    Assert.Equal(0.90f, storedPacket.energy, 3);
                }

                // Read telemetry from 0x1FF00
                Assert.True(client.TryGetTelemetry(out var readTel));
                Assert.Equal(0x00010100u, readTel.compositor_version);
                Assert.Equal(0x00000005u, readTel.active_hardware_mask);
                Assert.Equal((byte)42, readTel.mixer_saturation_pct);
                Assert.Equal((byte)87, readTel.battery_charge_pct);
                Assert.Equal((byte)40, readTel.active_actuator_count);
                Assert.Equal(18.5f, readTel.measured_ipc_latency_us, 2);
                Assert.Equal(6.25f, readTel.estimated_output_latency_ms, 2);
            }
            finally
            {
                if (File.Exists(shmFile)) File.Delete(shmFile);
            }
        }

        [Fact]
        public void UdpHapticFeedbackDispatcher_Loopback_DeliversExact64ByteLittleEndianPacket()
        {
            using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            receiver.Client.ReceiveTimeout = 2000;
            int boundPort = ((IPEndPoint)receiver.Client.LocalEndPoint!).Port;

            using var sender = new UdpHapticFeedbackDispatcher("127.0.0.1", boundPort);
            Assert.True(sender.TryConnect());
            Assert.True(sender.IsConnected);

            var packet = LH_EventPacket.CreateKinetic(
                new Vector3(-1.40f, 0.35f, 0.25f),
                energy: 0.77f,
                sharpness: 0.65f,
                baseFreqHz: 90f,
                decayMs: 80f,
                spreadRadius: 1.50f,
                bus: LH_BusID.UiFeedback,
                zone: LH_ZoneHint.ArmLeft,
                flags: LH_Flags.BypassLimiter | LH_Flags.PreferEms);

            Assert.True(sender.SendPacket(in packet));

            var remoteEp = new IPEndPoint(IPAddress.Any, 0);
            byte[] datagram = receiver.Receive(ref remoteEp);

            Assert.Equal(64, datagram.Length);
            var decoded = MemoryMarshal.Read<LH_EventPacket>(datagram);
            Assert.Equal(1u, decoded.sequence_id);
            Assert.Equal(LH_BusID.UiFeedback, decoded.bus_id);
            Assert.Equal(LH_ZoneHint.ArmLeft, decoded.zone_hint);
            Assert.Equal(LH_Flags.BypassLimiter | LH_Flags.PreferEms, decoded.flags);
            Assert.Equal(-1.40f, decoded.entry_pos_x, 3);
            Assert.Equal(0.35f, decoded.entry_pos_y, 3);
            Assert.Equal(0.25f, decoded.entry_pos_z, 3);
            Assert.Equal(1.50f, decoded.spread_radius, 3);
            Assert.Equal(0.77f, decoded.energy, 3);
        }

        [Fact]
        public void AutoHapticFeedbackDispatcher_FallsBackToUdp_WhenShmUnavailable()
        {
            using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            receiver.Client.ReceiveTimeout = 2000;
            int boundPort = ((IPEndPoint)receiver.Client.LocalEndPoint!).Port;

            string missingShm = Path.Combine(Path.GetTempPath(), $"missing_shm_{Guid.NewGuid():N}.bin");
            using var auto = new AutoHapticFeedbackDispatcher(
                LivePreviewTransportMode.AutoShmThenUdp,
                "127.0.0.1",
                boundPort,
                customShmFilePath: missingShm);

            Assert.True(auto.TryConnect());
            Assert.False(auto.IsShmActive);
            Assert.True(auto.IsUdpActive);

            var packet = LH_EventPacket.CreateKinetic(new Vector3(0f, 0f, 1f), 0.5f);
            Assert.True(auto.SendPacket(in packet));

            var remoteEp = new IPEndPoint(IPAddress.Any, 0);
            byte[] datagram = receiver.Receive(ref remoteEp);
            Assert.Equal(64, datagram.Length);

            // ShmOnly mode without an SHM file must remain disconnected
            Assert.False(auto.SetMode(LivePreviewTransportMode.ShmOnly));
            Assert.False(auto.IsConnected);
        }

        [Fact]
        public void MainWindowViewModel_SendPreviewFrame_SetsUiFeedbackAndEmsModalityFlags()
        {
            var recorder = new RecordingDispatcher();
            using var mainVm = new MainWindowViewModel(recorder);
            mainVm.LiveAuditionOnEdit = true;
            var primaryLayer = mainVm.TimelineVM.Layers[0];
            uint primaryHash = SafeHapticIpcClient.ComputePreviewLayerHash(primaryLayer.Id);

            // 1. Default vibro layer -> per-layer hash + UiFeedback + BypassLimiter | ReplaceByHash | SuppressEms
            recorder.Packets.Clear();
            mainVm.TimelineVM.CurrentTimeMs = 10f;
            mainVm.ViewportVM.SetHitPosition(new Vector3(0f, 0.2f, 1f));

            Assert.NotEmpty(recorder.Packets);
            var vibroPacket = recorder.Packets.Last(p => p.effect_hash == primaryHash && !p.flags.HasFlag(LH_Flags.StopByHash));
            Assert.Equal(LH_BusID.UiFeedback, vibroPacket.bus_id);
            Assert.True(vibroPacket.flags.HasFlag(LH_Flags.BypassLimiter));
            Assert.True(vibroPacket.flags.HasFlag(LH_Flags.SuppressEms));
            Assert.False(vibroPacket.flags.HasFlag(LH_Flags.PreferEms));
            Assert.True(vibroPacket.flags.HasFlag(LH_Flags.ReplaceByHash));

            // 2. EMS-only solo layer -> stops primary vibro hash, sends EMS hash with PreferEms | SuppressVibro
            mainVm.TimelineVM.AddNewEmsLayer();
            var emsLayer = mainVm.TimelineVM.SelectedLayer!;
            emsLayer.TimeOffsetMs = 0f;
            emsLayer.IsSolo = true;
            uint emsHash = SafeHapticIpcClient.ComputePreviewLayerHash(emsLayer.Id);

            recorder.Packets.Clear();
            mainVm.ViewportVM.SetHitPosition(new Vector3(-1.40f, 0.35f, 0.25f));

            Assert.Contains(recorder.Packets, p => p.flags.HasFlag(LH_Flags.StopByHash) && p.effect_hash == primaryHash);
            var emsPacket = recorder.Packets.Last(p => p.effect_hash == emsHash && !p.flags.HasFlag(LH_Flags.StopByHash));
            Assert.Equal(LH_BusID.UiFeedback, emsPacket.bus_id);
            Assert.True(emsPacket.flags.HasFlag(LH_Flags.BypassLimiter));
            Assert.True(emsPacket.flags.HasFlag(LH_Flags.ReplaceByHash));
            Assert.True(emsPacket.flags.HasFlag(LH_Flags.PreferEms));
            Assert.True(emsPacket.flags.HasFlag(LH_Flags.SuppressVibro));
            Assert.False(emsPacket.flags.HasFlag(LH_Flags.SuppressEms));

            // 3. Concurrent Vibro + EMS -> independent per-layer packets dispatched simultaneously
            emsLayer.IsSolo = false;
            recorder.Packets.Clear();
            mainVm.ViewportVM.SetHitPosition(new Vector3(0.25f, 0.20f, 1.0f));

            var concurrentVibro = recorder.Packets.Last(p => p.effect_hash == primaryHash && !p.flags.HasFlag(LH_Flags.StopByHash));
            var concurrentEms = recorder.Packets.Last(p => p.effect_hash == emsHash && !p.flags.HasFlag(LH_Flags.StopByHash));
            Assert.True(concurrentVibro.flags.HasFlag(LH_Flags.SuppressEms));
            Assert.True(concurrentEms.flags.HasFlag(LH_Flags.PreferEms) && concurrentEms.flags.HasFlag(LH_Flags.SuppressVibro));

            // 4. Zone change emits StopByHash for each active layer before sending new zone packets
            recorder.Packets.Clear();
            mainVm.ViewportVM.SetHitPosition(new Vector3(1.50f, 0.35f, 0.25f));
            Assert.Contains(recorder.Packets, p => p.flags.HasFlag(LH_Flags.StopByHash) && p.effect_hash == primaryHash);
            Assert.Contains(recorder.Packets, p => p.flags.HasFlag(LH_Flags.StopByHash) && p.effect_hash == emsHash);

            // 5. Stopping playback emits StopByHash for all active layers
            mainVm.TimelineVM.TogglePlay();
            recorder.Packets.Clear();
            mainVm.TimelineVM.Stop();
            Assert.Contains(recorder.Packets, p => p.flags.HasFlag(LH_Flags.StopByHash) && p.effect_hash == primaryHash);
            Assert.Contains(recorder.Packets, p => p.flags.HasFlag(LH_Flags.StopByHash) && p.effect_hash == emsHash);
        }

        [Fact]
        public void SafeHapticIpcClient_DetectsInvalidatedMagic_And_AutoFallsBackToUdp()
        {
            string shmFile = Path.Combine(Path.GetTempPath(), $"lh_shm_inv_{Guid.NewGuid():N}.bin");
            using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            receiver.Client.ReceiveTimeout = 2000;
            int udpPort = ((IPEndPoint)receiver.Client.LocalEndPoint!).Port;

            try
            {
                using (var fs = new FileStream(shmFile, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite))
                {
                    fs.SetLength(LH_IpcConstants.TotalMemorySize);
                    using var mmf = MemoryMappedFile.CreateFromFile(fs, null, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
                    using var accessor = mmf.CreateViewAccessor(0, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.ReadWrite);
                    var header = new LH_IPCHeader
                    {
                        protocol_version = LH_IpcConstants.ProtocolVersion,
                        magic_signature = LH_IpcConstants.MagicSignature,
                        ring_head = 0,
                        ring_tail = 0,
                        ring_capacity = LH_IpcConstants.DefaultRingCapacity
                    };
                    accessor.Write(0, ref header);
                }

                // Direct SHM client detects invalidated magic on both SendPacket and TryGetTelemetry
                using (var client = new SafeHapticIpcClient(shmFile))
                {
                    Assert.True(client.TryConnect());

                    using (var fs = new FileStream(shmFile, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
                    {
                        fs.Position = 4;
                        fs.Write(BitConverter.GetBytes(0u));
                    }

                    var pkt = LH_EventPacket.CreateKinetic(new Vector3(0f, 0f, 1f), 0.5f);
                    Assert.False(client.SendPacket(in pkt));
                    Assert.False(client.IsConnected);
                }

                // Restore valid header and verify TryGetTelemetry invalidation detection
                using (var fs = new FileStream(shmFile, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
                {
                    fs.Position = 4;
                    fs.Write(BitConverter.GetBytes(LH_IpcConstants.MagicSignature));
                }

                using (var auto = new AutoHapticFeedbackDispatcher(
                    LivePreviewTransportMode.AutoShmThenUdp,
                    "127.0.0.1",
                    udpPort,
                    customShmFilePath: shmFile))
                {
                    Assert.True(auto.TryConnect());
                    Assert.True(auto.IsShmActive);

                    // Simulate Player stopping and zeroing magic_signature
                    using (var fs = new FileStream(shmFile, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
                    {
                        fs.Position = 4;
                        fs.Write(BitConverter.GetBytes(0u));
                    }

                    Assert.False(auto.TryGetTelemetry(out _));
                    Assert.False(auto.IsShmActive);

                    var pkt = LH_EventPacket.CreateKinetic(new Vector3(0f, 0f, 1f), 0.6f, effectHash: SafeHapticIpcClient.CreatorPreviewEffectHash);
                    Assert.True(auto.SendPacket(in pkt));
                    Assert.True(auto.IsUdpActive);

                    var remoteEp = new IPEndPoint(IPAddress.Any, 0);
                    byte[] datagram = receiver.Receive(ref remoteEp);
                    Assert.Equal(64, datagram.Length);
                }
            }
            finally
            {
                if (File.Exists(shmFile)) File.Delete(shmFile);
            }
        }

        [Fact]
        public void SafeHapticIpcClient_RingFull_DropsWithoutOverwriting_And_IncrementsDroppedPackets()
        {
            string shmFile = Path.Combine(Path.GetTempPath(), $"lh_shm_full_{Guid.NewGuid():N}.bin");
            try
            {
                const uint cap = 4;
                using (var fs = new FileStream(shmFile, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite))
                {
                    fs.SetLength(LH_IpcConstants.TotalMemorySize);
                    using var mmf = MemoryMappedFile.CreateFromFile(fs, null, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
                    using var accessor = mmf.CreateViewAccessor(0, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.ReadWrite);
                    var header = new LH_IPCHeader
                    {
                        protocol_version = LH_IpcConstants.ProtocolVersion,
                        magic_signature = LH_IpcConstants.MagicSignature,
                        ring_head = 0,
                        ring_tail = 0,
                        ring_capacity = cap,
                        dropped_packets = 0
                    };
                    accessor.Write(0, ref header);
                }

                using var client = new SafeHapticIpcClient(shmFile);
                Assert.True(client.TryConnect());

                for (uint i = 1; i <= cap; i++)
                {
                    var p = LH_EventPacket.CreateKinetic(new Vector3(0f, 0f, 1f), energy: i * 0.1f);
                    p.sequence_id = i;
                    Assert.True(client.SendPacket(in p));
                }

                // 5th packet must be rejected because ring_head - ring_tail == cap
                var overflow = LH_EventPacket.CreateKinetic(new Vector3(0f, 0f, 1f), energy: 0.99f);
                overflow.sequence_id = 99;
                Assert.False(client.SendPacket(in overflow));

                using (var fs = new FileStream(shmFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var mmf = MemoryMappedFile.CreateFromFile(fs, null, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true))
                using (var accessor = mmf.CreateViewAccessor(0, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.Read))
                {
                    accessor.Read(0, out LH_IPCHeader hdr);
                    Assert.Equal(cap, hdr.ring_head);
                    Assert.Equal(1u, hdr.dropped_packets);

                    accessor.Read(LH_IpcConstants.RingOffset, out LH_EventPacket slot0);
                    Assert.Equal(1u, slot0.sequence_id);
                }
            }
            finally
            {
                if (File.Exists(shmFile)) File.Delete(shmFile);
            }
        }

        [Fact]
        public void EmergencyStop_EmitsStopByHashForCreatorPreview_OnShmAndUdp()
        {
            string shmFile = Path.Combine(Path.GetTempPath(), $"lh_shm_estop_{Guid.NewGuid():N}.bin");
            using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            receiver.Client.ReceiveTimeout = 2000;
            int udpPort = ((IPEndPoint)receiver.Client.LocalEndPoint!).Port;

            try
            {
                using (var fs = new FileStream(shmFile, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite))
                {
                    fs.SetLength(LH_IpcConstants.TotalMemorySize);
                    using var mmf = MemoryMappedFile.CreateFromFile(fs, null, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
                    using var accessor = mmf.CreateViewAccessor(0, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.ReadWrite);
                    var header = new LH_IPCHeader
                    {
                        protocol_version = LH_IpcConstants.ProtocolVersion,
                        magic_signature = LH_IpcConstants.MagicSignature,
                        ring_head = 0,
                        ring_tail = 0,
                        ring_capacity = LH_IpcConstants.DefaultRingCapacity
                    };
                    accessor.Write(0, ref header);
                }

                using (var shm = new SafeHapticIpcClient(shmFile))
                {
                    Assert.True(shm.TryConnect());
                    shm.EmergencyStop();

                    using var fs = new FileStream(shmFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var mmf = MemoryMappedFile.CreateFromFile(fs, null, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
                    using var accessor = mmf.CreateViewAccessor(0, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.Read);
                    accessor.Read(LH_IpcConstants.RingOffset, out LH_EventPacket stopPkt);
                    Assert.True(stopPkt.flags.HasFlag(LH_Flags.StopByHash));
                    Assert.Equal(SafeHapticIpcClient.CreatorPreviewEffectHash, stopPkt.effect_hash);
                }

                using (var udp = new UdpHapticFeedbackDispatcher("127.0.0.1", udpPort))
                {
                    Assert.True(udp.TryConnect());
                    udp.EmergencyStop();

                    var remoteEp = new IPEndPoint(IPAddress.Any, 0);
                    byte[] datagram = receiver.Receive(ref remoteEp);
                    var stopPkt = MemoryMarshal.Read<LH_EventPacket>(datagram);
                    Assert.True(stopPkt.flags.HasFlag(LH_Flags.StopByHash));
                    Assert.Equal(SafeHapticIpcClient.CreatorPreviewEffectHash, stopPkt.effect_hash);
                }
            }
            finally
            {
                if (File.Exists(shmFile)) File.Delete(shmFile);
            }
        }

        private sealed class RecordingDispatcher : IHapticFeedbackDispatcher
        {
            public List<LH_EventPacket> Packets { get; } = new();
            public bool IsConnected => true;
            public string ChannelName => "MockRecorder";
            public bool TryConnect() => true;
            public bool SendPacket(in LH_EventPacket packet)
            {
                Packets.Add(packet);
                return true;
            }
            public void EmergencyStop() { }
            public void Dispose() { }
        }
    }
}
