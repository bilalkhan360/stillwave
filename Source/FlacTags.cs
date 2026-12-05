using System;
using System.IO;
using System.Text;

namespace Stillwave
{
    /// <summary>
    /// What a FLAC file says about itself. The Local playlist is built from the files on disk
    /// rather than from a catalog, so for a download that was named by its id the tags are the
    /// only place a title can come from — five of the files in the music folder are named that
    /// way, and without this they would show as hex strings.
    /// </summary>
    internal sealed class FlacTags
    {
        internal string Title;
        internal string Artist;
        internal string Album;
        internal TimeSpan Length;
        internal byte[] Picture;
        internal string PictureMime;

        /// <summary>
        /// Reads the metadata blocks at the head of a FLAC file. Everything is guarded: this runs
        /// against files the listener may have copied in by hand, and a malformed block must cost
        /// a missing title, never an exception out of a list refresh.
        /// </summary>
        internal static FlacTags Read(string path)
        {
            var tags = new FlacTags();
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                using (var reader = new BinaryReader(stream))
                {
                    var magic = reader.ReadBytes(4);
                    if (magic.Length != 4 || Encoding.ASCII.GetString(magic) != "fLaC")
                        return tags;

                    for (int block = 0; block < 128; block++)
                    {
                        int header = reader.ReadByte();
                        if (header < 0)
                            break;
                        bool last = (header & 0x80) != 0;
                        int type = header & 0x7F;

                        var sizeBytes = reader.ReadBytes(3);
                        if (sizeBytes.Length != 3)
                            break;
                        long size = (sizeBytes[0] << 16) | (sizeBytes[1] << 8) | sizeBytes[2];
                        long start = stream.Position;
                        if (start + size > stream.Length)
                            break;

                        if (type == 0)
                            ReadStreamInfo(reader, tags);
                        else if (type == 4)
                            ReadComments(reader, tags, start + size);
                        else if (type == 6 && tags.Picture == null)
                            ReadPicture(reader, tags, start + size);

                        stream.Position = start + size;
                        if (last)
                            break;
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
            catch (NotSupportedException) { }
            catch (OverflowException) { }
            return tags;
        }

        /// <summary>
        /// STREAMINFO carries the sample rate and the total sample count, which is the track
        /// length. Both sit in the eight bytes after the block sizes, packed big-endian.
        /// </summary>
        private static void ReadStreamInfo(BinaryReader reader, FlacTags tags)
        {
            var info = reader.ReadBytes(18);
            if (info.Length != 18)
                return;

            ulong packed = 0;
            for (int i = 10; i < 18; i++)
                packed = (packed << 8) | info[i];

            uint rate = (uint)((packed >> 44) & 0xFFFFF);
            ulong samples = packed & 0xFFFFFFFFFUL;
            if (rate > 0 && samples > 0)
                tags.Length = TimeSpan.FromSeconds((double)samples / rate);
        }

        /// <summary>
        /// Vorbis comments: a vendor string, then KEY=value entries. Every length is checked
        /// against the end of the block, because a truncated file would otherwise be read as
        /// though it were valid and throw on a huge array.
        /// </summary>
        private static void ReadComments(BinaryReader reader, FlacTags tags, long end)
        {
            if (reader.BaseStream.Position + 4 > end)
                return;
            uint vendor = Little32(reader);
            if (reader.BaseStream.Position + vendor > end)
                return;
            reader.BaseStream.Position += vendor;

            if (reader.BaseStream.Position + 4 > end)
                return;
            uint count = Little32(reader);
            for (uint i = 0; i < count && reader.BaseStream.Position + 4 <= end; i++)
            {
                uint length = Little32(reader);
                if (length == 0 || reader.BaseStream.Position + length > end)
                    return;
                var raw = reader.ReadBytes((int)length);
                if (raw.Length != (int)length)
                    return;

                string entry = Encoding.UTF8.GetString(raw);
                int split = entry.IndexOf('=');
                if (split <= 0)
                    continue;
                string key = entry.Substring(0, split).ToUpperInvariant();
                string value = entry.Substring(split + 1).Trim();
                if (value.Length == 0)
                    continue;

                if (key == "TITLE")
                    tags.Title = value;
                else if (key == "ARTIST")
                    tags.Artist = value;
                else if (key == "ALBUM")
                    tags.Album = value;
            }
        }

        /// <summary>
        /// The embedded cover. Only the first picture block is taken, and only once: a file can
        /// carry several, and the front cover is the one worth showing.
        /// </summary>
        private static void ReadPicture(BinaryReader reader, FlacTags tags, long end)
        {
            if (reader.BaseStream.Position + 8 > end)
                return;
            reader.BaseStream.Position += 4; // picture type

            uint mimeLength = Big32(reader);
            if (mimeLength == 0 || mimeLength > 256 || reader.BaseStream.Position + mimeLength > end)
                return;
            var mime = reader.ReadBytes((int)mimeLength);
            if (mime.Length != (int)mimeLength)
                return;

            if (reader.BaseStream.Position + 4 > end)
                return;
            uint descriptionLength = Big32(reader);
            if (reader.BaseStream.Position + descriptionLength > end)
                return;
            reader.BaseStream.Position += descriptionLength;

            // width, height, depth and colour count are not needed, but the data length follows them.
            if (reader.BaseStream.Position + 20 > end)
                return;
            reader.BaseStream.Position += 16;

            uint dataLength = Big32(reader);
            if (dataLength == 0 || dataLength > 16 * 1024 * 1024 || reader.BaseStream.Position + dataLength > end)
                return;
            var data = reader.ReadBytes((int)dataLength);
            if (data.Length != (int)dataLength)
                return;

            tags.Picture = data;
            tags.PictureMime = Encoding.ASCII.GetString(mime);
        }

        private static uint Little32(BinaryReader reader)
        {
            var bytes = reader.ReadBytes(4);
            if (bytes.Length != 4)
                return 0;
            return (uint)(bytes[0] | (bytes[1] << 8) | (bytes[2] << 16) | (bytes[3] << 24));
        }

        private static uint Big32(BinaryReader reader)
        {
            var bytes = reader.ReadBytes(4);
            if (bytes.Length != 4)
                return 0;
            return ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
        }
    }
}
