// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.IO;

namespace LibreHaptics.Creator.Audio.Decoders
{
    /// <summary>
    /// Represents decoded mono audio data with normalized samples in [-1.0 .. +1.0].
    /// </summary>
    public sealed class DecodedAudio
    {
        public float[] Samples { get; }
        public int SampleRate { get; }
        public int Channels { get; }
        public float DurationMs => (Samples.Length / (float)SampleRate) * 1000.0f;

        public DecodedAudio(float[] samples, int sampleRate, int channels)
        {
            Samples = samples ?? throw new ArgumentNullException(nameof(samples));
            SampleRate = sampleRate;
            Channels = channels;
        }
    }

    /// <summary>
    /// Pure zero-dependency RIFF/WAV format decoder for .NET 8.
    /// Supports 8/16/24/32-bit PCM and 32-bit IEEE Float (Mono / Stereo).
    /// </summary>
    public static class WavAudioDecoder
    {
        public static DecodedAudio Decode(byte[] wavBytes)
        {
            ArgumentNullException.ThrowIfNull(wavBytes);
            using var ms = new MemoryStream(wavBytes);
            return Decode(ms);
        }

        public static DecodedAudio Decode(Stream stream)
        {
            ArgumentNullException.ThrowIfNull(stream);
            using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);

            // 1. Verify RIFF header
            string riff = new string(reader.ReadChars(4));
            if (riff != "RIFF") throw new InvalidDataException("Invalid RIFF header in WAV file.");

            reader.ReadInt32(); // ChunkSize

            string wave = new string(reader.ReadChars(4));
            if (wave != "WAVE") throw new InvalidDataException("Unsupported header format (WAVE required).");

            int channels = 1;
            int sampleRate = 44100;
            short bitsPerSample = 16;
            short audioFormat = 1; // 1 = PCM, 3 = IEEE Float
            byte[]? audioData = null;

            // 2. Parse RIFF file chunks
            while (reader.BaseStream.Position < reader.BaseStream.Length)
            {
                if (reader.BaseStream.Position + 8 > reader.BaseStream.Length) break;

                string chunkId = new string(reader.ReadChars(4));
                int chunkSize = reader.ReadInt32();

                if (chunkId == "fmt ")
                {
                    audioFormat = reader.ReadInt16();
                    channels = reader.ReadInt16();
                    sampleRate = reader.ReadInt32();
                    reader.ReadInt32(); // ByteRate
                    reader.ReadInt16(); // BlockAlign
                    bitsPerSample = reader.ReadInt16();

                    // Skip extra format extension bytes, if present
                    int remainingFmt = chunkSize - 16;
                    if (remainingFmt > 0)
                    {
                        reader.BaseStream.Seek(remainingFmt, SeekOrigin.Current);
                    }
                }
                else if (chunkId == "data")
                {
                    audioData = reader.ReadBytes(chunkSize);
                    break;
                }
                else
                {
                    // Unknown chunk - skip ahead
                    reader.BaseStream.Seek(chunkSize, SeekOrigin.Current);
                }
            }

            if (audioData == null)
            {
                throw new InvalidDataException("No 'data' chunk with PCM samples found in WAV file.");
            }

            // 3. Convert samples to normalized float[] [-1.0 .. +1.0] (summed to mono)
            int bytesPerSample = bitsPerSample / 8;
            int blockAlign = bytesPerSample * channels;
            int frameCount = audioData.Length / blockAlign;

            float[] monoSamples = new float[frameCount];

            for (int f = 0; f < frameCount; f++)
            {
                int frameOffset = f * blockAlign;
                float channelSum = 0.0f;

                for (int ch = 0; ch < channels; ch++)
                {
                    int sampleOffset = frameOffset + ch * bytesPerSample;
                    float sampleVal = 0.0f;

                    if (audioFormat == 3 && bitsPerSample == 32)
                    {
                        // 32-bit IEEE Float
                        sampleVal = BitConverter.ToSingle(audioData, sampleOffset);
                    }
                    else if (bitsPerSample == 16)
                    {
                        short s16 = BitConverter.ToInt16(audioData, sampleOffset);
                        sampleVal = s16 / 32768.0f;
                    }
                    else if (bitsPerSample == 24)
                    {
                        int s24 = (audioData[sampleOffset] << 8) |
                                  (audioData[sampleOffset + 1] << 16) |
                                  (audioData[sampleOffset + 2] << 24);
                        sampleVal = (s24 >> 8) / 8388608.0f;
                    }
                    else if (bitsPerSample == 32)
                    {
                        int s32 = BitConverter.ToInt32(audioData, sampleOffset);
                        sampleVal = s32 / 2147483648.0f;
                    }
                    else if (bitsPerSample == 8)
                    {
                        byte b8 = audioData[sampleOffset];
                        sampleVal = (b8 - 128) / 128.0f;
                    }

                    channelSum += sampleVal;
                }

                monoSamples[f] = Math.Clamp(channelSum / channels, -1.0f, 1.0f);
            }

            return new DecodedAudio(monoSamples, sampleRate, channels);
        }
    }
}
