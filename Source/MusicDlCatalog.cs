using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Stillwave
{
    internal sealed class MusicDlCatalog : CatalogClient
    {
        private static readonly string[] mediaHosts =
            { "kuwo.cn", "music.126.net", "music.163.com", "jamendo.com", "upload.wikimedia.org" };

        internal override string Name { get { return "MusicDL"; } }
        internal bool IsAvailable { get { return FindMusicDlPython() != null; } }

        protected override bool AllowsMediaUri(Uri uri)
        {
            return mediaHosts.Any(host => uri.Host == host || uri.Host.EndsWith("." + host, StringComparison.OrdinalIgnoreCase));
        }

        internal async Task<SearchPage> SearchAsync(string input, CancellationToken cancellation)
        {
            string python = FindMusicDlPython();
            if (python == null)
                throw new InvalidOperationException("MusicDL needs a Python interpreter that can import musicdl.");

            string scratch = Path.Combine(Path.GetTempPath(), "stillwave-musicdl-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(scratch);
            try
            {
                var result = await RunBridgeAsync(python, scratch, "Stillwave.MusicDlBridge.py", new { query = input.Trim() }, cancellation).ConfigureAwait(false);
                return ParseSearch(result, input.Trim());
            }
            finally
            {
                try { Directory.Delete(scratch, true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        internal override Task<List<Track>> TracksAsync(Recording recording, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            return Task.FromResult(recording.MatchedTracks);
        }

        internal static async Task<string> RunBridgeAsync(string python, string scratch, string resource, object command,
            CancellationToken cancellation, int timeoutSeconds = 35)
        {
            string script = ReadResource(resource);
            string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(script));
            var start = new ProcessStartInfo(python, "-I -X utf8 -c \"import base64; exec(base64.b64decode('" + encoded + "'))\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = scratch,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            ApplyEnvironment(start);

            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            using (var process = Process.Start(start))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
                using (timeout.Token.Register(() => Stop(process)))
                {
                    var output = process.StandardOutput.ReadToEndAsync();
                    var errors = process.StandardError.ReadToEndAsync();
                    try
                    {
                        // ASCII JSON preserves Unicode even on older Windows console code pages.
                        string json = new JavaScriptSerializer().Serialize(command);
                        var escaped = new StringBuilder();
                        foreach (char character in json)
                            escaped.Append(character <= 127 ? character.ToString() : "\\u" + ((int)character).ToString("x4"));
                        await process.StandardInput.WriteAsync(escaped.ToString()).ConfigureAwait(false);
                        process.StandardInput.Close();
                        await Task.WhenAll(output, errors).ConfigureAwait(false);
                        process.WaitForExit();
                        timeout.Token.ThrowIfCancellationRequested();
                        if (process.ExitCode != 0)
                            throw new InvalidOperationException("The audio helper could not start in its Python environment.");
                        return output.Result;
                    }
                    catch (IOException)
                    {
                        timeout.Token.ThrowIfCancellationRequested();
                        throw;
                    }
                }
            }
        }

        private static void Stop(Process process)
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
        }

        internal static string FindPython()
        {
            return ResolvePython(null);
        }

        /// <summary>
        /// The interpreter MusicDL itself needs. This is deliberately not <see cref="FindPython"/>:
        /// that one answers "is there a Python at all", which is what the audio decoder wants,
        /// while the bridge dies on <c>from musicdl.musicdl import MusicClient</c> unless the
        /// package is really importable. Resolving with the module name makes the probe import it.
        /// </summary>
        internal static string FindMusicDlPython()
        {
            return ResolvePython("musicdl");
        }

        /// <summary>
        /// Finds a usable interpreter, optionally one that can import a given package. The
        /// install location varies too much to guess, so the known spots are probed in order
        /// and the first that answers a trivial import wins. Results are cached per module.
        /// </summary>
        internal static string ResolvePython(string module)
        {
            if (module != null)
            {
                string cached;
                if (pythonCache.TryGetValue(module, out cached))
                    return cached;
            }

            foreach (string candidate in PythonCandidates())
            {
                if (!File.Exists(candidate))
                    continue;
                if (module == null || CanImport(candidate, module))
                {
                    if (module != null)
                        pythonCache[module] = candidate;
                    return candidate;
                }
            }
            return null;
        }

        private static readonly Dictionary<string, string> pythonCache = new Dictionary<string, string>();

        private static IEnumerable<string> PythonCandidates()
        {
            string configured = Environment.GetEnvironmentVariable("STILLWAVE_MUSICDL_PYTHON");
            if (!string.IsNullOrWhiteSpace(configured) && Path.IsPathRooted(configured))
                yield return configured;

            string local = ReadResource("Stillwave.MusicDlPythonPath");
            if (!string.IsNullOrWhiteSpace(local))
            {
                string folder = Path.GetDirectoryName(typeof(MusicDlCatalog).Assembly.Location);
                string path = Path.GetFullPath(Path.Combine(folder, local.Trim()));
                if (File.Exists(path))
                    yield return path;
            }

            // Newest first, and the bundled runtime before the system ones: probing is a process
            // launch, so the likely hit belongs at the front.
            string sandbox = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                @".workbuddy-ai\binaries\python\versions");
            if (Directory.Exists(sandbox))
                foreach (string folder in Directory.GetDirectories(sandbox))
                    yield return Path.Combine(folder, "python.exe");

            string programs = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Python");
            if (Directory.Exists(programs))
                foreach (string folder in Directory.GetDirectories(programs))
                    yield return Path.Combine(folder, "python.exe");

            foreach (var root in new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                @"C:\"
            })
            {
                if (Directory.Exists(root))
                    foreach (string folder in Directory.GetDirectories(root, "Python*"))
                        yield return Path.Combine(folder, "python.exe");
            }

            yield return "python.exe";
        }

        private static bool CanImport(string python, string module)
        {
            try
            {
                // No -I: isolated mode drops some site configuration that pip-installed
                // packages rely on, and this probe only needs to know that the import resolves.
                var start = new ProcessStartInfo(python, "-c \"import " + module + "; print('ok')\"")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = Path.GetDirectoryName(python)
                };
                ApplyEnvironment(start);
                using (var probe = Process.Start(start))
                {
                    if (!probe.WaitForExit(8000))
                    {
                        try { probe.Kill(); } catch (InvalidOperationException) { }
                        Bit24Catalog.Log("probe " + python + " -> timeout");
                        return false;
                    }
                    string complaint = probe.StandardError.ReadToEnd().Trim().Replace("\n", " ");
                    if (complaint.Length == 0)
                        complaint = "(stdout: " + probe.StandardOutput.ReadToEnd().Trim() + ")";
                    Bit24Catalog.Log("probe " + python + " -> " + probe.ExitCode + " " +
                        complaint.Substring(0, Math.Min(180, complaint.Length)));
                    if (probe.ExitCode != 0)
                        return false;
                }
                return true;
            }
            catch (Exception error)
            {
                // A launch can fail for reasons that have nothing to do with the package being
                // missing, and a silent false here is what makes the interpreter look absent.
                // Log the real cause instead of only reporting a bare exit code.
                Bit24Catalog.Log("probe " + python + " -> threw " + error.GetType().Name + ": " + error.Message);
                return false;
            }
        }

        /// <summary>
        /// Copies the current environment onto a child process, skipping names that collide once
        /// the dictionary stops being case-sensitive. The parent shell regularly exports both
        /// HTTPS_PROXY and https_proxy, and ProcessStartInfo then throws before the child starts.
        /// The block is rebuilt rather than patched, because the throw happens while populating.
        /// </summary>
        internal static void ApplyEnvironment(ProcessStartInfo start)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                string name = Convert.ToString(entry.Key);
                if (name == "__COMPAT_LAYER")
                    continue;
                if (!seen.Add(name))
                    continue;
                start.EnvironmentVariables[name] = Convert.ToString(entry.Value);
            }
            start.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
            start.EnvironmentVariables["PYTHONUTF8"] = "1";
        }

        private static string ReadResource(string name)
        {
            using (var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            {
                if (resource == null)
                    return null;
                using (var reader = new StreamReader(resource))
                    return reader.ReadToEnd();
            }
        }

        internal SearchPage ParseSearch(string json, string query)
        {
            var response = ParseJson(json);
            string error = Text(Read(response, "error"));
            if (error.Length != 0)
                throw new InvalidOperationException(error);

            var match = new SearchMatch(query);
            var candidates = new List<Candidate>();
            foreach (var item in Objects(Read(response, "tracks")))
            {
                string title = Text(Read(item, "title"));
                string artist = Text(Read(item, "artist"));
                string album = Text(Read(item, "album"));
                string provider = Text(Read(item, "provider"));
                if (provider == "WikimediaCommonsMusicClient" || album == "NULL")
                    album = "";
                int rank = match.Score(title, artist, album);
                if (title.Length == 0 || rank == 0)
                    continue;

                string id = Text(Read(item, "id"));
                string extension = Text(Read(item, "extension")).TrimStart('.').ToLowerInvariant();
                var candidate = new Candidate
                {
                    Id = id.Length == 0 ? title : id,
                    Title = title,
                    Artist = artist,
                    Album = album,
                    Format = ListedFormat(extension, Text(Read(item, "codec"))),
                    Rank = rank,
                    Details = SourcePage(provider, id),
                    Stream = DirectStream(Read(item, "url") as string, Text(Read(item, "protocol")), extension)
                };
                double seconds;
                if (double.TryParse(Text(Read(item, "seconds")), NumberStyles.Float, CultureInfo.InvariantCulture, out seconds) &&
                    seconds > 0 && seconds < TimeSpan.FromDays(7).TotalSeconds)
                    candidate.Length = Track.FormatTime(TimeSpan.FromSeconds(seconds));
                candidates.Add(candidate);
            }

            var recordings = new List<Recording>();
            foreach (var group in candidates.GroupBy(track => new
            {
                Provider = track.Details.Host,
                Title = track.Album.Length == 0 ? track.Id : track.Album,
                Artist = track.Artist
            }).OrderByDescending(group => group.Max(track => track.Rank)))
            {
                var first = group.OrderByDescending(track => match.Score(track.Title)).ThenByDescending(track => track.Rank)
                    .ThenByDescending(track => track.Stream != null).First();
                var recording = new Recording
                {
                    Source = CatalogSource.MusicDL,
                    Id = first.Id,
                    Title = first.Album.Length == 0 ? first.Title : first.Album,
                    Artist = first.Artist,
                    Details = first.Details,
                    MatchedTrackId = first.Id,
                    Caption = string.Join("  ·  ", new[] { first.Artist, first.Album.Length == 0 ? "" : first.Title, "MusicDL · " + ProviderName(first.Details) }
                        .Where(value => value.Length != 0))
                };
                recording.MatchedTracks = group.GroupBy(track => new { track.Id, track.Format })
                    .Select(matches => matches.OrderByDescending(track => track.Stream != null).First())
                    .Select(track => new Track
                    {
                        Id = track.Id, Recording = recording, Title = track.Title, Artist = track.Artist, Stream = track.Stream, Details = track.Details,
                        Codec = track.Format == "FLAC" ? (LosslessFormat?)LosslessFormat.Flac : null,
                        Format = track.Format, Length = track.Length ?? "—"
                    }).ToList();
                recordings.Add(recording);
            }
            return new SearchPage { Recordings = recordings, Total = recordings.Count };
        }

        private Uri DirectStream(string url, string protocol, string extension)
        {
            Uri stream;
            if (!string.Equals(protocol, "HTTP", StringComparison.OrdinalIgnoreCase) || extension == "m3u8" ||
                !Uri.TryCreate(url, UriKind.Absolute, out stream) || !stream.IsDefaultPort || stream.UserInfo.Length != 0 ||
                !AllowsMediaUri(stream) || stream.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
                return null;

            if (stream.Scheme == Uri.UriSchemeHttp)
                stream = new UriBuilder(stream) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri;
            return stream.Scheme == Uri.UriSchemeHttps ? stream : null;
        }

        private static string ListedFormat(string extension, string codec)
        {
            var lossless = LosslessAudio.ListedFormat(extension, codec);
            if (lossless.HasValue)
                return LosslessAudio.Label(lossless.Value);
            if ((extension == "m4a" || extension == "mp4") && string.Equals(codec, "AAC", StringComparison.OrdinalIgnoreCase))
                return "AAC";
            if (extension.Length != 0)
                return extension.ToUpperInvariant();
            return codec.Length == 0 ? "Audio" : codec.ToUpperInvariant();
        }

        private static Uri SourcePage(string provider, string id)
        {
            string track = id.Length > 0 && id.All(char.IsDigit) ? id : "";
            switch (provider)
            {
                case "KuwoMusicClient": return new Uri("https://www.kuwo.cn/" + (track.Length == 0 ? "" : "play_detail/" + track));
                case "NeteaseMusicClient": return new Uri("https://music.163.com/" + (track.Length == 0 ? "" : "#/song?id=" + track));
                case "JamendoMusicClient": return new Uri("https://www.jamendo.com/" + (track.Length == 0 ? "" : "track/" + track));
                default: return new Uri("https://commons.wikimedia.org/" + (track.Length == 0 ? "" : "?curid=" + track));
            }
        }

        private static string ProviderName(Uri details)
        {
            switch (details.Host)
            {
                case "www.kuwo.cn": return "Kuwo";
                case "music.163.com": return "NetEase";
                case "www.jamendo.com": return "Jamendo";
                default: return "Wikimedia Commons";
            }
        }

        private sealed class Candidate
        {
            internal string Id, Title, Artist, Album, Length, Format;
            internal Uri Stream, Details;
            internal int Rank;
        }
    }
}
