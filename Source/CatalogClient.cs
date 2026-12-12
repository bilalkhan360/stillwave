using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Stillwave
{
    internal abstract class CatalogClient : IDisposable
    {
        private readonly HttpClient http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(18),
            MaxResponseContentBufferSize = 24 * 1024 * 1024
        };

        protected CatalogClient()
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Stillwave/1.8 (personal Windows music player)");
        }

        internal abstract string Name { get; }
        internal abstract Task<List<Track>> TracksAsync(Recording recording, CancellationToken cancellation);

        protected abstract bool AllowsMediaUri(Uri uri);

        protected async Task<string> ReadAsync(Uri uri, CancellationToken cancellation, bool allowMissingPage = false, bool retryBusy = false)
        {
            for (int attempt = 0; ; attempt++)
            {
                TimeSpan delay;
                using (var request = new HttpRequestMessage(HttpMethod.Get, uri))
                {
                    request.Headers.Accept.ParseAdd("application/json");
                    using (var response = await http.SendAsync(request, cancellation).ConfigureAwait(false))
                    {
                        if (allowMissingPage && response.StatusCode == HttpStatusCode.NotFound)
                            return null;
                        var retryAfter = response.Headers.RetryAfter;
                        delay = retryAfter == null ? TimeSpan.FromSeconds(1.2) :
                            retryAfter.Delta ?? ((retryAfter.Date ?? DateTimeOffset.UtcNow) - DateTimeOffset.UtcNow);
                        if (!retryBusy || attempt > 0 || delay > TimeSpan.FromSeconds(3) ||
                            (response.StatusCode != HttpStatusCode.ServiceUnavailable && (int)response.StatusCode != 429))
                        {
                            response.EnsureSuccessStatusCode();
                            return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        }
                    }
                }
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1200, delay.TotalMilliseconds)), cancellation).ConfigureAwait(false);
            }
        }

        private async Task<HttpResponseMessage> OpenMediaAsync(Uri uri, CancellationToken cancellation, int? rangeEnd = null)
        {
            for (int hop = 0; hop < 6; hop++)
            {
                if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || !AllowsMediaUri(uri))
                    throw new FormatException("The track redirected outside its music source.");

                HttpResponseMessage response;
                using (var request = new HttpRequestMessage(HttpMethod.Get, uri))
                {
                    if (rangeEnd.HasValue)
                        request.Headers.Range = new RangeHeaderValue(0, rangeEnd.Value);
                    response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
                }
                int status = (int)response.StatusCode;
                if (status < 300 || status >= 400 || response.Headers.Location == null)
                    return response;

                using (response)
                    uri = new Uri(uri, response.Headers.Location);
            }
            throw new HttpRequestException("The track exceeded the redirect limit.");
        }

        protected async Task<Uri> ResolvePublicFlacAsync(Uri uri, CancellationToken cancellation)
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                try
                {
                    using (var response = await OpenMediaAsync(uri, timeout.Token, 3).ConfigureAwait(false))
                    {
                        var range = response.Content.Headers.ContentRange;
                        var delivery = response.RequestMessage == null ? null : response.RequestMessage.RequestUri;
                        if (response.StatusCode != HttpStatusCode.PartialContent || range == null || range.Unit != "bytes" ||
                            range.From != 0 || range.To != 3 || range.Length.GetValueOrDefault() <= 4 || delivery == null ||
                            delivery.Query.Length != 0 || !delivery.AbsolutePath.EndsWith(".flac", StringComparison.OrdinalIgnoreCase))
                            return null;

                        using (var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (timeout.Token.Register(stream.Dispose))
                        {
                            var header = new byte[4];
                            if (await ReadHeaderAsync(stream, header, timeout.Token).ConfigureAwait(false) &&
                                LosslessAudio.HasHeader(LosslessFormat.Flac, header))
                                return delivery;
                        }
                    }
                }
                catch (Exception error)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (!(error is HttpRequestException || error is IOException || error is OperationCanceledException ||
                        error is ObjectDisposedException || error is FormatException))
                        throw;
                }
                return null;
            }
        }

        internal async Task<string> BufferTrackAsync(Track track, IProgress<long> progress, CancellationToken cancellation)
        {
            var format = track.Codec;
            string extension = format.HasValue ? LosslessAudio.Extension(format.Value) : ".audio";
            string path = Path.Combine(Path.GetTempPath(), "stillwave-" + Guid.NewGuid().ToString("N") + extension);
            var cleanup = cancellation.Register(() => DeleteBuffer(path));
            try
            {
                using (var timed = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                using (var response = await OpenMediaAsync(track.Stream, timed.Token).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    try
                    {
                        using (var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (timed.Token.Register(stream.Dispose))
                        {
                            await CopyAudioAsync(stream, path, format, response.Content.Headers.ContentLength, progress, timed).ConfigureAwait(false);
                        }
                    }
                    catch
                    {
                        timed.Token.ThrowIfCancellationRequested();
                        throw;
                    }
                    timed.Token.ThrowIfCancellationRequested();
                }

                string playable;
                if (format.HasValue)
                    playable = await LosslessAudio.PrepareForPlaybackAsync(path, format.Value, cancellation).ConfigureAwait(false);
                else
                {
                    var decoded = await DecodedAudio.FromFileAsync(path, cancellation).ConfigureAwait(false);
                    playable = decoded.FilePath;
                    track.VerifiedFormat = decoded.Format;
                }
                if (playable != path)
                    DeleteBuffer(path);
                path = playable;
                cancellation.ThrowIfCancellationRequested();
                return path;
            }
            catch
            {
                DeleteBuffer(path);
                throw;
            }
            finally
            {
                cleanup.Dispose();
            }
        }

        private static async Task CopyAudioAsync(Stream stream, string path, LosslessFormat? format, long? expected,
            IProgress<long> progress, CancellationTokenSource timed)
        {
            timed.CancelAfter(TimeSpan.FromSeconds(30));
            var signature = new byte[format.HasValue ? (format.Value == LosslessFormat.Flac ? 4 : 12) : 0];
            if (format.HasValue && (!await ReadHeaderAsync(stream, signature, timed.Token).ConfigureAwait(false) ||
                !LosslessAudio.HasHeader(format.Value, signature)))
                throw LosslessAudio.InvalidAudio(format.Value);

            using (var buffer = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Delete, 65536, FileOptions.Asynchronous))
            using (timed.Token.Register(() => DeleteBuffer(path)))
            {
                await buffer.WriteAsync(signature, 0, signature.Length, timed.Token).ConfigureAwait(false);
                var data = new byte[65536];
                var update = Stopwatch.StartNew();
                int count;
                while ((count = await stream.ReadAsync(data, 0, data.Length, timed.Token).ConfigureAwait(false)) > 0)
                {
                    timed.CancelAfter(TimeSpan.FromSeconds(30));
                    await buffer.WriteAsync(data, 0, count, timed.Token).ConfigureAwait(false);
                    if (update.ElapsedMilliseconds >= 250)
                    {
                        progress.Report(buffer.Position);
                        update.Restart();
                    }
                }
                if (expected.HasValue && expected.Value != buffer.Position)
                    throw new IOException("The download ended before the entire track arrived.");
            }
        }

        private static async Task<bool> ReadHeaderAsync(Stream stream, byte[] header, CancellationToken cancellation)
        {
            for (int received = 0; received < header.Length; )
            {
                int count = await stream.ReadAsync(header, received, header.Length - received, cancellation).ConfigureAwait(false);
                if (count == 0)
                    return false;
                received += count;
            }
            return true;
        }

        internal static void DeleteBuffer(string path)
        {
            if (path == null)
                return;
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        protected static IDictionary<string, object> ParseJson(string json)
        {
            var serializer = new JavaScriptSerializer { MaxJsonLength = 24 * 1024 * 1024 };
            var result = serializer.DeserializeObject(json) as IDictionary<string, object>;
            if (result == null)
                throw new FormatException("The music source returned an invalid response.");
            return result;
        }

        protected static object Read(IDictionary<string, object> row, string field)
        {
            object value;
            return row != null && row.TryGetValue(field, out value) ? value : null;
        }

        protected static string Text(object value)
        {
            return string.Join(", ", Strings(value));
        }

        protected static IEnumerable<string> Strings(object value)
        {
            var items = value as object[] ?? new[] { value };
            return items.Select(item => WebUtility.HtmlDecode(Convert.ToString(item, CultureInfo.InvariantCulture)).Trim())
                .Where(item => item.Length > 0);
        }

        protected static IEnumerable<IDictionary<string, object>> Objects(object value)
        {
            return (value as object[] ?? new object[0]).OfType<IDictionary<string, object>>();
        }

        public void Dispose()
        {
            http.Dispose();
        }
    }

    internal enum CatalogSource { InternetArchive, Funkwhale, MusicDL, Bit24, All, MusicBrainz, YouTube, GdStudio }
    internal enum CatalogKind { Source, Artist, Album, Song }

    internal sealed class SearchMatch
    {
        private static readonly Regex Word = new Regex(@"[\p{L}\p{M}\p{Nd}]+");
        private readonly string[] words;
        private readonly string phrase;

        internal SearchMatch(string input)
        {
            words = Words(input);
            phrase = string.Join(" ", words);
        }

        internal int Score(params string[] fields)
        {
            if (words.Length == 0)
                return 0;

            var fieldWords = fields.Select(Words).ToArray();
            var phrases = fieldWords.Select(tokens => string.Join(" ", tokens)).ToArray();
            if (phrases.Contains(phrase))
                return 3;
            if (phrases.Any(value => (" " + value + " ").Contains(" " + phrase + " ")))
                return 2;

            var available = new HashSet<string>(fieldWords.SelectMany(tokens => tokens));
            return words.All(available.Contains) ? 1 : 0;
        }

        private static string[] Words(string value)
        {
            return Word.Matches((value ?? "").Normalize(NormalizationForm.FormKC).ToLowerInvariant())
                .Cast<Match>().Select(match => match.Value).ToArray();
        }
    }

    internal sealed class SearchPage
    {
        internal List<Recording> Recordings { get; set; }
        internal int Total { get; set; }
        internal bool BroadSearch { get; set; }
        internal bool HasNext { get; set; }
    }

    public sealed class Recording : INotifyPropertyChanged
    {
        internal string Id { get; set; }
        internal Uri Details { get; set; }
        internal CatalogSource Source { get; set; }
        internal CatalogKind Kind { get; set; }
        internal string Artist { get; set; }
        internal bool IsSingleTrack { get; set; }
        internal string MatchedTrackId { get; set; }
        internal List<Track> MatchedTracks { get; set; }
        public string Title { get; set; }
        public string Caption { get; set; }

        /// <summary>
        /// Notifying, because GD Studio resolves cover art one call per row after the results
        /// are already on screen; without this the thumbnails would only appear on a re-bind.
        /// </summary>
        private Uri artwork;
        public Uri Artwork
        {
            get { return artwork; }
            set
            {
                if (artwork == value)
                    return;
                artwork = value;
                var handler = PropertyChanged;
                if (handler != null)
                    handler(this, new PropertyChangedEventArgs("Artwork"));
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;
    }

    public sealed class Track : INotifyPropertyChanged
    {
        internal Recording Recording { get; set; }
        internal string Id { get; set; }
        internal string FileName { get; set; }
        /// <summary>
        /// A file already on disk that plays as-is. Set for the Local playlist rows, where the
        /// audio is a permanent download and no catalog has to be asked for anything.
        /// </summary>
        internal string LocalPath { get; set; }
        public string Artist { get; set; }
        internal string VideoId { get; set; }
        /// <summary>Which GD Studio service this row came from, e.g. "netease" or "tidal".</summary>
        internal string GdSource { get; set; }
        internal string GdPicId { get; set; }
        internal string GdLyricId { get; set; }
        internal SavedTrack SavedFrom { get; set; }
        internal bool NeedsLookup { get; set; }
        internal Uri Stream { get; set; }
        internal Uri Details { get; set; }
        internal LosslessFormat? Codec { get; set; }
        public string Title { get; set; }
        public string Format { get; set; }
        public string Length { get; set; }
        internal bool IsPlayable { get { return LocalPath != null || Stream != null || VideoId != null || NeedsLookup || Recording.Source == CatalogSource.MusicBrainz ||
            Recording.Source == CatalogSource.Bit24 || Recording.Source == CatalogSource.GdStudio; } }
        internal string VerifiedFormat { get; set; }
        internal string PlaybackFormat { get { return VerifiedFormat ?? (Codec == LosslessFormat.Alac ? "ALAC" : Format); } }

        /// <summary>
        /// Whether this track sits in Liked songs. The row template lights the heart from this,
        /// so it has to raise a change or a like would not show until the list was rebuilt.
        /// </summary>
        private bool liked;
        public bool Liked
        {
            get { return liked; }
            set
            {
                if (liked == value)
                    return;
                liked = value;
                Raise("Liked");
            }
        }

        /// <summary>True once a permanent copy exists in the music folder.</summary>
        private bool downloaded;
        public bool Downloaded
        {
            get { return downloaded; }
            set
            {
                if (downloaded == value)
                    return;
                downloaded = value;
                Raise("Downloaded");
            }
        }

        /// <summary>
        /// The key a saved file is indexed under. A GD Studio id is only unique inside its own
        /// service — NetEase's 123 and Tidal's 123 are different songs — so the service name is
        /// part of the key. 24bit ids are already global, so they stay bare.
        /// </summary>
        internal string DownloadKey
        {
            get { return string.IsNullOrEmpty(GdSource) ? Id : GdSource + "-" + Id; }
        }

        /// <summary>
        /// Whether this row has a permanent-save path at all. 24bit and GD Studio do: 24bit
        /// promotes its playback cache and validates a FLAC header, and GD Studio hands over the
        /// link its own resolver already minted. Nothing else in the app can honour a request to
        /// write a file — Internet Archive, Funkwhale, MusicDL and the rest are streamed only. The
        /// button is bound to this so it is never offered where it would only answer "not for
        /// this source".
        /// </summary>
        public bool CanDownload
        {
            get
            {
                return this.Recording != null &&
                    (this.Recording.Source == CatalogSource.Bit24 || this.Recording.Source == CatalogSource.GdStudio);
            }
        }

        /// <summary>True while a permanent download is in flight, so the button can show it.</summary>
        private bool downloading;
        public bool Downloading
        {
            get { return downloading; }
            set
            {
                if (downloading == value)
                    return;
                downloading = value;
                Raise("Downloading");
            }
        }

        internal string Lyrics { get; set; }

        public event PropertyChangedEventHandler PropertyChanged;

        private void Raise(string name)
        {
            var handler = PropertyChanged;
            if (handler != null)
                handler(this, new PropertyChangedEventArgs(name));
        }

        internal static string FormatTime(TimeSpan span)
        {
            return span.TotalHours >= 1 ? span.ToString(@"h\:mm\:ss") : span.ToString(@"m\:ss");
        }
    }
}
