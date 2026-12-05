using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Stillwave
{
    internal sealed class ArchiveCatalog : CatalogClient
    {
        internal const int PageSize = 30;
        private const string Origin = "https://archive.org";
        private const string CatalogFilter = "mediatype:(audio OR etree) AND (collection:etree OR collection:netlabels OR collection:78rpm OR collection:hifidelity) AND format:(FLAC OR \"24bit Flac\" OR WAVE OR AIFF OR ALAC OR \"Apple Lossless Audio\") AND NOT access-restricted-item:true AND NOT stream_only:true";
        private static readonly Regex IdentifierPattern = new Regex(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,199}\z");
        private static readonly Regex SearchWords = new Regex(@"[\p{L}\p{M}\p{Nd}][\p{L}\p{M}\p{Nd}'’]*");
        internal override string Name { get { return "Internet Archive"; } }

        protected override bool AllowsMediaUri(Uri uri)
        {
            return uri.Host == "archive.org" || uri.Host.EndsWith(".archive.org", StringComparison.Ordinal);
        }

        internal Task<Uri> ResolvePlaybackUriAsync(Track track, CancellationToken cancellation)
        {
            return track.Codec == LosslessFormat.Flac ? ResolvePublicFlacAsync(track.Stream, cancellation) : Task.FromResult<Uri>(null);
        }

        internal static Uri SearchUri(string input, int page, bool broadSearch)
        {
            var words = SearchWords.Matches(input).Cast<Match>().Take(16)
                .Select(match => "\"" + match.Value + "\"").ToList();
            if (words.Count == 0)
                return null;

            string terms = string.Join(" AND ", broadSearch ? words : words.Select(word =>
                "(title:" + word + " OR creator:" + word + ")"));
            return new Uri(Origin + "/advancedsearch.php?output=json&rows=" + PageSize + "&page=" + page +
                "&fl%5B%5D=identifier&fl%5B%5D=title&fl%5B%5D=creator&fl%5B%5D=collection&fl%5B%5D=date&q=" +
                Uri.EscapeDataString(CatalogFilter + " AND (" + terms + ")"));
        }

        internal async Task<SearchPage> SearchAsync(string input, int page, bool? broadSearch, CancellationToken cancellation)
        {
            var result = ParseSearch(await ReadAsync(SearchUri(input, page, broadSearch == true), cancellation).ConfigureAwait(false));
            if (broadSearch == null && result.Total == 0)
            {
                result = ParseSearch(await ReadAsync(SearchUri(input, page, true), cancellation).ConfigureAwait(false));
                broadSearch = true;
            }
            result.BroadSearch = broadSearch == true;
            result.HasNext = page * PageSize < result.Total;
            if (result.BroadSearch)
                foreach (var recording in result.Recordings)
                    recording.Caption += "  ·  Archive text match";
            return result;
        }

        internal override async Task<List<Track>> TracksAsync(Recording recording, CancellationToken cancellation)
        {
            var uri = new Uri(Origin + "/metadata/" + Uri.EscapeDataString(recording.Id));
            return ParseTracks(recording, await ReadAsync(uri, cancellation).ConfigureAwait(false));
        }

        internal static SearchPage ParseSearch(string json)
        {
            var root = ParseJson(json);
            var response = Read(root, "response") as IDictionary<string, object>;
            if (response == null)
                throw new FormatException("The Archive did not return search results.");

            var recordings = new List<Recording>();
            foreach (var row in Objects(Read(response, "docs")))
            {
                string id = Text(Read(row, "identifier"));
                if (!IdentifierPattern.IsMatch(id))
                    continue;

                var collections = Strings(Read(row, "collection"));
                string source = collections.Contains("etree") ? "Live Music Archive" :
                    collections.Contains("78rpm") ? "78 RPM recordings" :
                    collections.Contains("hifidelity") ? "Internet Archive Hi Fidelity" : "Netlabels";
                string title = Text(Read(row, "title"));
                string creator = Text(Read(row, "creator"));
                string date = Text(Read(row, "date"));
                string year = Regex.IsMatch(date, @"^\d{4}(?:-|$)") ? date.Substring(0, 4) : "";
                recordings.Add(new Recording
                {
                    Id = id,
                    Title = title.Length > 0 ? title : id,
                    Artist = creator,
                    Caption = string.Join("  ·  ", new[] { creator, year, source }.Where(value => value.Length > 0)),
                    Details = new Uri(Origin + "/details/" + Uri.EscapeDataString(id))
                });
            }

            int total;
            int.TryParse(Text(Read(response, "numFound")), NumberStyles.None, CultureInfo.InvariantCulture, out total);
            return new SearchPage { Recordings = recordings, Total = Math.Max(total, recordings.Count) };
        }

        internal static List<Track> ParseTracks(Recording recording, string json)
        {
            var root = ParseJson(json);
            var metadata = Read(root, "metadata") as IDictionary<string, object>;
            var tracks = new List<Track>();
            if (metadata == null || Flag(root, "is_dark") || Flag(metadata, "access-restricted-item") ||
                Flag(metadata, "stream_only") || Flag(root, "isRestricted"))
                return tracks;

            foreach (var file in Objects(Read(root, "files")))
            {
                string name = Read(file, "name") as string;
                if (string.IsNullOrEmpty(name) || Flag(file, "private") || Flag(file, "restricted"))
                    continue;

                var segments = name.Split('/');
                if (segments.Any(part => part.Length == 0 || part == "." || part == ".." || part.Contains("\\")))
                    continue;

                string title = Text(Read(file, "title"));
                string format = Text(Read(file, "format"));
                string filename = segments.Last();
                int dot = filename.LastIndexOf('.');
                var codec = dot > 0 ? LosslessAudio.ListedFormat(filename.Substring(dot), format) : null;
                if (!codec.HasValue)
                    continue;
                tracks.Add(new Track
                {
                    Title = title.Length > 0 ? title : filename.Substring(0, dot),
                    Artist = Text(Read(file, "creator")),
                    Recording = recording,
                    FileName = name,
                    Codec = codec.Value,
                    Format = TrackLabel(codec.Value, format),
                    Length = FormatLength(Text(Read(file, "length"))),
                    Stream = new Uri(Origin + "/download/" + Uri.EscapeDataString(recording.Id) + "/" +
                        string.Join("/", segments.Select(Uri.EscapeDataString)))
                });
            }
            return tracks.OrderBy(track => track.FileName.IndexOf("rip as one", StringComparison.OrdinalIgnoreCase) >= 0)
                .ThenBy(track => track.FileName, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static string TrackLabel(LosslessFormat codec, string archiveFormat)
        {
            if (codec == LosslessFormat.Flac && (archiveFormat.IndexOf("24bit", StringComparison.OrdinalIgnoreCase) >= 0 ||
                archiveFormat.IndexOf("24-bit", StringComparison.OrdinalIgnoreCase) >= 0))
                return "24-bit FLAC";
            // The Archive sometimes assigns this label to AAC in an M4A container.
            if (codec == LosslessFormat.Alac && !string.Equals(archiveFormat, "ALAC", StringComparison.OrdinalIgnoreCase))
                return "M4A";
            return LosslessAudio.Label(codec);
        }

        private static string FormatLength(string value)
        {
            double seconds;
            if (double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out seconds) &&
                seconds > 0 && seconds < TimeSpan.FromDays(1).TotalSeconds)
                return Track.FormatTime(TimeSpan.FromSeconds(seconds));

            TimeSpan time;
            if (value.Contains(":") && TimeSpan.TryParseExact(value, new[] { @"m\:ss", @"mm\:ss", @"h\:mm\:ss", @"hh\:mm\:ss" },
                CultureInfo.InvariantCulture, out time))
                return Track.FormatTime(time);
            return "";
        }

        private static bool Flag(IDictionary<string, object> row, string field)
        {
            string value = Text(Read(row, field)).ToLowerInvariant();
            return value == "true" || value == "1" || value == "yes";
        }

    }
}
