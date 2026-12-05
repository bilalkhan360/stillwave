using System;
using System.IO;
using System.Text;
using System.Threading;

namespace Stillwave
{
    internal static class AiffAudio
    {
        internal static string ToWave(BinaryReader reader, string path, CancellationToken cancellation)
        {
            var input = reader.BaseStream;
            input.Position = 4;
            long end = 8L + LosslessAudio.Big32(reader);
            bool compressedContainer = LosslessAudio.ReadCode(reader) == "AIFC";
            Sound sound = null;
            long sampleStart = 0;
            long availableBytes = 0;
            foreach (var chunk in LosslessAudio.Chunks(reader, end, true, cancellation))
            {
                if (chunk.Type == "COMM")
                {
                    if (sound != null || chunk.End - chunk.Start < (compressedContainer ? 22 : 18))
                        throw InvalidAiff();
                    sound = ReadSound(reader, compressedContainer);
                }
                else if (chunk.Type == "SSND")
                {
                    if (sampleStart != 0 || chunk.End - chunk.Start < 8)
                        throw InvalidAiff();
                    uint offset = LosslessAudio.Big32(reader);
                    LosslessAudio.Big32(reader);
                    sampleStart = input.Position + offset;
                    availableBytes = chunk.End - sampleStart;
                    if (availableBytes < 0)
                        throw InvalidAiff();
                }
            }
            if (sound == null || sampleStart == 0)
                throw InvalidAiff();

            long length = (long)sound.BlockSize * sound.Frames;
            if (length == 0 || length > availableBytes || length > uint.MaxValue - 80)
                throw InvalidAiff();

            string wave = Path.ChangeExtension(path, ".wav");
            try
            {
                using (var output = new BinaryWriter(new FileStream(wave, FileMode.CreateNew, FileAccess.Write, FileShare.Delete)))
                using (cancellation.Register(() => CatalogClient.DeleteBuffer(wave)))
                {
                    WriteWaveHeader(output, sound, (uint)length);
                    input.Position = sampleStart;
                    CopySamples(input, output, sound, length, cancellation);
                    if ((length & 1) != 0)
                        output.Write((byte)0);
                }
                return wave;
            }
            catch
            {
                CatalogClient.DeleteBuffer(wave);
                throw;
            }
        }

        private static Sound ReadSound(BinaryReader reader, bool compressedContainer)
        {
            var sound = new Sound
            {
                Channels = LosslessAudio.Big16(reader),
                Frames = LosslessAudio.Big32(reader),
                Bits = LosslessAudio.Big16(reader)
            };
            // AIFF stores the sample rate as a big-endian 80-bit extended float.
            int exponent = LosslessAudio.Big16(reader);
            ulong significand = ((ulong)LosslessAudio.Big32(reader) << 32) | LosslessAudio.Big32(reader);
            double rate = significand * Math.Pow(2, exponent - 16383 - 63);
            if (exponent >= 0x7fff || !(rate >= 1 && rate <= uint.MaxValue) || rate != Math.Truncate(rate))
                throw InvalidAiff();
            sound.Rate = (uint)rate;

            string codec = compressedContainer ? LosslessAudio.ReadCode(reader) : "NONE";
            sound.LittleEndian = codec == "sowt";
            sound.FloatingPoint = codec == "fl32" || codec == "FL32" || codec == "fl64" || codec == "FL64";
            if (sound.FloatingPoint)
                sound.Bits = (ushort)(codec.EndsWith("32", StringComparison.Ordinal) ? 32 : 64);
            else if ((codec != "NONE" && codec != "twos" && !sound.LittleEndian) || sound.Bits < 1 || sound.Bits > 32)
                throw InvalidAiff();

            sound.BytesPerSample = (sound.Bits + 7) / 8;
            sound.BlockSize = sound.Channels * sound.BytesPerSample;
            if (sound.BlockSize == 0 || sound.BlockSize > ushort.MaxValue || (long)sound.Rate * sound.BlockSize > uint.MaxValue)
                throw InvalidAiff();
            return sound;
        }

        private static void WriteWaveHeader(BinaryWriter output, Sound sound, uint length)
        {
            bool extensible = sound.Channels > 2 || (sound.Bits & 7) != 0;
            uint formatLength = extensible ? 40u : 16u;
            ushort tag = sound.FloatingPoint ? (ushort)3 : (ushort)1;
            output.Write(Encoding.ASCII.GetBytes("RIFF"));
            output.Write(20u + formatLength + (sound.FloatingPoint ? 12u : 0u) + length + (length & 1));
            output.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
            output.Write(formatLength);
            output.Write(extensible ? (ushort)0xfffe : tag);
            output.Write(sound.Channels);
            output.Write(sound.Rate);
            output.Write(sound.Rate * (uint)sound.BlockSize);
            output.Write((ushort)sound.BlockSize);
            output.Write((ushort)(sound.BytesPerSample * 8));
            if (extensible)
            {
                output.Write((ushort)22);
                output.Write(sound.Bits);
                output.Write(0u);
                output.Write(new Guid(tag, 0, 0x10, new byte[] { 0x80, 0, 0, 0xaa, 0, 0x38, 0x9b, 0x71 }).ToByteArray());
            }
            if (sound.FloatingPoint)
            {
                output.Write(Encoding.ASCII.GetBytes("fact"));
                output.Write(4u);
                output.Write(sound.Frames);
            }
            output.Write(Encoding.ASCII.GetBytes("data"));
            output.Write(length);
        }

        private static void CopySamples(Stream input, BinaryWriter output, Sound sound, long remaining, CancellationToken cancellation)
        {
            int sampleBytes = sound.BytesPerSample;
            var buffer = new byte[65536 / sampleBytes * sampleBytes];
            while (remaining > 0)
            {
                cancellation.ThrowIfCancellationRequested();
                int count = (int)Math.Min(buffer.Length, remaining);
                for (int offset = 0; offset < count; )
                {
                    int read = input.Read(buffer, offset, count - offset);
                    if (read == 0)
                        throw InvalidAiff();
                    offset += read;
                }
                // WAVE stores 8-bit PCM unsigned and multibyte samples little-endian.
                if (sampleBytes == 1)
                    for (int index = 0; index < count; index++)
                        buffer[index] ^= 0x80;
                else if (!sound.LittleEndian)
                    for (int index = 0; index < count; index += sampleBytes)
                        Array.Reverse(buffer, index, sampleBytes);
                output.Write(buffer, 0, count);
                remaining -= count;
            }
        }

        private static FormatException InvalidAiff() { return LosslessAudio.InvalidAudio(LosslessFormat.Aiff); }

        private sealed class Sound
        {
            internal ushort Channels, Bits;
            internal uint Frames, Rate;
            internal int BytesPerSample, BlockSize;
            internal bool LittleEndian, FloatingPoint;
        }
    }
}
