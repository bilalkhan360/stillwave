using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace Stillwave{
    internal static class LibraryStore
    {
        internal static readonly string DirectoryPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Stillwave");
        private static readonly string playlistsPath = Path.Combine(DirectoryPath, "playlists.json");

        internal static List<Playlist> Load()
        {
            if (!File.Exists(playlistsPath))
                return new List<Playlist>();
            var lists = new JavaScriptSerializer().Deserialize<List<Playlist>>(File.ReadAllText(playlistsPath));
            if (lists == null || lists.Any(list => list == null || string.IsNullOrWhiteSpace(list.Name) || list.Tracks == null))
                throw new FormatException("Stillwave could not read the saved playlists.");
            return lists;
        }

        internal static List<Playlist> Update(Action<List<Playlist>> change)
        {
            Directory.CreateDirectory(DirectoryPath);
            using (var guard = new FileStream(playlistsPath + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
            {
                var lists = Load();
                change(lists);
                WriteFile(playlistsPath, Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(lists)));
                return lists;
            }
        }

        /// <summary>Legacy: the 24bit login token from the removed sign-in. Kept so an old file is read, not written.</summary>
        internal static string LoadBit24Session()
        {
            string path = Path.Combine(DirectoryPath, "bit24-session");
            if (!File.Exists(path))
                return "";
            try
            {
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser));
            }
            catch (CryptographicException) { return ""; }
        }


        private static void WriteFile(string path, byte[] content)
        {
            Directory.CreateDirectory(DirectoryPath);
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporary, content);
                if (File.Exists(path))
                    File.Replace(temporary, path, null);
                else
                    File.Move(temporary, path);
            }
            finally { File.Delete(temporary); }
        }
    }

    public sealed class Playlist
    {
        public string Name { get; set; }
        public List<SavedTrack> Tracks { get; set; }

        /// <summary>
        /// True for the Local entry, which is derived from the music folder rather than saved.
        /// Internal so it never reaches playlists.json: a derived list must not be persisted, or
        /// the next start would show a stale copy of a folder that has since changed.
        /// </summary>
        internal bool IsLocal { get; set; }

        /// <summary>The glyph in the rail tile. Local is a download, not a hand-made list.</summary>
        [ScriptIgnore]
        public string Tile { get { return IsLocal ? "⤓" : "♪"; } }

        /// <summary>
        /// The second line under a playlist in the library rail. Counted from the deserialised
        /// list rather than stored, so it can never drift from the tracks it describes.
        /// </summary>
        [ScriptIgnore]
        public string Summary
        {
            get
            {
                int count = Tracks == null ? 0 : Tracks.Count;
                return (count == 1 ? "1 song" : count + " songs") + (IsLocal ? "  ·  On this PC" : "  ·  Playlist");
            }
        }
    }

    public sealed class SavedTrack
    {
        public string Source { get; set; }
        public string RecordingId { get; set; }
        public string RecordingTitle { get; set; }
        public string TrackId { get; set; }
        public string FileName { get; set; }
        public string Title { get; set; }
        public string Artist { get; set; }
        public string Length { get; set; }
        public string VideoId { get; set; }
        public bool IsSingleTrack { get; set; }
        /// <summary>
        /// The GD Studio service a row came from, plus its artwork and lyric ids. Without these
        /// a saved GD Studio row cannot be rebuilt, and the resolver would be guessed at — the
        /// song would either come back from the wrong service or not at all.
        /// </summary>
        public string GdSource { get; set; }
        public string GdPicId { get; set; }
        public string GdLyricId { get; set; }

        internal static SavedTrack FromTrack(Track track)
        {
            return new SavedTrack
            {
                Source = track.Recording.Source.ToString(), RecordingId = track.Recording.Id,
                RecordingTitle = track.Recording.Title, TrackId = track.Id, FileName = track.FileName, Title = track.Title,
                Artist = track.Artist ?? track.Recording.Artist, Length = track.Length, VideoId = track.VideoId,
                IsSingleTrack = track.Recording.IsSingleTrack,
                GdSource = track.GdSource, GdPicId = track.GdPicId, GdLyricId = track.GdLyricId
            };
        }

        /// <summary>
        /// Where the Source button should land for a saved row. Only the services with a public
        /// song page can be linked; the rest fall back to the GD Studio site rather than to a
        /// NetEase page that would name a different song with the same id.
        /// </summary>
        private static Uri GdDetails(string service, string id)
        {
            if (id == null)
                return null;
            string escaped = Uri.EscapeDataString(id);
            switch (service)
            {
                case "netease": return new Uri("https://music.163.com/#/song?id=" + escaped);
                case "tidal": return new Uri("https://tidal.com/browse/track/" + escaped);
                case "spotify": return new Uri("https://open.spotify.com/track/" + escaped);
                case "qobuz": return new Uri("https://www.qobuz.com/track/" + escaped);
                default: return new Uri("https://music.gdstudio.xyz/");
            }
        }

        internal Track ToTrack()
        {
            CatalogSource source;
            if (!Enum.TryParse(Source, out source) || string.IsNullOrWhiteSpace(Title))
                return null;
            if (source == CatalogSource.MusicBrainz && MusicBrainzCatalog.IsId(TrackId))
            {
                var song = MusicBrainzCatalog.CreateSong(TrackId, Title, Artist, 0, null).MatchedTracks[0];
                song.Length = Length;
                song.VideoId = YouTubeCatalog.IsVideoId(VideoId) ? VideoId : null;
                return song;
            }
            if (source == CatalogSource.YouTube && YouTubeCatalog.IsVideoId(VideoId))
                return YouTubeCatalog.CreateVideo(VideoId, Title, Artist).MatchedTracks[0];
            if (source == CatalogSource.Bit24)
                return new Track
                {
                    Recording = new Recording { Source = source, Id = RecordingId, Title = RecordingTitle ?? Title, Artist = Artist },
                    Id = RecordingId, Title = Title, Artist = Artist, Length = Length, Format = "FLAC",
                    Codec = LosslessFormat.Flac, Details = RecordingId == null ? null : new Uri("https://www.24bit.net/music/a/" + RecordingId)
                };
            if (source == CatalogSource.GdStudio)
            {
                string service = string.IsNullOrEmpty(GdSource) ? "netease" : GdSource;
                return new Track
                {
                    Recording = new Recording
                    {
                        Source = source, Id = RecordingId ?? TrackId, Title = RecordingTitle ?? Title,
                        Artist = Artist, Kind = CatalogKind.Song, IsSingleTrack = true,
                        Caption = Artist, Details = GdDetails(service, RecordingId)
                    },
                    Id = TrackId, Title = Title, Artist = Artist, Length = Length,
                    GdSource = service,
                    GdPicId = string.IsNullOrEmpty(GdPicId) ? TrackId : GdPicId,
                    GdLyricId = string.IsNullOrEmpty(GdLyricId) ? TrackId : GdLyricId,
                    Format = ""
                };
            }
            if (source != CatalogSource.InternetArchive && source != CatalogSource.Funkwhale && source != CatalogSource.MusicDL)
                return null;
            return new Track
            {
                Recording = new Recording { Source = source, Id = RecordingId, Title = RecordingTitle ?? Title,
                    Artist = Artist, IsSingleTrack = IsSingleTrack },
                Id = TrackId, FileName = FileName, Title = Title, Artist = Artist, Length = Length,
                NeedsLookup = true, Format = ""
            };
        }
    }
}
