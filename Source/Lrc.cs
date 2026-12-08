using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Stillwave
{
    /// <summary>
    /// One line of an lrc file, with its timestamp already turned into seconds. A line that
    /// carried no timestamp keeps Seconds at -1 so it can be shown as plain text above the
    /// timed ones instead of being dropped.
    /// </summary>
    public sealed class LyricLine : INotifyPropertyChanged
    {
        public double Seconds { get; set; }
        public string Text { get; set; }
        public string Time { get; set; }

        private bool active;

        /// <summary>Lit when playback has reached this line. Raises so the row restyles itself.</summary>
        public bool IsActive
        {
            get { return active; }
            set
            {
                if (active == value)
                    return;
                active = value;
                var handler = PropertyChanged;
                if (handler != null)
                    handler(this, new PropertyChangedEventArgs("IsActive"));
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;
    }

    /// <summary>
    /// Parses the lrc text 24bit returns alongside a track's audio URL. The format is a line
    /// per phrase, each prefixed by one or more [mm:ss.xx] stamps; some uploads use [mm:ss]
    /// and some repeat a stamp for a phrase that is sung twice. Anything that is not a stamp
    /// (metadata tags such as [ti:] or [offset:]) is skipped rather than shown as a lyric.
    /// </summary>
    internal static class Lrc
    {
        internal static List<LyricLine> Parse(string text)
        {
            var lines = new List<LyricLine>();
            if (string.IsNullOrEmpty(text))
                return lines;

            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim('\r', ' ', '\t');
                if (line.Length == 0)
                    continue;

                var stamps = new List<double>();
                int cursor = 0;
                while (cursor < line.Length && line[cursor] == '[')
                {
                    int close = line.IndexOf(']', cursor);
                    if (close < 0)
                        break;
                    double seconds;
                    if (TryStamp(line.Substring(cursor + 1, close - cursor - 1), out seconds))
                        stamps.Add(seconds);
                    cursor = close + 1;
                }

                string words = line.Substring(cursor).Trim();
                if (stamps.Count == 0)
                {
                    // Metadata tags carry no digits-as-a-timestamp and no words worth showing.
                    if (words.Length != 0 && cursor == 0)
                        lines.Add(new LyricLine { Seconds = -1, Text = words, Time = "" });
                    continue;
                }
                if (words.Length == 0)
                    continue;

                foreach (double seconds in stamps)
                    lines.Add(new LyricLine
                    {
                        Seconds = seconds,
                        Text = words,
                        Time = Label(seconds)
                    });
            }

            return lines.OrderBy(line => line.Seconds).ToList();
        }

        private static bool TryStamp(string stamp, out double seconds)
        {
            seconds = 0;
            int colon = stamp.IndexOf(':');
            if (colon <= 0)
                return false;

            int minutes;
            if (!int.TryParse(stamp.Substring(0, colon), NumberStyles.Integer, CultureInfo.InvariantCulture, out minutes))
                return false;

            double rest;
            // NetEase writes some stamps as "00:12.34-1". The trailing -1 is a flag, not part of
            // the time, and leaving it in made double.TryParse fail so every such line was
            // dropped — which is why a song with lyrics showed "No lyrics for this track".
            string tail = stamp.Substring(colon + 1);
            int flag = tail.IndexOf('-');
            if (flag > 0)
                tail = tail.Substring(0, flag);
            if (!double.TryParse(tail.Replace(',', '.'), NumberStyles.Float,
                CultureInfo.InvariantCulture, out rest))
                return false;
            if (minutes < 0 || rest < 0 || rest >= 60)
                return false;

            seconds = minutes * 60 + rest;
            return true;
        }

        private static string Label(double seconds)
        {
            var span = TimeSpan.FromSeconds(Math.Max(0, seconds));
            return span.TotalHours >= 1 ? span.ToString(@"h\:mm\:ss") : span.ToString(@"m\:ss");
        }

        /// <summary>
        /// Index of the line that should be lit at a given position, or -1 before the first
        /// stamp. Binary search keeps this cheap even on a long song, because it runs on every
        /// clock tick.
        /// </summary>
        internal static int IndexAt(List<LyricLine> lines, double seconds)
        {
            int low = 0, high = lines.Count - 1, found = -1;
            while (low <= high)
            {
                int middle = (low + high) / 2;
                if (lines[middle].Seconds <= seconds)
                {
                    found = middle;
                    low = middle + 1;
                }
                else
                    high = middle - 1;
            }
            return found;
        }
    }
}
