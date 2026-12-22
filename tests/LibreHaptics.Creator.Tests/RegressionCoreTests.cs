// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.IO;
using System.Threading;
using LibreHaptics.Creator.Audio.Decoders;
using LibreHaptics.Creator.Core.History;
using LibreHaptics.Creator.Core.Transport;
using Xunit;

namespace LibreHaptics.Tests
{
    public class RegressionCoreTests
    {
        [Fact]
        public void WavDecoder_DoesNotCloseCallerStream()
        {
            // Quick 16-bit mono WAV with 100 samples
            var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                w.Write("RIFF"u8.ToArray());
                w.Write(36 + 200);
                w.Write("WAVE"u8.ToArray());
                w.Write("fmt "u8.ToArray());
                w.Write(16);
                w.Write((short)1);
                w.Write((short)1);
                w.Write(44100);
                w.Write(88200);
                w.Write((short)2);
                w.Write((short)16);
                w.Write("data"u8.ToArray());
                w.Write(200);
                for (int i = 0; i < 100; i++) w.Write((short)1000);
                w.Flush();
            }
            ms.Position = 0;
            Assert.True(ms.CanRead);
            var decoded = WavAudioDecoder.Decode(ms);
            Assert.Equal(100, decoded.Samples.Length);
            Assert.True(ms.CanRead);
        }

        [Fact]
        public void PlayheadTransport_EndOfTrack_DoesNotStackOverflow()
        {
            var transport = new PlayheadTransport { TotalDurationMs = 100f, IsLooping = false };
            transport.Play();
            // Wait until elapsed time exceeds 100 ms
            Thread.Sleep(120);
            float t1 = transport.CurrentTimeMs;
            float t2 = transport.CurrentTimeMs;
            Assert.InRange(t1, 99f, 101f);
            Assert.Equal(t1, t2);
            Assert.False(transport.IsPlaying);

            // Calling Pause mid-playback does not recurse
            var t3 = new PlayheadTransport { TotalDurationMs = 10000f };
            t3.Play();
            Thread.Sleep(20);
            t3.Pause();
            Assert.False(t3.IsPlaying);
            Assert.InRange(t3.CurrentTimeMs, 0f, 10000f);
        }

        [Fact]
        public void ScrubbingEngine_FlushPending_DeliversTrailingEdge()
        {
            var transport = new PlayheadTransport { TotalDurationMs = 10000f };
            var engine = new ScrubbingEngine(transport);
            int scrubCount = 0;
            engine.Scrubbed += (s, t) => scrubCount++;
            engine.OnScrub(100f, forceImmediate: true);
            Assert.Equal(1, scrubCount);
            engine.OnScrub(200f, forceImmediate: false); // throttled, pending
            Assert.Equal(1, scrubCount);
            engine.FlushPending();
            Assert.Equal(2, scrubCount);
            Assert.Equal(200f, transport.CurrentTimeMs);
        }

        [Fact]
        public void HistoryManager_FailedUndo_DoesNotLoseEntry()
        {
            var history = new HistoryManager();
            int counter = 0;
            var cmd = new CountingCommand("step", () => counter++, () => counter--, failUndo: true);
            history.ExecuteCommand(cmd);
            Assert.Equal(1, counter);
            Assert.Throws<InvalidOperationException>(() => history.Undo());
            // Entry remains on stack because Undo failed
            Assert.True(history.CanUndo);
            Assert.Equal(1, counter);
        }

        sealed class CountingCommand : IUndoableCommand
        {
            private readonly Action _exec;
            private readonly Action _undo;
            private readonly bool _failUndo;
            public CountingCommand(string description, Action exec, Action undo, bool failUndo = false)
            {
                Description = description; _exec = exec; _undo = undo; _failUndo = failUndo;
            }
            public string Description { get; }
            public void Execute() => _exec();
            public void Undo() { if (_failUndo) throw new InvalidOperationException("fail"); _undo(); }
        }
    }
}
