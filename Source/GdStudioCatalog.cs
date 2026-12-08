using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Stillwave
{
    /// <summary>
    /// The GD Studio catalogue: one endpoint in front of seven streaming services.
    ///
    /// Everything is a GET on <c>api.php</c> with a <c>types=</c> selector — search, url, pic,
    /// lyric and playlist. Four mirrors serve the same data, so a host that is having a bad day
    /// is skipped rather than failing the whole search.
    ///
    /// The url endpoint answers at a requested bitrate and falls back downwards on its own, and
    /// a lossless reply is a plain FLAC on NetEase's CDN, so the real bit depth and sample rate
    /// are read out of the stream's STREAMINFO block instead of being trusted from the label.
    /// </summary>
    internal sealed class GdStudioCatalog : CatalogClient
    {
        internal static readonly string[] UpstreamIds =
        {
            "netease", "migu", "ytmusic", "tidal", "spotify", "qobuz", "ximalaya"
        };

        internal static readonly string[] UpstreamLabels =
        {
            "NetEase", "Migu", "YouTube Music", "Tidal", "Spotify", "Qobuz", "Ximalaya"
        };

        /// <summary>NetEase's own charts, addressed as playlists.</summary>
        internal static readonly string[][] Charts =
        {
            new[] { "3778678", "Hot songs", "NetEase hot chart · refreshed daily" },
            new[] { "3779629", "New releases", "NetEase new releases chart" },
            new[] { "19723756", "Soaring", "NetEase viral chart" },
            new[] { "2884035", "Originals", "NetEase original chart" }
        };

        private static readonly string[] Mirrors =
        {
            "https://music-api.gdstudio.xyz/api.php",
            "https://music-api-cn.gdstudio.xyz/api.php",
            "https://music-api-hk.gdstudio.xyz/api.php",
            "https://music-api-us.gdstudio.xyz/api.php"
        };

        private const int PageSize = 20;

        private readonly HttpClient api = new HttpClient { Timeout = TimeSpan.FromSeconds(16) };
        private static readonly Regex Stamp = new Regex(@"\[(\d{1,2}):(\d{2})(?:[.:](\d{1,3}))?\]");

        internal GdStudioCatalog()
        {
            // The service wants to look like the web player, which is a browser, not a player.
            api.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
            api.DefaultRequestHeaders.TryAddWithoutValidation("Accept",
                "application/json, text/javascript, */*; q=0.01");
            api.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
            api.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://music.gdstudio.xyz/");
            Upstream = "netease";
            Quality = 999;
        }

        internal override string Name { get { return "GD Studio"; } }

        /// <summary>Which of the seven services to search. Defaults to NetEase.</summary>
        internal string Upstream { get; set; }

        /// <summary>999 asks for lossless, 320 and 128 for MP3. Falls back downwards.</summary>
        internal int Quality { get; set; }

        internal string UpstreamLabel
        {
            get
            {
                int index = Array.IndexOf(UpstreamIds, Upstream);
                return index < 0 ? Upstream : UpstreamLabels[index];
            }
        }

        /// <summary>
        /// The catalogue hands out plain https CDN links whose hosts differ per service and
        /// per edge node, so the host cannot be pinned the way a single-service source can.
        /// </summary>
        protected override bool AllowsMediaUri(Uri uri)
        {
            return uri.Scheme == Uri.UriSchemeHttps;
        }

        // ------------------------------------------------------------------ transport

        private async Task<string> GetAsync(string query, CancellationToken cancellation)
        {
            Exception last = null;
            foreach (string mirror in Mirrors)
            {
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    using (var request = new HttpRequestMessage(HttpMethod.Get, mirror + "?" + query))
                    using (var response = await api.SendAsync(request, cancellation).ConfigureAwait(false))
                    {
                        string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        if (!response.IsSuccessStatusCode || string.IsNullOrWhiteSpace(body))
                        {
                            last = new HttpRequestException("The music service returned " + (int)response.StatusCode + ".");
                            continue;
                        }
                        // A mirror in trouble answers with an HTML error page, not JSON.
                        if (body.TrimStart().StartsWith("<", StringComparison.Ordinal))
                        {
                            last = new HttpRequestException("The music service is busy right now.");
                            continue;
                        }
                        return body;
                    }
                }
                catch (HttpRequestException error) { last = error; }
                catch (TaskCanceledException error)
                {
                    if (cancellation.IsCancellationRequested)
                        throw;
                    last = error;
                }
            }
            throw last as HttpRequestException ?? new HttpRequestException("Couldn't reach the music service.");
        }

        // ------------------------------------------------------------------ parsing

        private static object ParseAny(string json)
        {
            var serializer = new JavaScriptSerializer { MaxJsonLength = 24 * 1024 * 1024 };
            return serializer.DeserializeObject(json);
        }

        /// <summary>
        /// Search answers with a bare array; the other endpoints answer with an object. Both
        /// shapes are unwrapped here so a caller never has to know which one it got.
        /// </summary>
        private static IEnumerable<IDictionary<string, object>> Rows(string json)
        {
            object parsed = ParseAny(json);
            var array = parsed as object[];
            if (array != null)
                return array.OfType<IDictionary<string, object>>();

            var root = parsed as IDictionary<string, object>;
            if (root == null)
                return Enumerable.Empty<IDictionary<string, object>>();
            foreach (string key in new[] { "result", "data", "songs", "list", "items", "tracks" })
            {
                var nested = Read(root, key) as object[];
                if (nested != null)
                    return nested.OfType<IDictionary<string, object>>();
            }
            return Enumerable.Empty<IDictionary<string, object>>();
        }

        private static string Artist(IDictionary<string, object> row)
        {
            string direct = ArtistValue(Read(row, "artist"));
            if (direct.Length > 0)
                return direct;
            // NetEase's raw shape names the artist array "ar".
            var ar = Read(row, "ar") as object[];
            if (ar != null)
                return string.Join(", ", ar.OfType<IDictionary<string, object>>()
                    .Select(item => Text(Read(item, "name"))).Where(name => name.Length > 0));
            return "";
        }

        private static string ArtistValue(object value)
        {
            var items = value as object[];
            if (items == null)
                return Text(value);
            var names = new List<string>();
            foreach (var item in items)
            {
                var map = item as IDictionary<string, object>;
                string name = map != null ? Text(Read(map, "name")) : Text(item);
                if (name.Length > 0)
                    names.Add(name);
            }
            return string.Join(", ", names);
        }

        private static string Album(IDictionary<string, object> row)
        {
            string direct = Text(Read(row, "album"));
            if (direct.Length > 0)
                return direct;
            var al = Read(row, "al") as IDictionary<string, object>;
            return al == null ? "" : Text(Read(al, "name"));
        }

        private static string PictureId(IDictionary<string, object> row, string fallback)
        {
            string direct = Text(Read(row, "pic_id"));
            if (direct.Length > 0)
                return direct;
            var al = Read(row, "al") as IDictionary<string, object>;
            long pic = Number64(al == null ? null : Read(al, "pic"));
            return pic > 0 ? pic.ToString(CultureInfo.InvariantCulture) : fallback;
        }

        private static int Seconds(IDictionary<string, object> row)
        {
            var extra = Read(row, "extra_data") as IDictionary<string, object>;
            int seconds = Number(extra == null ? null : Read(extra, "duration"));
            if (seconds <= 0)
                seconds = Number(Read(row, "duration"));
            if (seconds <= 0)
            {
                int milliseconds = Number(Read(row, "dt"));
                if (milliseconds > 0)
                    seconds = milliseconds / 1000;
            }
            // A few services answer in milliseconds under the same key.
            if (seconds > 36000)
                seconds /= 1000;
            return seconds;
        }

        private static int Number(object value)
        {
            int result;
            return int.TryParse(Text(value), NumberStyles.Integer, CultureInfo.InvariantCulture, out result) ? result : 0;
        }

        private static long Number64(object value)
        {
            long result;
            return long.TryParse(Text(value), NumberStyles.Integer, CultureInfo.InvariantCulture, out result) ? result : 0;
        }

        private static string Label(params string[] parts)
        {
            return string.Join("  ·  ", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
        }

        // ------------------------------------------------------------------ search

        internal async Task<SearchPage> SearchAsync(string input, int page, CancellationToken cancellation)
        {
            string keyword = input.Trim();
            string query = "types=search&count=" + PageSize + "&source=" + Uri.EscapeDataString(Upstream) +
                "&pages=" + page + "&name=" + Uri.EscapeDataString(keyword);
            var rows = Rows(await GetAsync(query, cancellation).ConfigureAwait(false)).ToList();
            var recordings = rows.Select(row => ToRecording(row, Upstream)).Where(row => row != null).ToList();
            Bit24Catalog.Log("gd search '" + keyword + "' -> " + recordings.Count + " kept of " + rows.Count + " rows");
            FillArtwork(recordings, cancellation);
            return new SearchPage
            {
                Recordings = recordings,
                Total = recordings.Count,
                HasNext = rows.Count >= PageSize
            };
        }

        /// <summary>Loads one of <see cref="Charts"/> as a normal result list.</summary>
        internal async Task<List<Recording>> ChartAsync(string id, CancellationToken cancellation)
        {
            string body = await GetAsync("types=playlist&id=" + Uri.EscapeDataString(id), cancellation).ConfigureAwait(false);
            object parsed = ParseAny(body);
            var root = parsed as IDictionary<string, object>;
            var playlist = root == null ? null : Read(root, "playlist") as IDictionary<string, object>;
            var rows = playlist == null ? Rows(body).ToList() : RowsOf(playlist).ToList();
            var recordings = rows.Select(row => ToRecording(row, "netease")).Where(row => row != null).ToList();
            FillArtwork(recordings, cancellation);
            return recordings;
        }

        private static IEnumerable<IDictionary<string, object>> RowsOf(IDictionary<string, object> playlist)
        {
            var tracks = Read(playlist, "tracks") as object[];
            if (tracks != null)
                return tracks.OfType<IDictionary<string, object>>();
            var songs = Read(playlist, "songs") as object[];
            return songs == null ? Enumerable.Empty<IDictionary<string, object>>() : songs.OfType<IDictionary<string, object>>();
        }

        private static Recording ToRecording(IDictionary<string, object> row, string defaultSource)
        {
            string id = Text(Read(row, "id"));
            string title = Text(Read(row, "name"));
            if (id.Length == 0 || title.Length == 0)
                return null;

            string source = Text(Read(row, "source"));
            if (source.Length == 0)
                source = defaultSource;
            string urlId = Text(Read(row, "url_id"));
            if (urlId.Length == 0)
                urlId = id;
            string lyricId = Text(Read(row, "lyric_id"));
            if (lyricId.Length == 0)
                lyricId = id;
            int seconds = Seconds(row);
            string artist = Artist(row);

            var recording = new Recording
            {
                Id = urlId,
                Title = title,
                Artist = artist,
                Source = CatalogSource.GdStudio,
                Kind = CatalogKind.Song,
                Caption = Label(UpstreamLabelFor(source), artist, Album(row)),
                IsSingleTrack = true,
                Details = new Uri("https://music.163.com/#/song?id=" + Uri.EscapeDataString(id))
            };
            recording.MatchedTracks = new List<Track>
            {
                new Track
                {
                    Id = urlId,
                    Title = title,
                    Artist = artist,
                    Recording = recording,
                    GdSource = source,
                    GdPicId = PictureId(row, id),
                    GdLyricId = lyricId,
                    Format = "",
                    Length = seconds > 0 ? Track.FormatTime(TimeSpan.FromSeconds(seconds)) : ""
                }
            };
            return recording;
        }

        private static string UpstreamLabelFor(string id)
        {
            int index = Array.IndexOf(UpstreamIds, id);
            return index < 0 ? id : UpstreamLabels[index];
        }

        // ------------------------------------------------------------------ artwork

        /// <summary>
        /// Artwork is a second call per row and the service answers 503 to a burst of them, so
        /// the covers are fetched a few at a time after the results are already on screen and
        /// each row lights up as its picture arrives. Four at once with one retry fills a full
        /// page in about five seconds; unbounded, most of the page comes back empty.
        /// </summary>
        private async void FillArtwork(List<Recording> recordings, CancellationToken cancellation)
        {
            try
            {
                var jobs = recordings.Select(recording => FillOneArtworkAsync(recording, cancellation));
                await Task.WhenAll(jobs).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                Bit24Catalog.Log("gd artwork stopped: " + error.Message);
            }
        }

        private async Task FillOneArtworkAsync(Recording recording, CancellationToken cancellation)
        {
            try
            {
                var track = recording.MatchedTracks == null || recording.MatchedTracks.Count == 0
                    ? null : recording.MatchedTracks[0];
                if (track == null)
                    return;
                Uri art = await PictureAsync(track.GdSource, track.GdPicId, cancellation).ConfigureAwait(false);
                if (art != null)
                    recording.Artwork = art;
            }
            catch (Exception)
            {
            }
        }

        private static readonly SemaphoreSlim PictureGate = new SemaphoreSlim(4);

        private async Task<Uri> PictureAsync(string source, string pictureId, CancellationToken cancellation)
        {
            if (string.IsNullOrEmpty(pictureId))
                return null;

            await PictureGate.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                    {
                        timeout.CancelAfter(TimeSpan.FromSeconds(9));
                        try
                        {
                            string body = await GetAsync("types=pic&source=" + Uri.EscapeDataString(source) +
                                "&id=" + Uri.EscapeDataString(pictureId) + "&size=500", timeout.Token).ConfigureAwait(false);
                            var root = ParseAny(body) as IDictionary<string, object>;
                            string url = Text(Read(root, "url"));
                            Uri uri;
                            if (Uri.TryCreate(url, UriKind.Absolute, out uri) && uri.Scheme == Uri.UriSchemeHttps)
                                return uri;
                        }
                        catch (OperationCanceledException)
                        {
                            if (cancellation.IsCancellationRequested)
                                throw;
                        }
                        catch (Exception)
                        {
                        }
                    }
                    await Task.Delay(260, cancellation).ConfigureAwait(false);
                }
                return null;
            }
            finally
            {
                PictureGate.Release();
            }
        }

        // ------------------------------------------------------------------ playback

        /// <summary>
        /// Fills in <see cref="Track.Stream"/> and the real format. Returns false when the
        /// service has no file at any bitrate, which is the caller's cue to try the backup.
        /// </summary>
        internal async Task<bool> PrepareAsync(Track track, CancellationToken cancellation)
        {
            if (track == null || track.Recording == null)
                return false;
            if (track.Stream != null)
                return true;

            string source = string.IsNullOrEmpty(track.GdSource) ? Upstream : track.GdSource;
            foreach (int bitrate in Bitrates(Quality))
            {
                cancellation.ThrowIfCancellationRequested();
                string query = "types=url&source=" + Uri.EscapeDataString(source) +
                    "&id=" + Uri.EscapeDataString(track.Id) + "&br=" + bitrate;
                try
                {
                    string body = await GetAsync(query, cancellation).ConfigureAwait(false);
                    var root = ParseAny(body) as IDictionary<string, object>;
                    string url = Text(Read(root, "url"));
                    Uri uri;
                    if (url.Length == 0 || !Uri.TryCreate(url, UriKind.Absolute, out uri) ||
                        uri.Scheme != Uri.UriSchemeHttps)
                        continue;

                    track.Stream = uri;
                    bool flac = uri.AbsolutePath.EndsWith(".flac", StringComparison.OrdinalIgnoreCase);
                    track.Codec = flac ? LosslessFormat.Flac : (LosslessFormat?)null;
                    int reported = Number(Read(root, "br"));

                    if (flac)
                    {
                        int[] info = await ProbeFlacAsync(uri, cancellation).ConfigureAwait(false);
                        track.Format = info == null
                            ? "FLAC"
                            : "FLAC · " + info[1] + "-bit · " + Khz(info[0]);
                        track.VerifiedFormat = track.Format;
                    }
                    else
                    {
                        track.Format = "MP3" + (reported > 0 ? " · " + reported + " kbps" : "");
                    }
                    return true;
                }
                catch (HttpRequestException error)
                {
                    Bit24Catalog.Log("gd url " + track.Id + " at " + bitrate + ": " + error.Message);
                }
            }
            return false;
        }

        private static IEnumerable<int> Bitrates(int quality)
        {
            if (quality >= 999)
                return new[] { 999, 320, 128 };
            if (quality >= 320)
                return new[] { 320, 128 };
            return new[] { 128 };
        }

        internal override Task<List<Track>> TracksAsync(Recording recording, CancellationToken cancellation)
        {
            return Task.FromResult(recording.MatchedTracks ?? new List<Track>());
        }

        // ------------------------------------------------------------------ quality

        /// <summary>
        /// Reads STREAMINFO (bytes 18-21 of a FLAC header) with a four-byte range request, so a
        /// 43 MB master costs one small call to describe accurately.
        /// </summary>
        private async Task<int[]> ProbeFlacAsync(Uri uri, CancellationToken cancellation)
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                try
                {
                    using (var request = new HttpRequestMessage(HttpMethod.Get, uri))
                    {
                        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 63);
                        using (var response = await api.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false))
                        {
                            if (!response.IsSuccessStatusCode)
                                return null;
                            using (var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                            {
                                var header = new byte[64];
                                int received = 0;
                                while (received < header.Length)
                                {
                                    int count = await stream.ReadAsync(header, received, header.Length - received, timeout.Token).ConfigureAwait(false);
                                    if (count == 0)
                                        break;
                                    received += count;
                                }
                                return received < 42 ? null : StreamInfo(header);
                            }
                        }
                    }
                }
                catch (Exception)
                {
                    return null;
                }
            }
        }

        /// <summary>@return {sampleRate, bitsPerSample}, or null when it is not a FLAC header.</summary>
        private static int[] StreamInfo(byte[] header)
        {
            if (header[0] != (byte)'f' || header[1] != (byte)'L' || header[2] != (byte)'a' || header[3] != (byte)'C')
                return null;
            if ((header[4] & 0x7F) != 0)
                return null;
            int b18 = header[18] & 0xFF, b19 = header[19] & 0xFF, b20 = header[20] & 0xFF, b21 = header[21] & 0xFF;
            int sampleRate = (b18 << 12) | (b19 << 4) | (b20 >> 4);
            int bits = (((b20 & 0x01) << 4) | (b21 >> 4)) + 1;
            if (sampleRate <= 0 || bits < 4 || bits > 32)
                return null;
            return new[] { sampleRate, bits };
        }

        private static string Khz(int hertz)
        {
            double value = hertz / 1000.0;
            return Math.Abs(value - Math.Round(value)) < 0.05
                ? ((int)Math.Round(value)).ToString(CultureInfo.InvariantCulture) + " kHz"
                : value.ToString("0.0", CultureInfo.InvariantCulture) + " kHz";
        }

        // ------------------------------------------------------------------ lyrics

        /// <summary>
        /// The service's own lyric, with a translated line folded onto the original, and lrclib
        /// as the fallback the web player uses. Returns null when neither has anything.
        ///
        /// Some songs have only a credit line ("作曲 : …") at the service. That is technically a
        /// lyric payload but shows the listener nothing, so a thin answer is treated as no
        /// answer and lrclib gets the last word.
        /// </summary>
        internal async Task<string> LyricsAsync(Track track, CancellationToken cancellation)
        {
            if (track == null)
                return null;
            string source = string.IsNullOrEmpty(track.GdSource) ? Upstream : track.GdSource;
            string best = null;
            int bestLines = 0;

            if (!string.IsNullOrEmpty(track.GdLyricId))
            {
                try
                {
                    string body = await GetAsync("types=lyric&source=" + Uri.EscapeDataString(source) +
                        "&id=" + Uri.EscapeDataString(track.GdLyricId), cancellation).ConfigureAwait(false);
                    var root = ParseAny(body) as IDictionary<string, object>;
                    string lyric = Text(Read(root, "lyric"));
                    if (lyric.Length > 0)
                    {
                        string merged = Merge(lyric, Text(Read(root, "tlyric")));
                        bestLines = Lrc.Parse(merged).Count;
                        if (bestLines > 0)
                            best = merged;
                    }
                }
                catch (HttpRequestException)
                {
                }
            }

            if (bestLines >= 4)
                return best;

            string auxiliary = await LrclibAsync(track, cancellation).ConfigureAwait(false);
            if (auxiliary != null && Lrc.Parse(auxiliary).Count > bestLines)
                return auxiliary;
            return best;
        }

        private async Task<string> LrclibAsync(Track track, CancellationToken cancellation)
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                try
                {
                    string url = "https://lrclib.net/api/get?artist_name=" + Uri.EscapeDataString(track.Artist ?? "") +
                        "&track_name=" + Uri.EscapeDataString(track.Title ?? "");
                    using (var request = new HttpRequestMessage(HttpMethod.Get, url))
                    using (var response = await api.SendAsync(request, timeout.Token).ConfigureAwait(false))
                    {
                        if (!response.IsSuccessStatusCode)
                            return null;
                        var root = ParseAny(await response.Content.ReadAsStringAsync().ConfigureAwait(false)) as IDictionary<string, object>;
                        string synced = Text(Read(root, "syncedLyrics"));
                        return synced.Length > 0 ? synced : null;
                    }
                }
                catch (Exception)
                {
                    return null;
                }
            }
        }

        /// <summary>Appends each translated line to the original that shares its timestamp.</summary>
        private static string Merge(string lyric, string translation)
        {
            if (string.IsNullOrWhiteSpace(translation))
                return lyric;

            var translated = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string line in translation.Replace("\r", "").Split('\n'))
            {
                var stamp = Stamp.Match(line);
                if (!stamp.Success)
                    continue;
                string text = Stamp.Replace(line, "").Trim();
                if (text.Length > 0)
                    translated[Key(stamp)] = text;
            }
            if (translated.Count == 0)
                return lyric;

            var output = new StringBuilder();
            foreach (string line in lyric.Replace("\r", "").Split('\n'))
            {
                var stamp = Stamp.Match(line);
                string extra;
                output.Append(line);
                if (stamp.Success && translated.TryGetValue(Key(stamp), out extra))
                    output.Append("  ·  ").Append(extra);
                output.Append('\n');
            }
            return output.ToString();
        }

        private static string Key(Match stamp)
        {
            return stamp.Groups[1].Value + ":" + stamp.Groups[2].Value;
        }
    }
}
