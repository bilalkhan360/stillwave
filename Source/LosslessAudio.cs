using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Stillwave
{
    internal enum LosslessFormat { Flac, Alac, Wave, Aiff }

    internal static class LosslessAudio
    {
        private static readonly Guid Pcm = new Guid("00000001-0000-0010-8000-00aa00389b71");
        private static readonly Guid Float = new Guid("00000003-0000-0010-8000-00aa00389b71");

        internal static string Extension(LosslessFormat format)
        {
            switch (format)
            {
                case LosslessFormat.Alac: return ".m4a";
                case LosslessFormat.Wave: return ".wav";
                case LosslessFormat.Aiff: return ".aiff";
                default: return ".flac";
            }
        }

        internal static string Label(LosslessFormat format)
        {
            switch (format)
            {
                case LosslessFormat.Alac: return "ALAC";
                case LosslessFormat.Wave: return "WAV";
                case LosslessFormat.Aiff: return "AIFF";
                default: return "FLAC";
            }
        }

        internal static LosslessFormat? ListedFormat(string extension, string codec)
        {
            switch ((extension ?? "").TrimStart('.').Trim().ToLowerInvariant())
            {
                case "flac": return LosslessFormat.Flac;
                case "alac": return LosslessFormat.Alac;
                case "m4a":
                case "mp4":
                case "mov":
                case "caf":
                    string name = (codec ?? "").Trim().ToLowerInvariant();
                    return name == "alac" || name == "apple lossless" || name == "apple lossless audio" ? LosslessFormat.Alac : (LosslessFormat?)null;
                case "wav":
                case "wave": return LosslessFormat.Wave;
                case "aif":
                case "aiff":
                case "aifc": return LosslessFormat.Aiff;
                default: return null;
            }
        }

        internal static LosslessFormat? UploadFormat(string mime, string codec)
        {
            switch ((mime ?? "").Split(';')[0].Trim().ToLowerInvariant())
            {
                case "audio/flac":
                case "audio/x-flac": return LosslessFormat.Flac;
                case "audio/alac":
                case "audio/x-alac": return LosslessFormat.Alac;
                case "audio/mp4":
                case "audio/m4a":
                case "audio/x-m4a": return ListedFormat("m4a", codec);
                case "audio/caf":
                case "audio/x-caf": return ListedFormat("caf", codec);
                case "audio/wav":
                case "audio/wave":
                case "audio/x-wav":
                case "audio/vnd.wave": return LosslessFormat.Wave;
                case "audio/aiff":
                case "audio/x-aiff":
                case "audio/aifc":
                case "audio/x-aifc": return LosslessFormat.Aiff;
                default: return null;
            }
        }

        internal static bool HasHeader(LosslessFormat format, byte[] header)
        {
            string first = Encoding.ASCII.GetString(header, 0, 4);
            if (format == LosslessFormat.Flac)
                return first == "fLaC";

            switch (format)
            {
                case LosslessFormat.Alac:
                    string box = Encoding.ASCII.GetString(header, 4, 4);
                    return first == "caff" || box == "ftyp" || box == "moov" || box == "mdat" || box == "free" || box == "wide" || box == "skip";
                case LosslessFormat.Wave:
                    return first == "RIFF" && Encoding.ASCII.GetString(header, 8, 4) == "WAVE";
                default:
                    string kind = Encoding.ASCII.GetString(header, 8, 4);
                    return first == "FORM" && (kind == "AIFF" || kind == "AIFC");
            }
        }

        internal static async Task<string> PrepareForPlaybackAsync(string path, LosslessFormat format, CancellationToken cancellation)
        {
            if (format != LosslessFormat.Alac || !IsCoreAudioFile(path))
                return Prepare(path, format, cancellation);

            var decoded = await DecodedAudio.FromFileAsync(path, cancellation, "alac").ConfigureAwait(false);
            return decoded.FilePath;
        }

        private static bool IsCoreAudioFile(string path)
        {
            using (var reader = new BinaryReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete)))
                return ReadCode(reader) == "caff";
        }

        internal static string Prepare(string path, LosslessFormat format, CancellationToken cancellation)
        {
            if (format == LosslessFormat.Flac)
                return path;

            using (var reader = new BinaryReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete)))
            {
                var header = reader.ReadBytes(12);
                if (header.Length != 12 || !HasHeader(format, header))
                    throw InvalidAudio(format);
                if (format == LosslessFormat.Aiff)
                    return AiffAudio.ToWave(reader, path, cancellation);
                if (format == LosslessFormat.Wave)
                    CheckWave(reader, cancellation);
                else
                    CheckAlac(reader, cancellation);
            }
            return path;
        }

        private static void CheckWave(BinaryReader reader, CancellationToken cancellation)
        {
            var stream = reader.BaseStream;
            stream.Position = 4;
            long end = 8L + reader.ReadUInt32();
            bool hasFormat = false;
            bool hasData = false;
            foreach (var chunk in Chunks(reader, end, false, cancellation))
            {
                if (chunk.Type == "fmt ")
                {
                    if (hasFormat || chunk.End - chunk.Start < 16)
                        throw InvalidAudio(LosslessFormat.Wave);
                    ushort tag = reader.ReadUInt16();
                    if (tag == 0xfffe && chunk.End - chunk.Start >= 40)
                    {
                        stream.Position = chunk.Start + 16;
                        if (reader.ReadUInt16() < 22)
                            throw InvalidAudio(LosslessFormat.Wave);
                        stream.Position = chunk.Start + 24;
                        var subtype = new Guid(reader.ReadBytes(16));
                        tag = subtype == Pcm ? (ushort)1 : subtype == Float ? (ushort)3 : (ushort)0;
                    }
                    if (tag != 1 && tag != 3)
                        throw InvalidAudio(LosslessFormat.Wave);
                    hasFormat = true;
                }
                if (chunk.Type == "data" && chunk.End > chunk.Start)
                    hasData = true;
            }
            if (!hasFormat || !hasData)
                throw InvalidAudio(LosslessFormat.Wave);
        }

        private static void CheckAlac(BinaryReader reader, CancellationToken cancellation)
        {
            var stream = reader.BaseStream;
            var root = new Chunk { Start = 0, End = stream.Length };
            bool foundAudio = false;
            foreach (var movie in Boxes(reader, root, "moov", cancellation))
            foreach (var track in Boxes(reader, movie, "trak", cancellation))
            foreach (var media in Boxes(reader, track, "mdia", cancellation))
            {
                if (!Boxes(reader, media, "hdlr", cancellation).Any(handler =>
                {
                    stream.Position = handler.Start + 8;
                    return handler.End - handler.Start >= 12 && ReadCode(reader) == "soun";
                }))
                    continue;

                var descriptions = Boxes(reader, media, "minf", cancellation)
                    .SelectMany(info => Boxes(reader, info, "stbl", cancellation))
                    .SelectMany(table => Boxes(reader, table, "stsd", cancellation)).ToList();
                if (descriptions.Count != 1 || descriptions[0].End - descriptions[0].Start < 8)
                    throw InvalidAudio(LosslessFormat.Alac);
                var descriptionsBox = descriptions[0];
                stream.Position = descriptionsBox.Start + 4;
                uint declared = Big32(reader);
                descriptionsBox.Start += 8;
                int count = 0;
                foreach (var entry in Boxes(reader, descriptionsBox, null, cancellation))
                {
                    if (entry.Type != "alac")
                        throw InvalidAudio(LosslessFormat.Alac);
                    count++;
                }
                if (count == 0 || count != declared)
                    throw InvalidAudio(LosslessFormat.Alac);
                foundAudio = true;
            }
            if (!foundAudio)
                throw InvalidAudio(LosslessFormat.Alac);
        }

        internal static IEnumerable<Chunk> Chunks(BinaryReader reader, long end, bool bigEndian, CancellationToken cancellation)
        {
            var stream = reader.BaseStream;
            if (end < 12 || end > stream.Length)
                throw InvalidAudio(bigEndian ? LosslessFormat.Aiff : LosslessFormat.Wave);
            for (long offset = 12; offset < end; )
            {
                cancellation.ThrowIfCancellationRequested();
                if (end - offset < 8)
                    throw InvalidAudio(bigEndian ? LosslessFormat.Aiff : LosslessFormat.Wave);
                stream.Position = offset;
                string type = ReadCode(reader);
                long size = bigEndian ? Big32(reader) : reader.ReadUInt32();
                long start = stream.Position;
                long finish = start + size;
                if (finish > end)
                    throw InvalidAudio(bigEndian ? LosslessFormat.Aiff : LosslessFormat.Wave);
                yield return new Chunk { Type = type, Start = start, End = finish };
                offset = finish + (size & 1);
            }
        }

        private static IEnumerable<Chunk> Boxes(BinaryReader reader, Chunk parent, string type, CancellationToken cancellation)
        {
            var stream = reader.BaseStream;
            for (long offset = parent.Start; offset < parent.End; )
            {
                cancellation.ThrowIfCancellationRequested();
                long remaining = parent.End - offset;
                if (remaining < 8)
                    throw InvalidAudio(LosslessFormat.Alac);
                stream.Position = offset;
                ulong size = Big32(reader);
                string code = ReadCode(reader);
                if (size == 1 && remaining >= 16)
                    size = ((ulong)Big32(reader) << 32) | Big32(reader);
                else if (size == 0)
                    size = (ulong)remaining;
                long start = stream.Position;
                if (size < (ulong)(start - offset) || size > (ulong)remaining)
                    throw InvalidAudio(LosslessFormat.Alac);
                offset += (long)size;
                if (type == null || type == code)
                    yield return new Chunk { Type = code, Start = start, End = offset };
            }
        }

        internal static string ReadCode(BinaryReader reader) { return Encoding.ASCII.GetString(reader.ReadBytes(4)); }

        internal static ushort Big16(BinaryReader reader) { return (ushort)((reader.ReadByte() << 8) | reader.ReadByte()); }

        internal static uint Big32(BinaryReader reader) { return ((uint)Big16(reader) << 16) | Big16(reader); }

        internal static FormatException InvalidAudio(LosslessFormat format)
        {
            return new FormatException("The source did not send supported " + Label(format) + " audio.");
        }

        internal struct Chunk
        {
            internal string Type;
            internal long Start, End;
        }
    }
}
