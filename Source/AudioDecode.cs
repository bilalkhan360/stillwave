using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Stillwave
{
    internal sealed class DecodedAudio
    {
        internal string FilePath;
        internal string Format;

        internal static async Task<DecodedAudio> FromFileAsync(string path, CancellationToken cancellation, string requiredCodec = null)
        {
            string python = MusicDlCatalog.FindPython();
            if (python == null)
                throw new InvalidOperationException("This file needs Stillwave’s Python audio helper.");

            string output = Path.ChangeExtension(path, ".playback.wav");
            try
            {
                string raw = await MusicDlCatalog.RunBridgeAsync(python, Path.GetDirectoryName(path), "Stillwave.AudioBridge.py",
                    new { input = path, output = output, requiredCodec = requiredCodec }, cancellation, 90).ConfigureAwait(false);
                var result = new JavaScriptSerializer().Deserialize<Dictionary<string, string>>(raw);
                string status;
                if (result != null && result.TryGetValue("status", out status))
                {
                    if (status == "dependency")
                        throw new InvalidOperationException("This file needs PyAV in Stillwave’s Python environment.");
                    if (status == "ok")
                    {
                        string codec = result["codec"];
                        return new DecodedAudio
                        {
                            FilePath = LosslessAudio.Prepare(output, LosslessFormat.Wave, cancellation),
                            Format = (codec.StartsWith("pcm_", StringComparison.Ordinal) ? result["container"] : codec).ToUpperInvariant()
                        };
                    }
                }
                throw new FormatException("Stillwave could not decode the source file. Try opening it on the source site.");
            }
            catch
            {
                CatalogClient.DeleteBuffer(output);
                throw;
            }
        }
    }
}
