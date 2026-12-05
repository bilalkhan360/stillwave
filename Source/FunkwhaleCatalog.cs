using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Stillwave
{
    internal sealed class FunkwhaleCatalog : CatalogClient
    {
        private const int PageSize = 50;
        private const int PagesPerSearch = 6;
        private static readonly Uri Origin = new Uri("https://open.audio/");
        private static readonly Regex UploadPath = new Regex(@"\A/api/v2/listen/[0-9a-f-]{36}/\?upload=[0-9a-f-]{36}\z", RegexOptions.IgnoreCase);

        internal override string Name { get { return "Funkwhale"; } }

        protected override bool AllowsMediaUri(Uri uri)
        {
            return uri.Host == Origin.Host || (uri.Host == "s3.eu-central-2.wasabisys.com" &&
                uri.AbsolutePath.StartsWith("/open-audio/", StringComparison.Ordinal));
        }

        internal async Task<SearchPage> SearchAsync(string input, int page, CancellationToken cancellation)
        {
            input = input.Trim();
            string filter = "q=" + Uri.EscapeDataString(input);
            int firstPage = (page - 1) * PagesPerSearch + 1;
            string firstJson = await ReadAsync(ListUri(filter, firstPage), cancellation, firstPage > 1).ConfigureAwait(false);
            if (firstJson == null)
                return new SearchPage { Recordings = new List<Recording>() };

            var first = ParseJson(firstJson);
            if (!HasNextPage(first))
                return SearchResults(new[] { first }, input);

            int count = ReadNumber(Read(first, "count"), firstPage * PageSize);
            int remaining = Math.Min(PagesPerSearch - 1, (count - 1) / PageSize + 1 - firstPage);
            if (remaining <= 0)
                return SearchResults(new[] { first }, input);

            var reads = Enumerable.Range(firstPage + 1, remaining)
                .Select(next => ReadAsync(ListUri(filter, next), cancellation, true));
            var otherPages = await Task.WhenAll(reads).ConfigureAwait(false);
            var pages = new[] { first }.Concat(otherPages.Where(json => json != null).Select(ParseJson)).ToList();
            return SearchResults(pages, input);
        }

        internal override async Task<List<Track>> TracksAsync(Recording recording, CancellationToken cancellation)
        {
            if (recording.IsSingleTrack)
            {
                var uri = new Uri(Origin, "api/v2/tracks/" + Uri.EscapeDataString(recording.Id) + "/");
                var candidate = ParseTrack(ParseJson(await ReadAsync(uri, cancellation).ConfigureAwait(false)));
                return candidate == null ? new List<Track>() : new List<Track> { candidate.ToTrack(recording) };
            }

            var albumTracks = new List<Candidate>();
            for (int page = 1; ; page++)
            {
                var uri = ListUri("album=" + Uri.EscapeDataString(recording.Id), page);
                var json = ParseJson(await ReadAsync(uri, cancellation).ConfigureAwait(false));
                albumTracks.AddRange(PlayableTracks(json).Where(track => track.AlbumId == recording.Id));
                if (!HasNextPage(json))
                    break;
            }
            return albumTracks.GroupBy(track => track.Id).Select(group => group.First())
                .OrderBy(track => track.Disc).ThenBy(track => track.Position).ThenBy(track => track.Title)
                .Select(track => track.ToTrack(recording)).ToList();
        }

        private static Uri ListUri(string filter, int page)
        {
            return new Uri(Origin, "api/v2/tracks/?page_size=" + PageSize + "&page=" + page + "&" + filter);
        }

        internal static SearchPage ParseSearch(string json, string input)
        {
            return SearchResults(new[] { ParseJson(json) }, input);
        }

        private static SearchPage SearchResults(IList<IDictionary<string, object>> pages, string input)
        {
            var results = new List<Recording>();
            foreach (var group in pages.SelectMany(PlayableTracks).GroupBy(track => track.AlbumId ?? "track-" + track.Id))
            {
                var matched = group.FirstOrDefault(track => track.Title.IndexOf(input, StringComparison.OrdinalIgnoreCase) >= 0);
                var first = matched ?? group.First();
                bool single = first.AlbumId == null;
                string id = single ? first.Id : first.AlbumId;
                string kind = single ? "track" : "album";
                var caption = new[] { first.Artist, matched != null && !single ? matched.Title : "", "Open Audio" };
                results.Add(new Recording
                {
                    Source = CatalogSource.Funkwhale,
                    Id = id,
                    Title = single ? first.Title : first.AlbumTitle,
                    Artist = first.Artist,
                    IsSingleTrack = single,
                    MatchedTrackId = matched == null ? null : matched.Id,
                    Caption = string.Join("  ·  ", caption.Where(value => value.Length > 0)),
                    Details = new Uri(Origin, "library/" + kind + "s/" + id)
                });
            }
            return new SearchPage { Recordings = results, Total = results.Count, HasNext = HasNextPage(pages[pages.Count - 1]) };
        }

        private static bool HasNextPage(IDictionary<string, object> listing)
        {
            return !string.IsNullOrEmpty(Read(listing, "next") as string);
        }

        private static IEnumerable<Candidate> PlayableTracks(IDictionary<string, object> listing)
        {
            var results = Read(listing, "results") as object[];
            if (results == null)
                throw new FormatException("Open Audio did not return search results.");
            return Objects(results).Select(ParseTrack).Where(track => track != null);
        }

        private static Candidate ParseTrack(IDictionary<string, object> row)
        {
            string id = PositiveId(Read(row, "id"));
            if (id == null || !object.Equals(Read(row, "is_playable"), true))
                return null;

            var upload = Objects(Read(row, "uploads")).Select(item => new
            {
                Path = Read(item, "listen_url") as string,
                Codec = LosslessAudio.UploadFormat(Text(Read(item, "mimetype")), Text(Read(item, "codec"))),
                Duration = Text(Read(item, "duration"))
            }).Where(item => item.Codec.HasValue && item.Path != null && UploadPath.IsMatch(item.Path))
                .OrderBy(item => item.Codec.Value).FirstOrDefault();
            if (upload == null)
                return null;

            var album = Read(row, "album") as IDictionary<string, object>;
            string artist = string.Join(", ", Objects(Read(album ?? row, "artist_credit"))
                .Select(credit => Text(Read(credit, "credit"))).Where(name => name.Length != 0));
            if (artist.Length == 0)
                artist = Text(Read(Read(row, "artist") as IDictionary<string, object>, "name"));

            string title = Text(Read(row, "title"));
            string albumTitle = Text(Read(album, "title"));
            double seconds;
            string length = double.TryParse(upload.Duration, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds) &&
                seconds > 0 && seconds < TimeSpan.FromDays(1).TotalSeconds ? Track.FormatTime(TimeSpan.FromSeconds(seconds)) : "";
            return new Candidate
            {
                Id = id,
                Title = title.Length != 0 ? title : "Untitled track",
                AlbumId = albumTitle.Length != 0 ? PositiveId(Read(album, "id")) : null,
                AlbumTitle = albumTitle,
                Artist = artist,
                Codec = upload.Codec.Value,
                Disc = ReadNumber(Read(row, "disc_number"), 1),
                Position = ReadNumber(Read(row, "position"), int.MaxValue),
                Length = length,
                Stream = new Uri(Origin, upload.Path)
            };
        }

        private static string PositiveId(object input)
        {
            int value = ReadNumber(input, 0);
            return value > 0 ? value.ToString(CultureInfo.InvariantCulture) : null;
        }

        private static int ReadNumber(object input, int fallback)
        {
            int value;
            return int.TryParse(Text(input), NumberStyles.None, CultureInfo.InvariantCulture, out value) && value > 0 ? value : fallback;
        }

        private sealed class Candidate
        {
            internal string Id;
            internal string Title;
            internal string AlbumId;
            internal string AlbumTitle;
            internal string Artist;
            internal int Disc;
            internal int Position;
            internal string Length;
            internal LosslessFormat Codec;
            internal Uri Stream;

            internal Track ToTrack(Recording recording)
            {
                return new Track { Recording = recording, Id = Id, Title = Title, Artist = Artist, Codec = Codec, Format = LosslessAudio.Label(Codec), Length = Length, Stream = Stream };
            }
        }
    }
}
