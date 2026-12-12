using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Stillwave
{
    /// <summary>
    /// A failure in the 24bit browser bridge rather than in an HTTP call.
    /// It derives from <see cref="HttpRequestException"/> so the existing recovery paths that
    /// treat that type as "expected, not a crash" keep working, but it is a distinct type so
    /// the status line can show what actually went wrong instead of blaming the network.
    /// </summary>
    internal sealed class BridgeException : HttpRequestException
    {
        internal BridgeException(string message) : base(message) { }
    }

    /// <summary>
    /// 24bit.net sits behind a Cloudflare Turnstile check, and each track page carries a
    /// lossless delivery URL that is a plain bearer token on NetEase's CDN for roughly
    /// twenty-five minutes.
    /// So this catalog keeps a real Chrome alive (through the patched CDP in Bit24Bridge)
    /// purely to earn and hold the clearance, reads the URL out of the track page, then hands
    /// it to the native player and keeps a local copy so a track never costs a second fetch.
    /// </summary>
    internal sealed class Bit24Catalog : CatalogClient, IDisposable
    {
        private const string Origin = "https://www.24bit.net";
        private const string ApiRoot = Origin + "/api";
        private static readonly TimeSpan UrlLifetime = TimeSpan.FromMinutes(20);
        private static readonly TimeSpan DownloadBudget = TimeSpan.FromSeconds(240);
        private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(300);

        private readonly object gate = new object();
        private readonly HttpClient client = new HttpClient();
        private Process bridge;
        private bool closed;
        private string userAgent;
        private Dictionary<string, string> jar;
        private bool started;

        internal Bit24Catalog()
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            Directory.CreateDirectory(CacheDirectory);
            Migrate();

            // This shell (and some launchers) export both HTTPS_PROXY and https_proxy.
            // ProcessStartInfo.EnvironmentVariables is filled from the parent on first read and
            // stores keys case-insensitively, so the twin throws while the block is built — before
            // any of it can be patched. Dropping the lowercase alias here is the only place early
            // enough to help, and Python prefers the uppercase spelling anyway.
            foreach (string lower in new[] { "http_proxy", "https_proxy", "all_proxy" })
            {
                string upper = lower.ToUpperInvariant();
                if (Environment.GetEnvironmentVariable(upper) != null &&
                    Environment.GetEnvironmentVariable(lower) != null)
                    Environment.SetEnvironmentVariable(lower, null);
            }
        }


        internal override string Name { get { return "24bit"; } }

        internal static readonly string CacheDirectory = Path.Combine(LibraryStore.DirectoryPath, "bit24");
        private static readonly string IndexPath = Path.Combine(CacheDirectory, "minted.json");
        private static readonly string LogPath = Path.Combine(CacheDirectory, "log.txt");

        /// <summary>
        /// Where downloaded audio lives. A music folder beside the running exe keeps the files
        /// browsable and portable instead of buried in LocalAppData, and because it is derived
        /// from the process rather than hardcoded, either of the two exes gets its own folder.
        /// The URL index and the log stay in the cache folder: they are not music.
        /// </summary>
        internal static readonly string MusicDirectory = ResolveMusicDirectory();
        private static readonly string FilesPath = Path.Combine(MusicDirectory, "index.json");

        /// <summary>
        /// Where playback downloads land. This is the throwaway copy: it exists so a second play
        /// costs nothing, and it is evicted on a budget. Nothing here is meant to be kept, which is
        /// why it sits under the cache folder rather than beside the exe.
        /// </summary>
        internal static readonly string BufferDirectory = Path.Combine(CacheDirectory, "buffer");

        /// <summary>How much cached audio may pile up before the oldest of it is dropped.</summary>
        private const long BufferBudget = 3L * 1024 * 1024 * 1024;
        private static readonly TimeSpan BufferAge = TimeSpan.FromDays(30);

        private static readonly string LyricsPath = Path.Combine(CacheDirectory, "lyrics.json");
        private static readonly string TitlesPath = Path.Combine(CacheDirectory, "titles.json");

        /// <summary>
        /// Picks the music folder, falling back to the cache folder when it cannot be used. This
        /// runs during type initialisation, where an escaping exception would poison every later
        /// reference to this class, so nothing is allowed to escape: a read-only install or a
        /// locked path must cost the browsable folder, never the whole catalog.
        /// </summary>
        private static string ResolveMusicDirectory()
        {
            try
            {
                string root = AppDomain.CurrentDomain.BaseDirectory;
                if (root != null && root.Length != 0)
                {
                    string wanted = Path.Combine(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), "music");
                    Directory.CreateDirectory(wanted);
                    // Existing is not the same as writable. Prove it now, with a probe file, rather
                    // than discovering it half way through a download.
                    string probe = Path.Combine(wanted, ".write-probe");
                    File.WriteAllText(probe, "");
                    File.Delete(probe);
                    return wanted;
                }
            }
            catch (Exception) { }
            return CacheDirectory;
        }

        internal static void Log(string message)
        {
            try { File.AppendAllText(LogPath, DateTime.Now.ToString("HH:mm:ss.fff") + "  " + message + Environment.NewLine); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        protected override bool AllowsMediaUri(Uri uri)
        {
            return uri.Host == "music.126.net" || uri.Host.EndsWith(".music.126.net", StringComparison.OrdinalIgnoreCase);
        }

        // ---------- session ----------

        private async Task EnsureAsync()
        {
            // Only the first call may launch. Asking the bridge to start twice makes it try to
            // reopen the same profile while its own Chrome already owns it.
            if (started && userAgent != null && jar != null)
                return;
            await CallAsync("start", null, CancellationToken.None).ConfigureAwait(false);
            started = true;
        }

        private async Task EnsureAsync(bool renew)
        {
            if (!renew && userAgent != null && jar != null)
                return;
            await RpcAsync("cookie", null, CancellationToken.None).ConfigureAwait(false);
        }

        /// <summary>
        /// One request to the bridge. The bridge holds the whole browser, so a call is only
        /// valid while the process is alive; a dead child is replaced on the spot.
        /// </summary>
        private async Task<Dictionary<string, object>> RpcAsync(string command, IDictionary<string, object> body,
            CancellationToken cancellation)
        {
            Task<Dictionary<string, object>> reply;
            lock (gate)
            {
                if (bridge == null || bridge.HasExited)
                {
                    if (closed)
                        throw new InvalidOperationException("24bit is closed.");
                    // A dead child's Chrome may still be shutting down and holding the profile
                    // lock, so give it a moment before starting a replacement.
                    if (bridge != null)
                        bridge.WaitForExit(4000);
                    Log("starting browser bridge");
                    bridge = StartBridge();
                }
                reply = SendAsync(bridge, command, body, cancellation);
            }
            return await reply.ConfigureAwait(false);
        }

        private static Process StartBridge()
        {
            string python = MusicDlCatalog.ResolvePython("patchright");
            Log("interpreter " + (python ?? "none"));
            if (python == null)
                throw new InvalidOperationException(
                    "24bit could not start its browser bridge. Stillwave ships a bundled Python " +
                    "runtime with patchright, so this usually means that runtime was blocked or " +
                    "removed by an antivirus. Reinstalling Stillwave restores it. " +
                    "Details are in " + Path.Combine(CacheDirectory, "log.txt") + ".");

            string script = Path.Combine(Path.GetTempPath(), "stillwave-bit24-" + Process.GetCurrentProcess().Id + ".py");
            File.WriteAllText(script, ReadBridgeResource());

            var start = new ProcessStartInfo(python, "-u \"" + script + "\"")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            // The parent block carries HTTPS_PROXY and https_proxy; ProcessStartInfo keeps them as
            // distinct, case-sensitive keys and throws while populating. The failure happens on the
            // very first read, so the block is emptied and rebuilt rather than patched.
            MusicDlCatalog.ApplyEnvironment(start);
            Process child = Process.Start(start);
            Log("bridge up, pid " + child.Id);
            PumpErrors(child);
            return child;
        }

        /// <summary>
        /// Mirrors the bridge's stderr into the log as it arrives. Without this a bridge that
        /// warns and then hangs looks identical to one that was never asked anything, and the
        /// stream would only ever be read after the process had already died.
        /// </summary>
        private static void PumpErrors(Process child)
        {
            Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        string line = await child.StandardError.ReadLineAsync().ConfigureAwait(false);
                        if (line == null)
                            return;
                        Log("bridge stderr: " + line);
                    }
                }
                catch (Exception) { }
            });
        }

        private static string ReadBridgeResource()
        {
            using (var stream = typeof(Bit24Catalog).Assembly
                .GetManifestResourceStream("Stillwave.Bit24Bridge.py"))
            {
                if (stream == null)
                    throw new InvalidOperationException("The 24bit bridge script is missing from the build.");
                using (var reader = new StreamReader(stream))
                    return reader.ReadToEnd();
            }
        }

        private static async Task<Dictionary<string, object>> SendAsync(Process child, string command,
            IDictionary<string, object> body, CancellationToken cancellation)
        {
            var message = new Dictionary<string, object> { { "cmd", command } };
            if (body != null)
                foreach (var pair in body)
                    message[pair.Key] = pair.Value;

            // The pipe is plain bytes and the child decodes stdin as UTF-8, but StandardInput
            // writes with the console code page. Escaping every non-ASCII character keeps the
            // payload 7-bit, so a Chinese query survives whatever the console thinks it is.
            string json = new JavaScriptSerializer().Serialize(message);
            var escaped = new StringBuilder(json.Length + 16);
            foreach (char character in json)
                escaped.Append(character <= 127 ? character.ToString() : "\\u" + ((int)character).ToString("x4"));
            json = escaped.ToString();

            Log("-> " + command + " (" + json.Length + " bytes)");
            try { await child.StandardInput.WriteLineAsync(json).ConfigureAwait(false); }
            catch (IOException) { throw new BridgeException("The 24bit browser bridge closed."); }
            await child.StandardInput.FlushAsync().ConfigureAwait(false);

            string line = await ReadLineAsync(child, cancellation).ConfigureAwait(false);
            var response = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(line);
            object ok;
            response.TryGetValue("ok", out ok);
            if (!(ok is bool) || !(bool)ok)
            {
                object message2;
                response.TryGetValue("error", out message2);
                throw new BridgeException(UnwrapBridgeError(Convert.ToString(message2)));
            }
            return response;
        }

        /// <summary>
        /// The bridge reports a failure as "TypeName: message". The type is useful in the log
        /// and noise in the status line, so only the message is carried into the exception.
        /// </summary>
        private static string UnwrapBridgeError(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return "The 24bit browser bridge failed.";
            raw = raw.Trim();
            int colon = raw.IndexOf(": ", StringComparison.Ordinal);
            if (colon > 0)
            {
                string head = raw.Substring(0, colon);
                if (head.Length <= 40 && head.EndsWith("Error", StringComparison.Ordinal))
                    return raw.Substring(colon + 2).Trim();
            }
            return raw;
        }

        /// <summary>
        /// StandardOutput has no cancellable read, so the wait runs beside a timer; a timeout
        /// leaves the pending read parked, which is fine because the bridge writes one line
        /// per command.
        /// </summary>
        private static async Task<string> ReadLineAsync(Process child, CancellationToken cancellation)
        {
            Task<string> read = ReadRawLineAsync(child);
            Task finished = await Task.WhenAny(read, Task.Delay(CallBudget, cancellation)).ConfigureAwait(false);
            if (finished != read)
            {
                cancellation.ThrowIfCancellationRequested();
                Log("bridge silent, " + (child.HasExited ? "exited " + child.ExitCode : "still alive"));
                // The read stays parked, so the late reply would be handed to the *next* command
                // and the two would answer each other's questions. Retiring the child is the only
                // way to keep the pipe honest; the next call starts a fresh one.
                Retire(child);
                throw new BridgeException("24bit did not answer in time.");
            }
            string line = await read.ConfigureAwait(false);
            if (line == null)
            {
                Log("bridge ended: " + DrainError(child));
                throw new BridgeException("The 24bit browser bridge stopped.");
            }
            return line;
        }

        /// <summary>
        /// Reads one line straight off the byte stream. The stream is never wrapped in a decoder,
        /// so a stance on unicode cannot stall the read while a reply sits in the pipe.
        /// </summary>
        private static async Task<string> ReadRawLineAsync(Process child)
        {
            var buffer = new List<byte>(256);
            var one = new byte[1];
            var stream = child.StandardOutput.BaseStream;
            while (true)
            {
                int got = await stream.ReadAsync(one, 0, 1).ConfigureAwait(false);
                if (got == 0)
                    return buffer.Count == 0 ? null : Encoding.UTF8.GetString(buffer.ToArray());
                if (one[0] == 10)
                    return Encoding.UTF8.GetString(buffer.ToArray());
                buffer.Add(one[0]);
            }
        }

        /// <summary>
        /// Ends a bridge that stopped answering. Closing stdin first lets it close its Chrome
        /// cleanly, which releases the profile lock; killing it outright would strand that
        /// Chrome and force the next launch onto a throwaway profile.
        /// </summary>
        private static void Retire(Process child)
        {
            try
            {
                child.StandardInput.Close();
                if (!child.WaitForExit(4000))
                    child.Kill();
            }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
            catch (IOException) { }
        }

        /// <summary>Reads whatever the bridge wrote to stderr so a crash is explainable.</summary>
        private static string DrainError(Process child)
        {
            try
            {
                if (!child.HasExited)
                    return "still running";
                string text = child.StandardError.ReadToEnd();
                return child.ExitCode + ": " + (text.Length > 300 ? text.Substring(text.Length - 300) : text);
            }
            catch (InvalidOperationException) { return "unreadable"; }
            catch (IOException) { return "unreadable"; }
        }

        private async Task<Dictionary<string, object>> CallAsync(string command, IDictionary<string, object> body,
            CancellationToken cancellation)
        {
            var answer = await RpcAsync(command, body, cancellation).ConfigureAwait(false);
            if (answer.ContainsKey("cookies"))
                RememberCookies(answer);
            return answer;
        }

        private void RememberCookies(Dictionary<string, object> answer)
        {
            object agent;
            if (answer.TryGetValue("ua", out agent))
                userAgent = Convert.ToString(agent);

            var list = new Dictionary<string, string>();
            object raw;
            if (answer.TryGetValue("cookies", out raw))
            {
                var map = raw as Dictionary<string, object>;
                if (map != null)
                    foreach (var pair in map)
                        if (pair.Key != "__cf_bm")
                            list[pair.Key] = Convert.ToString(pair.Value);
            }
            jar = list;
        }

        /// <summary>The JSON body of a POSTed API call, with one renewal if the clearance lapsed.</summary>
        private async Task<string> PostAsync(string path, object body, CancellationToken cancellation)
        {
            string text = await PostOnceAsync(path, body, cancellation).ConfigureAwait(false);
            if (text.IndexOf("<!DOCTYPE html", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                Log(path + " refused, renewing clearance");
                userAgent = null;
                jar = null;
                await EnsureAsync(true);
                text = await PostOnceAsync(path, body, cancellation).ConfigureAwait(false);
            }
            return text;
        }

        private async Task<string> PostOnceAsync(string path, object body, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            await EnsureAsync();

            string payload = new JavaScriptSerializer().Serialize(body);
            var serializer = new JavaScriptSerializer();
            var command = new Dictionary<string, object>
            {
                { "path", ApiRoot + path },
                { "body", serializer.Deserialize<Dictionary<string, object>>(payload) }
            };

            var answer = await RpcAsync("api", command, cancellation).ConfigureAwait(false);
            string text = Convert.ToString(answer["text"]) ?? "";
            Log(path + " -> " + (text.Length > 160 ? text.Substring(0, 160) : text));
            return text;
        }

        /// <summary>The cookie header rebuilt from the last clearance, minus the volatile bits.</summary>
        private string CookieHeader()
        {
            var copy = jar;
            if (copy == null || copy.Count == 0)
                return "";
            return string.Join("; ", copy.Select(pair => pair.Key + "=" + pair.Value));
        }

        private static string Quote(string value)
        {
            var serializer = new JavaScriptSerializer();
            return serializer.Serialize(value);
        }

        /// <summary>ExecuteScriptAsync answers with a JSON literal; unwrap one level of string encoding.</summary>
        private static string Unquote(string raw)
        {
            if (string.IsNullOrEmpty(raw) || raw[0] != '"')
                return raw ?? "";
            try { return new JavaScriptSerializer().Deserialize<string>(raw); }
            catch (ArgumentException) { return raw; }
        }

        // ---------- search ----------

        internal async Task<SearchPage> SearchAsync(string input, CancellationToken cancellation)
        {
            await EnsureAsync();
            cancellation.ThrowIfCancellationRequested();
            string query = input.Trim();
            var match = new SearchMatch(query);
            var seen = new HashSet<string>();
            var songs = new List<KeyValuePair<int, Recording>>();
            BridgeException trouble = null;

            foreach (string endpoint in new[] { "searchOnlineMusicOne", "searchOnlineMusicTwo" })
            {
                string raw;
                try { raw = await PostAsync("/player/" + endpoint, new { keyword = query, page = 1 }, cancellation); }
                catch (BridgeException error)
                {
                    // The bridge owns the whole browser, so a second endpoint would fail the same
                    // way. Remember it, and let it surface below only if nothing was collected —
                    // swallowing it turned "the bridge is broken" into "no matches found".
                    Log("search " + endpoint + " failed: " + error.Message);
                    if (trouble == null)
                        trouble = error;
                    continue;
                }
                catch (HttpRequestException error) { Log("search " + endpoint + " failed: " + error.Message); continue; }

                foreach (var row in Objects(Read(ParseOrEmpty(raw), "result")))                {
                    string id = Text(Read(row, "id"));
                    string title = Text(Read(row, "name"));
                    string artist = Text(Read(row, "player"));
                    if (id.Length == 0 || title.Length == 0 || !seen.Add(id))
                        continue;
                    int rank = match.Score(title, artist, Text(Read(row, "album")));
                    if (rank == 0)
                        continue;
                    songs.Add(new KeyValuePair<int, Recording>(rank, new Recording
                    {
                        Source = CatalogSource.Bit24,
                        Kind = CatalogKind.Song,
                        Id = id,
                        Title = title,
                        Artist = artist,
                        Caption = ArtistLine(artist, Text(Read(row, "album")), "24bit"),
                        Artwork = Optional(Text(Read(row, "cover"))),
                        Details = new Uri(Origin + "/music/a/" + id)
                    }));
                }
            }

            if (songs.Count == 0 && trouble != null)
                throw trouble;

            var ordered = songs.OrderByDescending(row => row.Key).Select(row => row.Value).ToList();
            Log("search '" + query + "' -> " + ordered.Count + " kept of " + seen.Count + " rows");
            return new SearchPage { Recordings = ordered, Total = ordered.Count };
        }

        private static IDictionary<string, object> ParseOrEmpty(string json)
        {
            try { return ParseJson(json); }
            catch (ArgumentException) { return new Dictionary<string, object>(); }
            catch (FormatException) { return new Dictionary<string, object>(); }
        }

        private static string ArtistLine(string artist, string album, string source)
        {
            return string.Join("  ·  ", new[] { artist, album.Length == 0 ? "" : album, source }.Where(part => part.Length != 0));
        }

        private static Uri Optional(string value)
        {
            Uri uri;
            return value.Length != 0 && Uri.TryCreate(value, UriKind.Absolute, out uri) ? uri : null;
        }

        internal override Task<List<Track>> TracksAsync(Recording recording, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            return Task.FromResult(new List<Track>
            {
                new Track
                {
                    Recording = recording, Id = recording.Id, Title = recording.Title, Artist = recording.Artist,
                    Details = recording.Details, Format = "FLAC", Codec = LosslessFormat.Flac,
                    Length = Permanent(recording.Id) != null ? "downloaded" : Buffered(recording.Id) != null ? "cached" : "—"
                }
            });
        }

        internal int SavedCount()
        {
            try { return Directory.Exists(MusicDirectory) ? SavedFiles().Count() : 0; }
            catch (IOException) { return 0; }
        }

        /// <summary>
        /// Every file in the music folder worth listing. The folder is shared with the other
        /// sources now: a GD Studio save is a FLAC when the service had one and an MP3 when its
        /// lossless tiers were exhausted, so a *.flac scan alone would hide half the folder.
        /// </summary>
        private static IEnumerable<string> SavedFiles()
        {
            if (!Directory.Exists(MusicDirectory))
                return Enumerable.Empty<string>();
            return Directory.GetFiles(MusicDirectory)
                .Where(file => file.EndsWith(".flac", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
                .OrderBy(file => file, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Every downloaded file, as playable rows. The folder is the source of truth rather than
        /// the name index, so a file copied in by hand still shows; the index is only consulted
        /// to recover the 24bit id a file was downloaded under, which is what lets the row find
        /// its lyrics again. Titles come from the file's own tags, because five of the downloads
        /// are named by id and would otherwise appear as hex strings.
        /// </summary>
        internal List<Track> LocalTracks()
        {
            var rows = new List<Track>();
            try
            {
                if (!Directory.Exists(MusicDirectory))
                    return rows;

                var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                lock (savedNames)
                    foreach (var pair in savedNames)
                        ids[pair.Value] = pair.Key;

                foreach (string path in SavedFiles())
                {
                    string name = Path.GetFileName(path);
                    string stem = Path.GetFileNameWithoutExtension(path);
                    bool lossless = path.EndsWith(".flac", StringComparison.OrdinalIgnoreCase);
                    string id;
                    if (!ids.TryGetValue(name, out id))
                        id = stem;

                    var tags = FlacTags.Read(path);
                    // The tag fields stay null when the file carries no such comment, and 24bit's
                    // CDN strips most of them, so they are normalised to empty here rather than
                    // dereferenced later.
                    string title = tags.Title ?? "";
                    string artist = tags.Artist ?? "";
                    Uri artwork = CoverFor(id, tags);

                    // A GD Studio key is "service-id". Its own copy was written by another
                    // source, so the key is split back apart and the row points at the service
                    // that owns the id — otherwise playing it would resolve against the wrong one.
                    string sourcePrefix = null;
                    int dash = id.IndexOf('-');
                    if (dash > 0 && Array.IndexOf(GdStudioCatalog.UpstreamIds, id.Substring(0, dash)) >= 0)
                    {
                        sourcePrefix = id.Substring(0, dash);
                        id = id.Substring(dash + 1);
                    }

                    // A file named by its id has no title anywhere in it, so the cached answer
                    // from 24bit is the only source. A readable name is the fallback for a file
                    // copied in by hand, and the stem itself is the last resort.
                    string[] known = TitleFor(id);
                    if (known != null)
                    {
                        title = known[0] ?? title;
                        if (artist.Length == 0)
                            artist = known[1] ?? "";
                        if (artwork == null && known[2] != null && known[2].Length != 0)
                            artwork = new Uri(known[2]);
                    }
                    if (string.IsNullOrWhiteSpace(title))
                    {
                        int split = stem.IndexOf(" - ", StringComparison.Ordinal);
                        if (split > 0)
                        {
                            title = stem.Substring(split + 3).Trim();
                            if (string.IsNullOrWhiteSpace(artist))
                                artist = stem.Substring(0, split).Trim();
                        }
                        else
                            title = stem;
                    }

                    rows.Add(new Track
                    {
                        Recording = new Recording
                        {
                            Source = sourcePrefix == null ? CatalogSource.Bit24 : CatalogSource.GdStudio,
                            Id = id, Title = title, Artist = artist, Artwork = artwork,
                            Kind = CatalogKind.Song, IsSingleTrack = true
                        },
                        Id = id, Title = title, Artist = artist,
                        GdSource = sourcePrefix,
                        Format = lossless ? "FLAC" : "MP3",
                        Codec = lossless ? LosslessFormat.Flac : (LosslessFormat?)null,
                        Length = tags.Length > TimeSpan.Zero ? Track.FormatTime(tags.Length) : "",
                        // The path is what plays, so the row works even though a starred key is
                        // not the catalog id the resolver would want.
                        LocalPath = path, Downloaded = true
                    });
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return rows;
        }

        /// <summary>
        /// Unpacks an embedded cover beside the cache so the row and the player bar can show it.
        /// Written once per id: a cover is never worth a second write, and a failed write simply
        /// leaves the note glyph in place.
        /// </summary>
        private static Uri CoverFor(string id, FlacTags tags)
        {
            if (tags.Picture == null || tags.Picture.Length == 0 || string.IsNullOrEmpty(id))
                return null;
            try
            {
                string folder = Path.Combine(CacheDirectory, "covers");
                Directory.CreateDirectory(folder);
                bool png = tags.PictureMime != null && tags.PictureMime.IndexOf("png", StringComparison.OrdinalIgnoreCase) >= 0;
                string file = Path.Combine(folder, id + (png ? ".png" : ".jpg"));
                if (!File.Exists(file))
                    File.WriteAllBytes(file, tags.Picture);
                return new Uri(file);
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
        }

        /// <summary>Guest and account quotas both roll over at local midnight in China.</summary>
        internal static TimeSpan UntilReset()
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById("China Standard Time");
            DateTime now = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone);
            return now.Date.AddDays(1) - now;
        }

        // ---------- minting ----------

        /// <summary>
        /// Resolves the delivery URL, unless a fresh one or a local copy is already on hand.
        /// The metadata endpoint is tried first: it answers with the same lossless url the track
        /// page renders, it is not a page read so the per-ip visit cap never touches it, and its
        /// own quota keys on the ip the bridge sends rather than on the caller. The track page is
        /// kept as the fallback for the day that endpoint stops answering.
        /// </summary>
        internal async Task<Uri> ResolveAsync(Track track, CancellationToken cancellation)
        {
            string saved = Cached(track.Id);
            if (saved != null)
            {
                track.VerifiedFormat = "FLAC (saved)";
                return new Uri(saved);
            }

            Uri fresh = Fresh(track.Id);
            if (fresh != null)
                return fresh;

            return await MintAsync(track, cancellation).ConfigureAwait(false);
        }

        /// <summary>
        /// Resolves a delivery URL for whatever 24bit calls this song. Used as the backup when
        /// the primary source has no file: the row the listener picked stays the same, only the
        /// audio behind it comes from here, so nothing in the queue has to be rewritten.
        /// </summary>
        internal async Task<Uri> ResolveForQueryAsync(string title, string artist, CancellationToken cancellation)
        {
            var page = await SearchAsync((title + " " + artist).Trim(), cancellation).ConfigureAwait(false);
            foreach (var recording in page.Recordings.Take(3))
            {
                var candidate = recording.MatchedTracks == null || recording.MatchedTracks.Count == 0
                    ? null : recording.MatchedTracks[0];
                if (candidate == null)
                    continue;
                try
                {
                    var uri = await ResolveAsync(candidate, cancellation).ConfigureAwait(false);
                    if (uri != null)
                        return uri;
                }
                catch (QuotaException)
                {
                    throw;
                }
                catch (Exception error)
                {
                    if (!(error is HttpRequestException || error is FormatException))
                        throw;
                }
            }
            return null;
        }

        /// <summary>
        /// Asks 24bit for a delivery URL and nothing else. Kept separate from ResolveAsync so a
        /// permanent download can never be handed a local file:// path it would then try to
        /// fetch over HTTP.
        /// </summary>
        private async Task<Uri> MintAsync(Track track, CancellationToken cancellation)
        {
            await EnsureAsync();

            var minted = await CallAsync("mint", new Dictionary<string, object> { { "id", track.Id } }, cancellation).ConfigureAwait(false);
            Uri direct = ReadMinted(Convert.ToString(minted["text"]) ?? "", track);
            if (direct != null)
                return direct;

            var answer = await CallAsync("track", new Dictionary<string, object> { { "id", track.Id } }, cancellation).ConfigureAwait(false);
            string block = Convert.ToString(answer["text"]) ?? "";

            object limited;
            if (answer.TryGetValue("limited", out limited) && limited is bool && (bool)limited)
                throw new QuotaException("24bit has closed today's visits from this network.");

            string url = Field(block, "url");
            if (url.Length == 0)
                throw new FormatException("24bit's track page carried no audio URL for this track.");

            string quality = Field(block, "quality");
            string format = Field(block, "format");
            string size = Field(block, "size");
            track.VerifiedFormat = string.Join(" ", new[] { quality, format.ToUpperInvariant() }
                .Where(part => part.Length != 0).ToArray());
            Log("track " + track.Id + " -> " + quality + " " + format + " " + size + " " + url.Substring(0, Math.Min(70, url.Length)));

            Remember(track.Id, url);
            return new Uri(url);
        }

        /// <summary>
        /// Pulls the url out of a findMusicPage reply, or null when it answered "limit" or
        /// carried nothing usable. A refusal here is not an error: the track page still stands
        /// behind it, and only that route can raise the visit-cap message. The lrc field rides
        /// along in the same payload, so lyrics are kept from here too.
        /// </summary>
        private Uri ReadMinted(string json, Track track)
        {
            IDictionary<string, object> result = Read(ParseOrEmpty(json), "result") as IDictionary<string, object>;
            if (result == null)
                return null;

            string url = Text(Read(result, "url"));
            if (url.Length == 0)
            {
                Log("mint " + track.Id + " -> no url (" + json.Substring(0, Math.Min(90, json.Length)) + ")");
                return null;
            }

            string quality = Text(Read(result, "quality"));
            string format = Text(Read(result, "format"));
            string size = Text(Read(result, "size"));
            track.VerifiedFormat = string.Join(" ", new[] { quality, format.ToUpperInvariant() }
                .Where(part => part.Length != 0).ToArray());
            Log("mint " + track.Id + " -> " + quality + " " + format + " " + size + " " + url.Substring(0, Math.Min(70, url.Length)));

            RememberLyrics(track.Id, Text(Read(result, "lrc")));
            RememberTitle(track.Id, Text(Read(result, "name")), Text(Read(result, "player")), Text(Read(result, "cover")));
            Remember(track.Id, url);
            return new Uri(url);
        }

        /// <summary>Pulls one string field out of a flat JSON object fragment.</summary>
        private static string Field(string block, string name)
        {
            string needle = "\"" + name + "\":\"";
            int start = block.IndexOf(needle, StringComparison.Ordinal);
            if (start < 0)
                return "";
            start += needle.Length;
            int end = block.IndexOf('"', start);
            return end < 0 ? "" : block.Substring(start, end - start);
        }

        /// <summary>
        /// The throwaway copy, taken while a track plays so the next play is instant. It lands in
        /// the buffer folder and is evicted on a budget; nothing here is permanent.
        /// </summary>
        internal async Task<string> SaveAsync(Track track, Uri stream, CancellationToken cancellation)
        {
            string target = Buffered(track.Id);
            if (target != null)
                return target;

            string final = await WriteAsync(track, track.Id, stream, BufferDirectory, track.Id + ".flac", LosslessFormat.Flac, cancellation).ConfigureAwait(false);
            TrimBuffer();
            return final;
        }

        /// <summary>
        /// The permanent copy, taken only when the listener asks for it with the Download button.
        /// A cached copy is promoted by a rename rather than fetched twice, and the file gets a
        /// readable name because this one is meant to be browsed.
        /// </summary>
        internal async Task<string> DownloadAsync(Track track, CancellationToken cancellation)
        {
            string already = Permanent(track.Id);
            if (already != null)
                return already;

            string buffered = Buffered(track.Id);
            if (buffered != null)
            {
                try
                {
                    Directory.CreateDirectory(MusicDirectory);
                    string name = NameFor(track);
                    string moved = Path.Combine(MusicDirectory, name);
                    if (File.Exists(moved))
                        File.Delete(moved);
                    File.Move(buffered, moved);
                    RememberName(track.Id, name);
                    Log("downloaded " + track.Id + " as " + name + " (from cache)");
                    return moved;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                // Falling through means the rename failed, so the bytes are fetched instead.
            }

            Uri stream = Fresh(track.Id) ?? await MintAsync(track, cancellation).ConfigureAwait(false);
            Directory.CreateDirectory(MusicDirectory);
            string target = await WriteAsync(track, track.Id, stream, MusicDirectory, NameFor(track), LosslessFormat.Flac, cancellation).ConfigureAwait(false);
            RememberName(track.Id, Path.GetFileName(target));
            Log("downloaded " + track.Id + " as " + Path.GetFileName(target));
            return target;
        }

        /// <summary>
        /// A permanent save from a source that resolves its own delivery URL. GD Studio is the
        /// caller: its link has already been resolved by the time this runs, so only the write is
        /// shared with 24bit. The extension follows the verified format, so a stream that turned
        /// out to be MP3 is written as .mp3 instead of being refused for not being FLAC — the
        /// header is still checked when the stream does claim to be lossless. Files land in the
        /// same music folder and the Local entry lists them.
        /// </summary>
        internal async Task<string> SaveTrackAsync(Track track, Uri stream, CancellationToken cancellation)
        {
            string key = track.DownloadKey;
            string already = Permanent(key);
            if (already != null)
                return already;

            bool flac = track.Codec == LosslessFormat.Flac;
            string name = NameFor(track, flac ? ".flac" : ".mp3");
            string target = await WriteAsync(track, key, stream, MusicDirectory, name, track.Codec, cancellation).ConfigureAwait(false);
            RememberName(key, Path.GetFileName(target));
            Log("saved " + key + " as " + Path.GetFileName(target));
            return target;
        }

        /// <summary>
        /// Streams one copy of the track to disk. When the track carries a lossless format the
        /// header is checked before anything is kept: 24bit carries plenty of mp3 uploads beside
        /// its masters, and an mp3 sitting in a folder called music would be worse than no file.
        /// A GD Studio save arrives with no format set, which means the service already said what
        /// it was serving and the bytes are kept as they come.
        /// </summary>
        private static async Task<string> WriteAsync(Track track, string key, Uri stream, string folder, string name,
            LosslessFormat? format, CancellationToken cancellation)
        {
            Directory.CreateDirectory(folder);
            string part = Path.Combine(folder, key + ".part");
            try
            {
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(20));
                    using (var response = await cacheClient.GetAsync(stream, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false))
                    {
                        response.EnsureSuccessStatusCode();
                        timeout.CancelAfter(DownloadBudget);
                        using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (timeout.Token.Register(input.Dispose))
                        using (var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.Delete, 65536, FileOptions.Asynchronous))
                        {
                            if (format.HasValue)
                            {
                                var head = new byte[4];
                                if (!await ReadHeadAsync(input, head, timeout.Token).ConfigureAwait(false) || !LosslessAudio.HasHeader(format.Value, head))
                                    throw LosslessAudio.InvalidAudio(format.Value);
                                await output.WriteAsync(head, 0, 4, timeout.Token).ConfigureAwait(false);
                            }
                            await input.CopyToAsync(output, 131072, timeout.Token).ConfigureAwait(false);
                            if (output.Length < 4096)
                                throw new IOException("The saved copy ended early.");
                        }
                    }
                }
            }
            catch (Exception)
            {
                // An abandoned .part would sit in the folder forever, and the music folder is
                // meant to be browsable. The refusal of an mp3 source lands here too.
                try { if (File.Exists(part)) File.Delete(part); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                throw;
            }

            string final = Path.Combine(folder, name);
            if (File.Exists(final))
                File.Delete(final);
            File.Move(part, final);
            return final;
        }

        private static readonly HttpClient cacheClient = new HttpClient
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        private static async Task<bool> ReadHeadAsync(Stream stream, byte[] head, CancellationToken cancellation)
        {
            for (int got = 0; got < head.Length; )
            {
                int read = await stream.ReadAsync(head, got, head.Length - got, cancellation).ConfigureAwait(false);
                if (read == 0)
                    return false;
                got += read;
            }
            return true;
        }

        /// <summary>Any playable local copy: the permanent one first, then the cached one.</summary>
        internal string Cached(string id)
        {
            return Permanent(id) ?? Buffered(id);
        }

        /// <summary>
        /// The copy the listener asked to keep, in the music folder beside the exe. Readable
        /// names are what make that folder browsable, and they cannot be derived from an id, so
        /// the name index is what finds a saved track again.
        /// </summary>
        internal string Permanent(string id)
        {
            string name;
            lock (savedNames)
            {
                if (!savedNames.TryGetValue(id, out name))
                    name = null;
            }
            if (name != null)
            {
                string known = Path.Combine(MusicDirectory, name);
                if (File.Exists(known))
                    return known;
            }

            // Tracks saved before the folder move keep their id, and a file copied in by hand
            // is still found. Both extensions are tried: a GD Studio save can be an MP3 when the
            // service had no lossless copy.
            foreach (string extension in new[] { ".flac", ".mp3" })
            {
                string plain = Path.Combine(MusicDirectory, id + extension);
                if (File.Exists(plain))
                    return plain;
            }
            return null;
        }

        /// <summary>The throwaway copy taken while the track played.</summary>
        internal string Buffered(string id)
        {
            string plain = Path.Combine(BufferDirectory, id + ".flac");
            if (File.Exists(plain))
                return plain;
            string legacy = Path.Combine(CacheDirectory, id + ".flac");
            return File.Exists(legacy) ? legacy : null;
        }

        internal bool IsSaved(string id)
        {
            return Permanent(id) != null;
        }

        /// <summary>
        /// Keeps the cache from growing without bound. Oldest first, so a track that keeps being
        /// played stays, and anything past the budget or the age limit goes. Permanent downloads
        /// are never touched: they live in a different folder entirely.
        /// </summary>
        private static void TrimBuffer()
        {
            try
            {
                if (!Directory.Exists(BufferDirectory))
                    return;
                DateTime cutoff = DateTime.UtcNow - BufferAge;
                var files = new DirectoryInfo(BufferDirectory).EnumerateFiles("*.flac")
                    .OrderByDescending(file => file.LastWriteTimeUtc).ToList();
                long total = 0;
                foreach (var file in files)
                {
                    total += file.Length;
                    if (total <= BufferBudget && file.LastWriteTimeUtc >= cutoff)
                        continue;
                    try { file.Delete(); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        internal static void ClearBuffer()
        {
            try
            {
                if (!Directory.Exists(BufferDirectory))
                    return;
                foreach (string file in Directory.GetFiles(BufferDirectory, "*.flac"))
                    try { File.Delete(file); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                Log("cleared the cached downloads");
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        internal static long BufferBytes()
        {
            try
            {
                return Directory.Exists(BufferDirectory)
                    ? new DirectoryInfo(BufferDirectory).EnumerateFiles("*.flac").Sum(file => file.Length)
                    : 0;
            }
            catch (IOException) { return 0; }
        }

        internal static int BufferCount()
        {
            try { return Directory.Exists(BufferDirectory) ? Directory.GetFiles(BufferDirectory, "*.flac").Length : 0; }
            catch (IOException) { return 0; }
        }

        // ---------- lyrics ----------

        /// <summary>
        /// Track id to raw lrc text. The lyrics ride along in the findMusicPage payload, so they
        /// are captured on the same call that mints the url and never cost a second request.
        /// </summary>
        private static readonly Dictionary<string, string> lyrics = LoadLyrics();

        private static Dictionary<string, string> LoadLyrics()
        {
            var map = new Dictionary<string, string>();
            try
            {
                if (File.Exists(LyricsPath))
                {
                    var stored = new JavaScriptSerializer().Deserialize<Dictionary<string, string>>(File.ReadAllText(LyricsPath));
                    if (stored != null)
                        foreach (var pair in stored)
                            if (!string.IsNullOrEmpty(pair.Key) && !string.IsNullOrEmpty(pair.Value))
                                map[pair.Key] = pair.Value;
                }
            }
            catch (IOException) { }
            catch (ArgumentException) { }
            catch (FormatException) { }
            catch (UnauthorizedAccessException) { }
            return map;
        }

        private static void RememberLyrics(string id, string text)
        {
            if (string.IsNullOrEmpty(text))
                return;
            lock (lyrics)
            {
                if (lyrics.ContainsKey(id) && lyrics[id] == text)
                    return;
                lyrics[id] = text;
                try
                {
                    Directory.CreateDirectory(CacheDirectory);
                    File.WriteAllText(LyricsPath, new JavaScriptSerializer().Serialize(lyrics));
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        internal string LyricsFor(string id)
        {
            lock (lyrics)
            {
                string text;
                return lyrics.TryGetValue(id, out text) ? text : null;
            }
        }

        // ---------- track titles ----------

        /// <summary>
        /// Title, artist and cover for a track id. The CDN strips tags from what it serves, and
        /// downloads made before readable file names existed are named by id, so without this the
        /// Local playlist would show five rows of hex. Cached because a title never changes and
        /// the answer costs a bridge call.
        /// </summary>
        private static readonly Dictionary<string, string[]> titles = LoadTitles();

        private static Dictionary<string, string[]> LoadTitles()
        {
            var map = new Dictionary<string, string[]>();
            try
            {
                if (File.Exists(TitlesPath))
                {
                    var stored = new JavaScriptSerializer().Deserialize<Dictionary<string, string[]>>(File.ReadAllText(TitlesPath));
                    if (stored != null)
                        foreach (var pair in stored)
                            if (!string.IsNullOrEmpty(pair.Key) && pair.Value != null && pair.Value.Length == 3)
                                map[pair.Key] = pair.Value;
                }
            }
            catch (IOException) { }
            catch (ArgumentException) { }
            catch (FormatException) { }
            catch (UnauthorizedAccessException) { }
            return map;
        }

        private static void RememberTitle(string id, string title, string artist, string cover)
        {
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(title))
                return;
            lock (titles)
            {
                if (titles.ContainsKey(id))
                    return;
                titles[id] = new[] { title, artist ?? "", cover ?? "" };
                try
                {
                    Directory.CreateDirectory(CacheDirectory);
                    File.WriteAllText(TitlesPath, new JavaScriptSerializer().Serialize(titles));
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        /// <summary>The cached title for an id, or null when 24bit has never been asked.</summary>
        internal string[] TitleFor(string id)
        {
            lock (titles)
            {
                string[] found;
                return titles.TryGetValue(id, out found) ? found : null;
            }
        }

        /// <summary>
        /// Asks 24bit for a title 24bit has never given us. Only the metadata endpoint is used, so
        /// this is not a page read and the visit cap does not apply; the url it also returns is
        /// kept, which makes the next play of that track free as well.
        /// </summary>
        internal async Task<bool> ResolveTitleAsync(string id, CancellationToken cancellation)
        {
            if (string.IsNullOrEmpty(id) || TitleFor(id) != null)
                return false;
            await EnsureAsync().ConfigureAwait(false);
            var minted = await CallAsync("mint", new Dictionary<string, object> { { "id", id } }, cancellation).ConfigureAwait(false);
            string json = Convert.ToString(minted["text"]) ?? "";

            IDictionary<string, object> result = Read(ParseOrEmpty(json), "result") as IDictionary<string, object>;
            if (result == null)
                return false;
            string name = Text(Read(result, "name"));
            if (name.Length == 0)
                return false;

            RememberTitle(id, name, Text(Read(result, "player")), Text(Read(result, "cover")));
            RememberLyrics(id, Text(Read(result, "lrc")));

            string url = Text(Read(result, "url"));
            if (url.Length != 0)
                Remember(id, url);
            Log("title " + id + " -> " + name);
            return true;
        }

        // ---------- saved file names ----------

        /// <summary>
        /// Track id to file name. Readable names are what make the folder browsable, but they
        /// cannot be derived from an id, so this index is what lets a saved track be found again.
        /// </summary>
        private static readonly Dictionary<string, string> savedNames = LoadNames();

        private static Dictionary<string, string> LoadNames()
        {
            var map = new Dictionary<string, string>();
            try
            {
                if (File.Exists(FilesPath))
                {
                    var stored = new JavaScriptSerializer().Deserialize<Dictionary<string, string>>(File.ReadAllText(FilesPath));
                    if (stored != null)
                        foreach (var pair in stored)
                            if (!string.IsNullOrEmpty(pair.Key) && !string.IsNullOrEmpty(pair.Value))
                                map[pair.Key] = pair.Value;
                }
            }
            catch (IOException) { }
            catch (ArgumentException) { }
            catch (FormatException) { }
            catch (UnauthorizedAccessException) { }
            return map;
        }

        private static void RememberName(string id, string name)
        {
            lock (savedNames)
            {
                savedNames[id] = name;
                try
                {
                    Directory.CreateDirectory(MusicDirectory);
                    File.WriteAllText(FilesPath, new JavaScriptSerializer().Serialize(savedNames));
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        /// <summary>Strips what Windows refuses in a file name and trims what it silently drops.</summary>
        private static string Clean(string value)
        {
            if (string.IsNullOrEmpty(value))
                return "";
            var builder = new StringBuilder(value.Length);
            foreach (char letter in value)
                builder.Append("\\/:*?\"<>|".IndexOf(letter) >= 0 || char.IsControl(letter) ? '_' : letter);
            return builder.ToString().Trim().TrimEnd('.');
        }

        /// <summary>
        /// A readable name for a new save. Collisions get a numbered suffix rather than an
        /// overwrite: two different tracks can legitimately share an artist and title, and the
        /// earlier download is already paid for.
        /// </summary>
        private static string NameFor(Track track, string extension = ".flac")
        {
            string artist = Clean(track.Artist);
            string title = Clean(track.Title);
            string stem = artist.Length == 0 ? title : (title.Length == 0 ? artist : artist + " - " + title);
            if (stem.Length == 0)
                stem = track.Id;
            if (stem.Length > 120)
                stem = stem.Substring(0, 120).Trim();

            string name = stem + extension;
            for (int round = 2; File.Exists(Path.Combine(MusicDirectory, name)); round++)
                name = stem + " (" + round + ")" + extension;
            return name;
        }

        /// <summary>
        /// Moves audio written before the buffer folder existed into it. Those files were taken
        /// automatically during playback, which is exactly what the buffer is for now — promoting
        /// them to the music folder would quietly turn old cache into a permanent library the
        /// listener never asked for.
        /// </summary>
        private static void Migrate()
        {
            try
            {
                Directory.CreateDirectory(BufferDirectory);
                if (!Directory.Exists(CacheDirectory))
                    return;
                foreach (string from in Directory.GetFiles(CacheDirectory, "*.flac"))
                {
                    string id = Path.GetFileNameWithoutExtension(from);
                    string to = Path.Combine(BufferDirectory, Path.GetFileName(from));
                    if (File.Exists(to))
                        continue;
                    File.Move(from, to);
                    Log("moved cached audio " + id + " into the buffer");
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        // ---------- URL index ----------

        private static readonly Dictionary<string, Entry> index = LoadIndex();

        private sealed class Entry
        {
            internal string Url;
            internal DateTime Minted;
        }

        private static Dictionary<string, Entry> LoadIndex()
        {
            var map = new Dictionary<string, Entry>();
            try
            {
                if (File.Exists(IndexPath))
                {
                    var stored = new JavaScriptSerializer().Deserialize<Dictionary<string, string[]>>(File.ReadAllText(IndexPath));
                    if (stored != null)
                        foreach (var pair in stored)
                        {
                            DateTime when;
                            if (pair.Value != null && pair.Value.Length == 2 &&
                                DateTime.TryParseExact(pair.Value[1], "o", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out when))
                                map[pair.Key] = new Entry { Url = pair.Value[0], Minted = when };
                        }
                }
            }
            catch (IOException) { }
            catch (ArgumentException) { }
            catch (FormatException) { }
            return map;
        }

        private static Uri Fresh(string id)
        {
            lock (index)
            {
                Entry entry;
                if (!index.TryGetValue(id, out entry))
                    return null;
                if (DateTime.UtcNow - entry.Minted > UrlLifetime)
                    return null;
                return new Uri(entry.Url);
            }
        }

        private static void Remember(string id, string url)
        {
            lock (index)
            {
                index[id] = new Entry { Url = url, Minted = DateTime.UtcNow };
                if (index.Count > 400)
                    foreach (var stale in index.Where(pair => DateTime.UtcNow - pair.Value.Minted > TimeSpan.FromDays(2)).Select(pair => pair.Key).ToList())
                        index.Remove(stale);

                var stored = index.ToDictionary(pair => pair.Key, pair => new[] { pair.Value.Url, pair.Value.Minted.ToString("o", CultureInfo.InvariantCulture) });
                try
                {
                    Directory.CreateDirectory(CacheDirectory);
                    File.WriteAllText(IndexPath, new JavaScriptSerializer().Serialize(stored));
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        internal static long SavedBytes()
        {
            try
            {
                return Directory.Exists(MusicDirectory) ? SavedFiles().Sum(file => new FileInfo(file).Length) : 0;
            }
            catch (IOException) { return 0; }
        }

        public new void Dispose()
        {
            closed = true;
            lock (gate)
            {
                if (bridge != null)
                {
                    try
                    {
                        if (!bridge.HasExited)
                        {
                            bridge.StandardInput.WriteLine("{\"cmd\":\"quit\"}");
                            bridge.StandardInput.Flush();
                            if (!bridge.WaitForExit(6000))
                                bridge.Kill();
                        }
                    }
                    catch (InvalidOperationException) { }
                    catch (IOException) { }
                    bridge.Dispose();
                    bridge = null;
                }
            }
            base.Dispose();
        }
    }

    internal sealed class QuotaException : Exception
    {
        internal QuotaException(string message) : base(message) { }
    }
}
