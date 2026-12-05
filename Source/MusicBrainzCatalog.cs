using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Stillwave
{
    internal sealed class MusicBrainzCatalog : CatalogClient
    {
        private static readonly SemaphoreSlim RequestGate = new SemaphoreSlim(1);
        private static DateTime nextRequest;
        private const string Origin = "https://musicbrainz.org";
        private const int PageSize = 10;

        internal override string Name { get { return "MusicBrainz"; } }
        protected override bool AllowsMediaUri(Uri uri) { return false; }

        internal async Task<SearchPage> SearchAsync(string input, int page, CancellationToken cancellation)
        {
            string query = Regex.Replace(input.Trim(), @"[+\-!(){}\[\]^""~*?:\\/&|]", @"\$0");
            int offset = (page - 1) * PageSize;
            string options = "&limit=" + PageSize + "&offset=" + offset;
            var kinds = new[] { CatalogKind.Artist, CatalogKind.Album, CatalogKind.Song };
            var outcomes = await Task.WhenAll(kinds.Select(kind => SearchKindAsync(kind, input, query, options, offset, cancellation))).ConfigureAwait(false);
            var results = outcomes.Where(result => result != null).ToArray();
            if (results.Length == 0)
                throw new System.Net.Http.HttpRequestException("MusicBrainz search is temporarily unavailable.");
            return new SearchPage
            {
                Recordings = results.SelectMany(result => result.Recordings).OrderByDescending(row =>
                    new SearchMatch(input).Score(row.Title, row.Artist)).ToList(),
                Total = results.Sum(result => result.Total),
                HasNext = results.Any(result => result.HasNext)
            };
        }

        private async Task<SearchPage> SearchKindAsync(CatalogKind kind, string input, string query, string options, int offset, CancellationToken cancellation)
        {
            var page = await TrySearchKindAsync(kind, input, query, options, offset, cancellation).ConfigureAwait(false);
            if (kind != CatalogKind.Artist && (page == null || page.Total == 0 || (page.Recordings.Count == 0 && offset == 0)))
                page = await TrySearchKindAsync(kind, input, "artist:(" + query + ")", options, offset, cancellation).ConfigureAwait(false) ?? page;
            return page;
        }

        private async Task<SearchPage> TrySearchKindAsync(CatalogKind kind, string input, string query, string options, int offset, CancellationToken cancellation)
        {
            string entity = Entity(kind);
            var match = new SearchMatch(input);
            try
            {
                var root = await MusicBrainzAsync(entity + "/?query=" + Uri.EscapeDataString(query) + options, cancellation).ConfigureAwait(false);
                int count = Number(Read(root, "count"));
                var results = Objects(Read(root, entity + "s")).Where(row => Number(Read(row, "score")) >= 70)
                    .Select(row => SearchResult(row, kind)).Where(result => result != null &&
                        (kind == CatalogKind.Artist || match.Score(result.Title, result.Artist) > 0)).ToList();
                return new SearchPage { Recordings = results, Total = count, HasNext = count > offset + PageSize };
            }
            catch (System.Net.Http.HttpRequestException) { return null; }
        }

        internal override async Task<List<Track>> TracksAsync(Recording recording, CancellationToken cancellation)
        {
            if (recording.MatchedTracks != null)
                return recording.MatchedTracks;
            if (recording.Kind == CatalogKind.Artist)
            {
                var root = await MusicBrainzAsync("recording/?query=arid%3A" + recording.Id + "&limit=35", cancellation).ConfigureAwait(false);
                return Objects(Read(root, "recordings")).Select(row => Song(row, recording.Artist))
                    .Where(song => song != null).Select(song => song.MatchedTracks[0]).ToList();
            }
            if (recording.Kind != CatalogKind.Album)
                return new List<Track>();

            var releases = await MusicBrainzAsync("release?release-group=" + recording.Id + "&status=official&limit=10", cancellation).ConfigureAwait(false);
            var release = Objects(Read(releases, "releases")).FirstOrDefault(row => IsId(Text(Read(row, "id"))));
            if (release == null)
            {
                releases = await MusicBrainzAsync("release?release-group=" + recording.Id + "&limit=10", cancellation).ConfigureAwait(false);
                release = Objects(Read(releases, "releases")).FirstOrDefault(row => IsId(Text(Read(row, "id"))));
            }
            if (release == null)
                return new List<Track>();
            var album = await MusicBrainzAsync("release/" + Text(Read(release, "id")) + "?inc=recordings+artist-credits", cancellation).ConfigureAwait(false);
            return Objects(Read(album, "media")).SelectMany(media => Objects(Read(media, "tracks")))
                .Select(row => Song(Read(row, "recording") as IDictionary<string, object>, ArtistCredit(row, recording.Artist),
                    Text(Read(row, "title")), Number(Read(row, "length"))))
                .Where(song => song != null).Select(song => song.MatchedTracks[0]).ToList();
        }

        internal async Task<List<Recording>> TrendingAsync(CancellationToken cancellation)
        {
            foreach (string range in new[] { "this_week", "week" })
            {
                var uri = new Uri("https://api.listenbrainz.org/1/stats/sitewide/recordings?range=" + range + "&count=75");
                string json = await ReadAsync(uri, cancellation, true).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(json))
                    continue;
                var payload = Read(ParseJson(json), "payload") as IDictionary<string, object>;
                var distinct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var list = new List<Recording>();
                foreach (var row in Objects(Read(payload, "recordings")))
                {
                    string title = Text(Read(row, "track_name"));
                    string artist = Text(Read(row, "artist_name"));
                    string id = Text(Read(row, "recording_mbid"));
                    if (!IsId(id) || title.Length == 0 || !distinct.Add(title + "\n" + artist))
                        continue;
                    var song = CreateSong(id, title, artist, 0, Label(artist, Text(Read(row, "release_name"))));
                    string coverRelease = Text(Read(row, "caa_release_mbid"));
                    if (IsId(coverRelease))
                        song.Artwork = new Uri("https://coverartarchive.org/release/" + coverRelease + "/front-250");
                    list.Add(song);
                    if (list.Count == 24)
                        break;
                }
                if (list.Count > 0)
                    return list;
            }
            return new List<Recording>();
        }

        internal async Task<string> LinkedVideoAsync(Track track, CancellationToken cancellation)
        {
            string id = track.Id;
            if (!IsId(id))
                return null;

            // Coke Studio Pakistan's official upload for this exact MusicBrainz recording.
            if (id == "2ce3eee1-3285-47f1-ad3e-932f93477302")
                return "a18py61_F_w";

            var root = await MusicBrainzAsync("recording/" + id + "?inc=url-rels", cancellation).ConfigureAwait(false);
            return Objects(Read(root, "relations"))
                .Where(row => Text(Read(row, "type")) == "free streaming" || Text(Read(row, "type")) == "video")
                .Select(row => YouTubeCatalog.VideoId(Text(Read(Read(row, "url") as IDictionary<string, object>, "resource"))))
                .FirstOrDefault(video => video != null);
        }

        private async Task<IDictionary<string, object>> MusicBrainzAsync(string path, CancellationToken cancellation)
        {
            await RequestGate.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                TimeSpan delay = nextRequest - DateTime.UtcNow;
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, cancellation).ConfigureAwait(false);
                return ParseJson(await ReadAsync(new Uri(Origin + "/ws/2/" + path +
                    (path.Contains("?") ? "&" : "?") + "fmt=json"), cancellation, retryBusy: true).ConfigureAwait(false));
            }
            finally
            {
                nextRequest = DateTime.UtcNow.AddMilliseconds(1100);
                RequestGate.Release();
            }
        }

        private static Recording SearchResult(IDictionary<string, object> row, CatalogKind kind)
        {
            if (kind == CatalogKind.Song)
                return Song(row, "");
            string title = Text(Read(row, kind == CatalogKind.Artist ? "name" : "title"));
            string id = Text(Read(row, "id"));
            if (!IsId(id) || title.Length == 0)
                return null;
            string artist = kind == CatalogKind.Artist ? title : ArtistCredit(row, "");
            return new Recording
            {
                Id = id, Title = title, Artist = artist, Source = CatalogSource.MusicBrainz, Kind = kind,
                Details = new Uri(Origin + "/" + Entity(kind) + "/" + id),
                Caption = kind == CatalogKind.Artist ? Label("Artist", Text(Read(row, "disambiguation"))) :
                    Label("Album", artist, Text(Read(row, "first-release-date")))
            };
        }

        private static Recording Song(IDictionary<string, object> row, string artist, string displayTitle = null, int length = 0)
        {
            string id = Text(Read(row, "id"));
            string title = string.IsNullOrEmpty(displayTitle) ? Text(Read(row, "title")) : displayTitle;
            if (!IsId(id) || title.Length == 0)
                return null;
            return CreateSong(id, title, ArtistCredit(row, artist), length > 0 ? length : Number(Read(row, "length")), null);
        }

        internal static Recording CreateSong(string id, string title, string artist, int milliseconds, string caption)
        {
            var recording = new Recording
            {
                Id = id, Title = title, Artist = artist, Kind = CatalogKind.Song, Source = CatalogSource.MusicBrainz,
                Details = new Uri(Origin + "/recording/" + id), Caption = caption ?? Label("Song", artist), IsSingleTrack = true
            };
            recording.MatchedTracks = new List<Track>
            {
                new Track
                {
                    Id = id, Title = title, Artist = artist, Recording = recording, Format = "",
                    Length = milliseconds > 0 ? Track.FormatTime(TimeSpan.FromMilliseconds(milliseconds)) : ""
                }
            };
            return recording;
        }

        private static string ArtistCredit(IDictionary<string, object> row, string fallback)
        {
            string result = string.Concat(Objects(Read(row, "artist-credit")).Select(credit =>
                Text(Read(credit, "name")) + (Read(credit, "joinphrase") as string)));
            return result.Length > 0 ? result : fallback;
        }

        private static string Entity(CatalogKind kind)
        {
            return kind == CatalogKind.Artist ? "artist" : kind == CatalogKind.Album ? "release-group" : "recording";
        }

        private static string Label(params string[] parts)
        {
            return string.Join("  ·  ", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
        }

        private static int Number(object input)
        {
            int result;
            return int.TryParse(Text(input), out result) ? result : 0;
        }

        internal static bool IsId(string value)
        {
            Guid id;
            return Guid.TryParseExact(value, "D", out id);
        }
    }
}
