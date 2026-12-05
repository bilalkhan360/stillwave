using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace Stillwave
{
    internal sealed class YouTubeCatalog : CatalogClient
    {
        private static readonly Regex IdFormat = new Regex(@"\A[A-Za-z0-9_-]{11}\z", RegexOptions.CultureInvariant);

        internal override string Name { get { return "YouTube"; } }
        protected override bool AllowsMediaUri(Uri uri) { return false; }

        internal override Task<List<Track>> TracksAsync(Recording recording, CancellationToken cancellation)
        {
            return Task.FromResult(recording.MatchedTracks);
        }

        internal async Task<Recording> LookupVideoAsync(string id, CancellationToken cancellation)
        {
            string url = "https://www.youtube.com/oembed?format=json&url=" + Uri.EscapeDataString(WatchUri(id).AbsoluteUri);
            try
            {
                var data = ParseJson(await ReadAsync(new Uri(url), cancellation).ConfigureAwait(false));
                string title = Text(Read(data, "title"));
                if (title.Length > 0)
                    return CreateVideo(id, title, Text(Read(data, "author_name")));
            }
            catch (HttpRequestException) { }
            catch (FormatException) { }
            return CreateVideo(id, "YouTube video " + id, "");
        }

        internal static Recording CreateVideo(string id, string title, string channel)
        {
            var recording = new Recording
            {
                Id = id, Title = title, Artist = channel, Source = CatalogSource.YouTube, Kind = CatalogKind.Song,
                Details = WatchUri(id), Caption = string.IsNullOrWhiteSpace(channel) ? "YouTube" : channel + "  ·  YouTube",
                IsSingleTrack = true
            };
            recording.MatchedTracks = new List<Track>
            {
                new Track { Id = id, Recording = recording, VideoId = id, Details = recording.Details,
                    Title = title, Artist = channel, Format = "YouTube", Length = "" }
            };
            return recording;
        }

        internal static string SearchText(Track track)
        {
            return (track.Artist + " " + track.Title).Trim();
        }

        internal static Uri WatchUri(string id)
        {
            return new Uri("https://www.youtube.com/watch?v=" + id);
        }

        internal static Uri SearchUri(string query)
        {
            return new Uri("https://www.youtube.com/results?search_query=" + Uri.EscapeDataString(query));
        }

        internal static bool IsVideoId(string id)
        {
            return id != null && IdFormat.IsMatch(id);
        }

        internal static string VideoId(string value)
        {
            Uri uri;
            if (!Uri.TryCreate(value, UriKind.Absolute, out uri) || uri.Scheme != Uri.UriSchemeHttps ||
                !uri.IsDefaultPort || uri.UserInfo.Length != 0)
                return null;

            string id = null;
            string[] parts = uri.AbsolutePath.Trim('/').Split('/');
            switch (uri.IdnHost)
            {
                case "youtu.be":
                    if (parts.Length == 1)
                        id = parts[0];
                    break;
                case "www.youtube.com":
                case "m.youtube.com":
                case "music.youtube.com":
                case "youtube.com":
                    if (parts.Length == 1 && parts[0] == "watch")
                        id = HttpUtility.ParseQueryString(uri.Query)["v"];
                    else if (parts.Length == 2 && (parts[0] == "embed" || parts[0] == "shorts" || parts[0] == "live"))
                        id = parts[1];
                    break;
            }
            return IsVideoId(id) ? id : null;
        }
    }
}
