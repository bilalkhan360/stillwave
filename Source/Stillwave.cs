using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Media.Core;
using Windows.Media.Playback;

[assembly: AssemblyTitle("Stillwave")]
[assembly: AssemblyProduct("Stillwave Music Player")]
[assembly: AssemblyDescription("Windows music player with MusicBrainz, YouTube, and public audio sources")]
[assembly: AssemblyVersion("1.11.0.0")]

namespace Stillwave
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            try
            {
                var application = new Application();
                var player = new PlayerWindow();
                application.Run(player.Window);
            }
            catch (Exception error)
            {
                try
                {
                    System.IO.File.WriteAllText(
                        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "stillwave-startup-error.txt"),
                        error.ToString());
                }
                catch (Exception) { }
                MessageBox.Show("Stillwave could not start.\n\n" + error.Message,
                    "Stillwave", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    internal sealed partial class PlayerWindow
    {
        internal Window Window { get; private set; }
        private readonly ArchiveCatalog archive = new ArchiveCatalog();
        private readonly FunkwhaleCatalog funkwhale = new FunkwhaleCatalog();
        private readonly MusicDlCatalog musicDl = new MusicDlCatalog();
        private readonly GdStudioCatalog gdStudio = new GdStudioCatalog();
        private Bit24Catalog bit24;
        // GD Studio fronts seven services and answers in one call, so it is what a search starts
        // on; 24bit stays available both as its own source and as the backup for a track GD
        // Studio cannot serve.
        private CatalogSource selectedSource = CatalogSource.GdStudio;
        private readonly TextBox query;
        private readonly ListBox recordings;
        private readonly ListBox tracks;
        private readonly TextBlock searchStatus;
        private readonly TextBlock trackStatus;
        private readonly TextBlock pageStatus;
        private readonly FrameworkElement pageControls;
        private readonly Button previousPage;
        private readonly Button nextPage;
        private readonly Button openRecording;
        private readonly Button playSelected;
        private readonly Button transport;
        private readonly FrameworkElement transportPlay;
        private readonly FrameworkElement transportPause;
        private readonly FrameworkElement transportCancel;
        private readonly TextBlock nowPlaying;
        private readonly TextBlock playbackStatus;
        private readonly Image nowArtwork;
        private readonly Button likeButton;
        private readonly Button downloadButton;
        private readonly TextBlock elapsed;
        private readonly TextBlock duration;
        private readonly Slider seek;
        private readonly Slider volume;
        private readonly DispatcherTimer clock;
        private CancellationTokenSource searchRequest;
        private CancellationTokenSource tracksRequest;
        private CancellationTokenSource playbackRequest;
        private CancellationTokenSource downloadRequest;
        private string lastQuery;
        private int pageNumber;
        private bool? usedBroadSearch;
        private MediaPlayer media;
        private MediaSource mediaSource;
        private string trackBuffer;
        private Track currentTrack;
        private bool closed;
        private bool wantsPlayback;
        private bool holdingSeek;
        private bool settingSeek;
        private string transportState = "Play";
        private List<LyricLine> lyrics = new List<LyricLine>();
        private int activeLyric = -1;
        private string sideMode;

        internal PlayerWindow()
        {
            using (var markup = Assembly.GetExecutingAssembly().GetManifestResourceStream("Stillwave.Player.xaml"))
                Window = (Window)XamlReader.Load(markup);

            ApplyBranding();

            query = Find<TextBox>("Query");
            recordings = Find<ListBox>("Recordings");
            tracks = Find<ListBox>("Tracks");
            searchStatus = Find<TextBlock>("SearchStatus");
            trackStatus = Find<TextBlock>("TrackStatus");
            pageStatus = Find<TextBlock>("PageStatus");
            pageControls = Find<FrameworkElement>("PageControls");
            previousPage = Find<Button>("PreviousPage");
            nextPage = Find<Button>("NextPage");
            openRecording = Find<Button>("OpenRecording");
            playSelected = Find<Button>("PlaySelected");
            transport = Find<Button>("Transport");
            transportPlay = Find<FrameworkElement>("TransportPlay");
            transportPause = Find<FrameworkElement>("TransportPause");
            transportCancel = Find<FrameworkElement>("TransportCancel");
            nowPlaying = Find<TextBlock>("NowPlaying");
            playbackStatus = Find<TextBlock>("PlaybackStatus");
            nowArtwork = Find<Image>("NowArtwork");
            likeButton = Find<Button>("Like");
            downloadButton = Find<Button>("Download");
            elapsed = Find<TextBlock>("Elapsed");
            duration = Find<TextBlock>("Duration");
            seek = Find<Slider>("Seek");
            volume = Find<Slider>("Volume");

            Find<Button>("SearchButton").Click += async (sender, args) => await SearchAsync(query.Text, 1);
            // The source picker moved into Settings, so there are no source radios to wire here.
            // SelectSourceAsync is called from ShowSettings instead.
            query.KeyDown += async (sender, args) =>
            {
                if (args.Key != Key.Enter)
                    return;
                args.Handled = true;
                await SearchAsync(query.Text, 1);
            };
            previousPage.Click += async (sender, args) => await SearchAsync(lastQuery, pageNumber - 1, usedBroadSearch);
            nextPage.Click += async (sender, args) => await SearchAsync(lastQuery, pageNumber + 1, usedBroadSearch);
            recordings.SelectionChanged += async (sender, args) => await LoadTracksAsync(recordings.SelectedItem as Recording);
            // A song is playable the moment it is clicked: no detour through the tracks pane.
            // Albums and artists still load their track list, because they have more than one.
            recordings.MouseLeftButtonUp += async (sender, args) =>
            {
                var item = ItemsControl.ContainerFromElement(recordings, args.OriginalSource as DependencyObject) as ListBoxItem;
                var recording = item == null ? null : item.DataContext as Recording;
                if (recording == null || recording.MatchedTracks == null || recording.MatchedTracks.Count != 1)
                    return;
                await PlayRecordingAsync(recording);
            };
            // Right-click selects the row under the pointer, then offers the three actions the
            // result list is missing.
            recordings.PreviewMouseRightButtonDown += (sender, args) =>
            {
                var item = ItemsControl.ContainerFromElement(recordings, args.OriginalSource as DependencyObject) as ListBoxItem;
                if (item != null)
                    item.IsSelected = true;
            };
            recordings.ContextMenu = BuildResultMenu();
            tracks.SelectionChanged += (sender, args) => UpdateTrackSelection();
            playSelected.Click += async (sender, args) => await PlaySelectionAsync(tracks.SelectedItem as Track);
            tracks.KeyDown += async (sender, args) =>
            {
                if (args.Key != Key.Enter || tracks.SelectedItem == null)
                    return;
                args.Handled = true;
                await PlaySelectionAsync(tracks.SelectedItem as Track);
            };
            tracks.MouseDoubleClick += async (sender, args) =>
            {
                if (args.ChangedButton == MouseButton.Left &&
                    ItemsControl.ContainerFromElement(tracks, args.OriginalSource as DependencyObject) is ListBoxItem)
                    await PlaySelectionAsync(tracks.SelectedItem as Track);
            };
            // The per-row heart and download buttons live inside the item template, so they are
            // reached by listening for any Button click bubbling out of the list and reading the
            // track off the Tag. A click must not also start playback.
            tracks.AddHandler(Button.ClickEvent, new RoutedEventHandler((sender, args) =>
            {
                var button = args.OriginalSource as FrameworkElement;
                while (button != null && !(button is Button))
                    button = System.Windows.Media.VisualTreeHelper.GetParent(button) as FrameworkElement;
                var track = button == null ? null : button.Tag as Track;
                if (track == null)
                    return;
                args.Handled = true;
                // Dispatched on the button's own name rather than "anything that is not the
                // heart". A third row button used to be treated as a download without being
                // asked, which is a silent bug that only shows up once someone adds one.
                switch (System.Windows.Automation.AutomationProperties.GetName(button))
                {
                    case "Like this track": ToggleLike(track); break;
                    case "Download this track": StartDownload(track); break;
                }
            }));
            openRecording.Click += (sender, args) => OpenSourcePage(tracks.SelectedItem as Track, recordings.SelectedItem as Recording);
            transport.Click += (sender, args) => TogglePlayback();
            likeButton.Click += (sender, args) => ToggleLike(currentTrack);
            downloadButton.Click += (sender, args) => StartDownload(currentTrack);
            volume.ValueChanged += (sender, args) =>
            {
                if (media != null)
                    media.Volume = volume.Value;
                if (currentVideo != null && videoPlayer != null)
                    videoPlayer.Command("setVolume(" + (int)Math.Round(volume.Value * 100) + ")");
            };
            seek.PreviewMouseLeftButtonDown += (sender, args) => holdingSeek = true;
            seek.AddHandler(UIElement.PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler((sender, args) =>
            {
                if (holdingSeek)
                {
                    holdingSeek = false;
                    SeekToSlider();
                }
            }), true);
            seek.LostMouseCapture += (sender, args) => holdingSeek = false;
            seek.ValueChanged += (sender, args) =>
            {
                if (holdingSeek)
                    elapsed.Text = Track.FormatTime(TimeSpan.FromSeconds(seek.Value));
                else if (!settingSeek)
                    SeekToSlider();
            };

            clock = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            clock.Tick += (sender, args) => UpdateTimeline();
            InitializeLibrary();
            Window.Loaded += (sender, args) => query.Focus();
            Window.Closed += (sender, args) => Close();
        }

        /// <summary>
        /// Wires the Stillwave branding into the shell: the window icon in the title bar and
        /// taskbar, and the logo artwork in the app chrome. The artwork is embedded in the
        /// executable, so it is read straight off the assembly rather than from disk.
        /// </summary>
        private void ApplyBranding()
        {
            try
            {
                Window.Icon = LoadImage("Stillwave.Icon.png");
            }
            catch (Exception)
            {
                // A missing icon is cosmetic; never stop the player over it.
            }

            try
            {
                var glyph = Find<Image>("AppGlyph");
                if (glyph != null)
                    glyph.Source = LoadImage("Stillwave.Glyph.png");

                var wordmark = Find<Image>("AppWordmark");
                if (wordmark != null)
                    wordmark.Source = LoadImage("Stillwave.Logo.png");
            }
            catch (Exception)
            {
                // Same for the in-window artwork: cosmetic only.
            }
        }

        /// <summary>
        /// Reads an embedded PNG from the executable as a frozen bitmap, ready for WPF.
        /// </summary>
        private static BitmapImage LoadImage(string resourceName)
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName))
            {
                if (stream == null)
                    return null;
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = stream;
                image.EndInit();
                image.Freeze();
                return image;
            }
        }

        /// <summary>
        /// Swaps the glyph inside the round play button. The old code set Content to the words
        /// "Play"/"Pause"/"Cancel"; the button now carries three paths instead, so the state is
        /// kept in a field and the visible glyph follows it.
        /// </summary>
        private void SetTransport(string state)
        {
            transportState = state;
            transportPlay.Visibility = state == "Play" ? Visibility.Visible : Visibility.Collapsed;
            transportPause.Visibility = state == "Pause" ? Visibility.Visible : Visibility.Collapsed;
            transportCancel.Visibility = state == "Cancel" ? Visibility.Visible : Visibility.Collapsed;
            System.Windows.Automation.AutomationProperties.SetName(transport,
                state == "Cancel" ? "Cancel loading" : state == "Pause" ? "Pause" : "Play");
        }

        private T Find<T>(string name) where T : FrameworkElement
        {
            return (T)Window.FindName(name);
        }

        private async Task SelectSourceAsync(CatalogSource source)
        {
            if (source == selectedSource)
                return;
            selectedSource = source;
            if (!string.IsNullOrWhiteSpace(query.Text))
                await SearchAsync(query.Text, 1);
        }

        private async Task SearchAsync(string input, int page, bool? broadSearch = null)
        {
            if (string.IsNullOrWhiteSpace(input))
            {
                query.Focus();
                return;
            }

            input = input.Trim();
            string video = YouTubeCatalog.VideoId(input);
            Cancel(ref searchRequest);
            BeginSearchView();
            var request = new CancellationTokenSource();
            searchRequest = request;
            try
            {
                recordings.ItemsSource = null;
                pageControls.Visibility = Visibility.Collapsed;
                searchStatus.ToolTip = null;
                searchStatus.Text = "Searching…";
                lastQuery = input;
                pageNumber = page;
                usedBroadSearch = null;
                var results = new ObservableCollection<Recording>();
                if (video != null)
                {
                    var result = await youtube.LookupVideoAsync(video, request.Token);
                    if (searchRequest == request)
                    {
                        Find<RadioButton>("AllResults").IsChecked = true;
                        results.Add(result);
                        ShowSearchResults(new SearchOutcome[0], results, input, page);
                    }
                    return;
                }

                var pending = new List<Task<SearchOutcome>>();
                // Asked first so its results land while the slower sources are still working.
                if (selectedSource == CatalogSource.GdStudio || selectedSource == CatalogSource.All)
                    pending.Add(ObserveSearch(gdStudio.SearchAsync(input, page, request.Token), gdStudio.Name));
                if (selectedSource == CatalogSource.All)
                    pending.Add(ObserveSearch(musicBrainz.SearchAsync(input, page, request.Token), musicBrainz.Name));
                if (selectedSource == CatalogSource.All || selectedSource == CatalogSource.Funkwhale)
                    pending.Add(ObserveSearch(funkwhale.SearchAsync(input, page, request.Token), funkwhale.Name));
                if ((selectedSource == CatalogSource.All || selectedSource == CatalogSource.InternetArchive) &&
                    ArchiveCatalog.SearchUri(input, page, broadSearch == true) != null)
                    pending.Add(ObserveSearch(archive.SearchAsync(input, page, broadSearch, request.Token), archive.Name));
                if (page == 1 && (selectedSource == CatalogSource.MusicDL || (selectedSource == CatalogSource.All && musicDl.IsAvailable)))
                    pending.Add(ObserveSearch(musicDl.SearchAsync(input, request.Token), musicDl.Name));
                if (page == 1 && (selectedSource == CatalogSource.Bit24 || selectedSource == CatalogSource.All || selectedSource == CatalogSource.MusicBrainz))
                    pending.Add(ObserveSearch(bit24.SearchAsync(input, request.Token), bit24.Name));

                var completed = new List<SearchOutcome>();
                while (pending.Count > 0)
                {
                    var task = await Task.WhenAny(pending);
                    pending.Remove(task);
                    var outcome = await task;
                    if (searchRequest != request)
                        return;

                    completed.Add(outcome);
                    if (outcome.Page != null)
                    {
                        if (outcome.Source == archive.Name)
                            usedBroadSearch = outcome.Page.BroadSearch;
                        if (outcome.Source == musicBrainz.Name)
                        {
                            for (int i = outcome.Page.Recordings.Count - 1; i >= 0; i--)
                                results.Insert(0, outcome.Page.Recordings[i]);
                        }
                        else
                            foreach (var result in outcome.Page.Recordings)
                                results.Add(result);
                    }

                    if (results.Count > 0 || pending.Count == 0)
                    {
                        ShowSearchResults(completed.ToArray(), results, input, page);
                        if (pending.Count > 0)
                            searchStatus.Text += "  ·  Checking more sources…";
                    }
                }
                if (completed.Count == 0)
                    ShowSearchResults(new SearchOutcome[0], results, input, page);
            }
            catch (Exception error)
            {
                if (searchRequest == request)
                    ShowStatus(searchStatus, "Search failed", error);
            }
            finally
            {
                if (searchRequest == request)
                    searchRequest = null;
                request.Dispose();
            }
        }

        private void ShowSearchResults(SearchOutcome[] outcomes, ObservableCollection<Recording> results, string input, int page)
        {
            var pages = outcomes.Where(outcome => outcome != null && outcome.Page != null).Select(outcome => outcome.Page).ToList();
            var failure = outcomes.FirstOrDefault(outcome => outcome != null && outcome.Error != null);
            if (pages.Count == 0 && failure != null)
            {
                ShowStatus(searchStatus, failure.Source + " search failed", failure.Error);
                return;
            }

            pageStatus.Text = "Page " + page;
            previousPage.IsEnabled = page > 1;
            nextPage.IsEnabled = pages.Any(result => result.HasNext);
            pageControls.Visibility = previousPage.IsEnabled || nextPage.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            searchStatus.Text = results.Count == 0 ? (nextPage.IsEnabled ? "No matches on this page. More results are available." :
                "No matches for “" + input.Trim() + "”.") :
                results.Count == 1 ? "1 result on this page" : results.Count.ToString("N0") + " results on this page";
            searchStatus.ToolTip = null;
            if (failure != null)
            {
                searchStatus.Text += "  ·  " + failure.Source + " unavailable";
                searchStatus.ToolTip = failure.Error.GetBaseException().Message;
            }

            if (!ReferenceEquals(recordings.ItemsSource, results))
                recordings.ItemsSource = results;
            FilterResults();
        }

        private static async Task<SearchOutcome> ObserveSearch(Task<SearchPage> search, string source)
        {
            try
            {
                return new SearchOutcome { Page = await search, Source = source };
            }
            catch (Exception error)
            {
                return new SearchOutcome { Source = source, Error = error };
            }
        }

        private sealed class SearchOutcome
        {
            internal SearchPage Page;
            internal string Source;
            internal Exception Error;
        }

        private async Task LoadTracksAsync(Recording recording)
        {
            Cancel(ref tracksRequest);
            tracks.ItemsSource = null;
            openRecording.IsEnabled = recording != null && recording.Details != null;
            trackStatus.ToolTip = null;
            Find<TextBlock>("TrackHeading").Text = recording == null ? "Tracks" : recording.Title;
            // Songs are played from the list itself, so the pane is only shown for a result
            // that genuinely holds a track list.
            ShowTrackPanel(recording != null && recording.Kind != CatalogKind.Song);
            if (recording == null)
            {
                trackStatus.Text = "Choose a result to see its tracks.";
                return;
            }

            var request = new CancellationTokenSource();
            tracksRequest = request;
            try
            {
                trackStatus.Text = "Looking up tracks…";
                var result = await CatalogFor(recording.Source).TracksAsync(recording, request.Token);
                if (tracksRequest != request)
                    return;

                tracks.ItemsSource = result;
                trackStatus.Text = result.Count == 0 ? "This recording has no supported public tracks." : TrackCountLabel();
                if (result.Count > 0)
                    tracks.SelectedItem = result.FirstOrDefault(track => track.IsPlayable && track.Id == recording.MatchedTrackId) ??
                        result.FirstOrDefault(track => track.Id == recording.MatchedTrackId) ?? result[0];
                RefreshTrackState();
            }
            catch (Exception error)
            {
                if (tracksRequest == request)
                    ShowStatus(trackStatus, "Couldn't load tracks", error);
            }
            finally
            {
                if (tracksRequest == request)
                    tracksRequest = null;
                request.Dispose();
            }
        }

        private void UpdateTrackSelection()
        {
            var track = tracks.SelectedItem as Track;
            playSelected.IsEnabled = track != null && track.IsPlayable;
            Find<Button>("SaveTrack").IsEnabled = track != null && track.IsPlayable;
            Find<Button>("RemoveTrack").IsEnabled = activePlaylist != null && track != null;
            Find<Button>("FindOnYouTube").Visibility = track != null && track.Recording.Source == CatalogSource.MusicBrainz ?
                Visibility.Visible : Visibility.Collapsed;
            var recording = recordings.SelectedItem as Recording;
            openRecording.IsEnabled = (track != null && track.Details != null) || (recording != null && recording.Details != null);
            if (track != null)
            {
                if (track.Recording.Source == CatalogSource.MusicBrainz)
                    trackStatus.Text = TrackCountLabel() + " · Checks for FLAC when you play.";
                else
                    trackStatus.Text = track.IsPlayable ? TrackCountLabel() : "Open the source page to play this track.";
            }
        }

        private string TrackCountLabel()
        {
            return tracks.Items.Count == 1 ? "1 track available" : tracks.Items.Count + " tracks available";
        }

        private async Task PlayAsync(Track track)
        {
            if (track == null || !track.IsPlayable)
                return;

            Cancel(ref playbackRequest);
            ReleaseMedia();
            currentTrack = track;
            nowPlaying.Text = track.Title;
            nowPlaying.ToolTip = track.Title + " · " + (track.Artist ?? track.Recording.Title);
            likeButton.DataContext = track;
            downloadButton.DataContext = track;
            ShowArtwork(track);
            ShowLyrics(track);
            SetPlaybackStatus("Finding a playable source…");
            SetTransport("Cancel");
            transport.IsEnabled = true;

            var request = new CancellationTokenSource();
            playbackRequest = request;
            try
            {
                // A Local row is a file that is already paid for. Nothing is asked of any catalog:
                // it plays straight off disk, which is the whole point of the entry.
                if (track.LocalPath != null)
                {
                    await PlayLocalAsync(track, request);
                    return;
                }

                if (track.Recording.Source == CatalogSource.MusicBrainz)
                {
                    SetPlaybackStatus("Checking public FLAC sources…");
                    Track lossless = await FindFlacAsync(track, request.Token);
                    if (lossless != null && await PlayLosslessMatchAsync(lossless, request))
                        return;

                    request.Token.ThrowIfCancellationRequested();
                    SetPlaybackStatus("Looking for this recording on YouTube…");
                    string id = await ResolveVideoAsync(track, request.Token);
                    request.Token.ThrowIfCancellationRequested();
                    if (id != null)
                        await OpenVideoAsync(id, request);
                    else
                    {
                        ReleaseMedia();
                        SetPlaybackStatus("No linked video for this track. Try Find on YouTube.");
                    }
                    return;
                }

                if (track.Recording.Source == CatalogSource.GdStudio)
                {
                    // A row that has been saved plays off disk: its resolved link may already
                    // have expired, and the file is the whole point of having saved it. The
                    // format is read back off the extension so the bar does not claim FLAC for
                    // an MP3 save.
                    string saved = bit24.Permanent(track.DownloadKey);
                    if (track.LocalPath == null && saved != null)
                    {
                        track.LocalPath = saved;
                        bool flac = saved.EndsWith(".flac", StringComparison.OrdinalIgnoreCase);
                        track.Format = flac ? "FLAC" : "MP3";
                        track.Codec = flac ? LosslessFormat.Flac : (LosslessFormat?)null;
                        await PlayLocalAsync(track, request);
                        return;
                    }
                    await PlayGdStudioAsync(track, request);
                    return;
                }

                if (track.Recording.Source == CatalogSource.Bit24)
                {
                    await PlayBit24Async(track, request);
                    return;
                }

                if (track.VideoId != null)
                {
                    await OpenVideoAsync(track.VideoId, request);
                    return;
                }

                if (track.NeedsLookup)
                    track = await RefreshSavedTrackAsync(track, request.Token);
                request.Token.ThrowIfCancellationRequested();
                if (track == null || !await PlayNativeAsync(track, request))
                {
                    if (playbackRequest == request)
                    {
                        ReleaseMedia();
                        SetPlaybackStatus("This track is unavailable from its source.");
                    }
                }
            }
            catch (Exception error)
            {
                if (playbackRequest == request)
                {
                    if (currentVideo != null)
                    {
                        SetTransport("Play");
                        transport.IsEnabled = false;
                        SetPlaybackStatus("Couldn't load the YouTube player. Try Watch on YouTube.", error.Message);
                    }
                    else
                    {
                        ReleaseMedia();
                        ShowStatus(playbackStatus, "Couldn't play this track", error);
                    }
                }
            }
            finally
            {
                if (playbackRequest == request)
                    playbackRequest = null;
                request.Dispose();
            }
        }

        /// <summary>
        /// A minted 24bit link is a bearer token on the CDN, so the native player can
        /// range-request it directly for its whole life. Looping and seeking cost nothing;
        /// the save that runs alongside is what makes the track free forever.
        /// </summary>
        private async Task PlayBit24Async(Track track, CancellationTokenSource request)
        {
            string saved = bit24.Cached(track.Id);
            if (saved != null)
            {
                SetPlaybackStatus(bit24.IsSaved(track.Id) ? "Playing your download…" : "Playing cached copy…");
                if (await TryOpenMediaAsync(track, new Uri(saved), 12, request.Token))
                    return;
                CatalogClient.DeleteBuffer(saved);
                request.Token.ThrowIfCancellationRequested();
                ReleaseMedia();
                SetTransport("Cancel");
                transport.IsEnabled = true;
            }

            SetPlaybackStatus(saved == null ? "Reading the 24bit track page…" : "Reading a replacement page…");
            Uri stream = null;
            Exception failure = null;
            try
            {
                stream = await bit24.ResolveAsync(track, request.Token);
            }
            catch (Exception error)
            {
                if (!(error is QuotaException) && !(error is FormatException) && !(error is HttpRequestException))
                    throw;
                failure = error;
            }

            if (failure != null)
            {
                // 24bit cannot hand over a file for this track right now: its daily visit
                // allowance is spent, the page carried no url, or the browser bridge failed.
                // There is no second source to fall back to any more, so say what went wrong
                // and stop rather than leaving the transport spinning.
                Bit24Catalog.Log("24bit unavailable for " + track.Id + ": " + failure.GetType().Name + " " + failure.Message);
                ReleaseMedia();
                SetPlaybackStatus(failure is QuotaException
                    ? "24bit is closed for today. Reopens in " + Clock(Bit24Catalog.UntilReset()) + "."
                    : "24bit has no file for this track.");
                return;
            }

            request.Token.ThrowIfCancellationRequested();
            SetPlaybackStatus("Connecting to the 24bit stream…");
            // The lyrics ride along in the same payload that minted the url, so a track that had
            // never been fetched has nothing to show until this point. Re-read them now that the
            // payload has arrived, or the drawer would stay empty until the second play.
            ShowLyrics(track);
            // The CDN is slow to start on a cold link — a 113 MB master can sit for twenty
            // seconds before the first byte — so fifteen was cutting off tracks that were
            // about to play.
            bool opened = await TryOpenMediaAsync(track, stream, 45, request.Token);
            Bit24Catalog.Log("open " + track.Id + " -> " + opened);

            // Save either way: the file is what makes the next play free and instant, and a
            // stream that failed to open this time will play from disk next time.
            SaveBit24Async(track, stream, request);

            if (!opened)
            {
                ReleaseMedia();
                SetPlaybackStatus("24bit's CDN was too slow to start. It is downloading — press play again in a moment.");
                return;
            }

            SetPlaybackStatus("Playing · " + (track.VerifiedFormat ?? "FLAC"));
        }

        /// <summary>
        /// Resolves a GD Studio row and plays it. When the service has no file at any bitrate,
        /// 24bit is asked for the same song and its delivery URL is played against this row, so
        /// the queue and the current selection stay exactly as the listener left them.
        /// </summary>
        private async Task PlayGdStudioAsync(Track track, CancellationTokenSource request)
        {
            SetPlaybackStatus("Looking for a " + gdStudio.UpstreamLabel + " stream…");
            bool ready = false;
            try
            {
                ready = await gdStudio.PrepareAsync(track, request.Token);
            }
            catch (Exception error)
            {
                if (request.IsCancellationRequested)
                    return;
                Bit24Catalog.Log("gd " + track.Id + " failed: " + error.GetType().Name + " " + error.Message);
            }

            if (!ready)
            {
                request.Token.ThrowIfCancellationRequested();
                if (!await TryBit24BackupAsync(track, request))
                {
                    ReleaseMedia();
                    SetPlaybackStatus("This song isn't available on " + gdStudio.UpstreamLabel + " right now.");
                    return;
                }
            }

            request.Token.ThrowIfCancellationRequested();
            SetPlaybackStatus("Loading " + track.Format + "…");
            if (!await PlayLosslessMatchAsync(track, request))
            {
                if (playbackRequest == request)
                {
                    ReleaseMedia();
                    SetPlaybackStatus("That stream could not be opened. Try another source.");
                }
                return;
            }
            ShowLyrics(track);
        }

        /// <summary>
        /// The 24bit fallback. Its URL is attached to the same track, so only the audio changes.
        /// </summary>
        private async Task<bool> TryBit24BackupAsync(Track track, CancellationTokenSource request)
        {
            try
            {
                SetPlaybackStatus("Not on " + gdStudio.UpstreamLabel + " — trying 24bit…");
                Uri backup = await bit24.ResolveForQueryAsync(track.Title, track.Artist, request.Token);
                if (backup == null)
                    return false;
                track.Stream = backup;
                track.Codec = LosslessFormat.Flac;
                track.Format = "FLAC";
                track.VerifiedFormat = "FLAC (24bit)";
                Bit24Catalog.Log("gd " + track.Id + " -> 24bit backup");
                return true;
            }
            catch (QuotaException)
            {
                Bit24Catalog.Log("gd " + track.Id + " -> 24bit is closed for today");
                return false;
            }
            catch (Exception error)
            {
                if (request.IsCancellationRequested)
                    return false;
                Bit24Catalog.Log("gd " + track.Id + " -> 24bit backup failed: " + error.Message);
                return false;
            }
        }

        private static string Clock(TimeSpan span)
        {
            return span.TotalHours >= 1 ? (int)span.TotalHours + " h " + span.Minutes + " min" : Math.Max(1, span.Minutes) + " min";
        }

        /// <summary>
        /// Takes the throwaway copy while a track plays, so the next play is instant and free.
        /// This is deliberately not permanent: the buffer folder is evicted on a budget, and
        /// only the Download button writes to the music folder.
        /// </summary>
        private void SaveBit24Async(Track track, Uri stream, CancellationTokenSource request)
        {
            if (bit24.Cached(track.Id) != null)
                return;
            // The playback request is disposed as soon as the stream opens, so the save owns its
            // own cancellation instead of borrowing a token that is already gone.
            var save = new CancellationTokenSource();
#pragma warning disable 4014
            Task.Run(async () =>
            {
                try
                {
                    using (save)
                    {
                        await bit24.SaveAsync(track, stream, save.Token);
                        if (save.IsCancellationRequested || closed)
                            return;
                        Window.Dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (closed)
                                return;
                            if (currentTrack != null && currentTrack.Id == track.Id && bit24.IsSaved(track.Id))
                                SetPlaybackStatus(PlaybackLabel(currentTrack) + " · saved to your library");
                        }));
                    }
                }
                catch (FormatException)
                {
                    // 24bit carries plenty of mp3 uploads beside its masters. The header check
                    // fails on the first four bytes, so nothing is downloaded and nothing is
                    // kept — that is the correct outcome, not a failure worth alarming about.
                    Bit24Catalog.Log("save " + track.Id + " skipped: the source is not lossless");
                }
                catch (Exception error)
                {
                    if (!(error is OperationCanceledException))
                        Bit24Catalog.Log("save " + track.Id + " failed: " + error.GetType().Name + " " + error.Message);
                }
            });
        }

        /// <summary>
        /// The permanent copy, taken only when the listener asks for it. A 24bit track that has
        /// already been played is promoted from the cache by a rename, so it downloads instantly;
        /// a GD Studio row has no cache of its own, so it is resolved and written here.
        /// </summary>
        private void StartDownload(Track track)
        {
            if (track == null || closed || track.Downloading)
                return;
            if (track.LocalPath != null)
            {
                track.Downloaded = true;
                SetPlaybackStatus("Already in your music folder.");
                return;
            }
            if (track.Recording.Source == CatalogSource.GdStudio)
            {
                StartGdDownload(track);
                return;
            }
            if (track.Recording.Source != CatalogSource.Bit24)
            {
                SetPlaybackStatus("This source streams only, so there is nothing to save.");
                return;
            }
            if (bit24.IsSaved(track.DownloadKey))
            {
                track.Downloaded = true;
                SetPlaybackStatus("Already in your music folder.");
                return;
            }

            track.Downloading = true;
            if (currentTrack == track)
                SetPlaybackStatus("Downloading to your music folder…");

            var download = new CancellationTokenSource();
            downloadRequest = download;
#pragma warning disable 4014
            Task.Run(async () =>
            {
                try
                {
                    using (download)
                    {
                        string path = await bit24.DownloadAsync(track, download.Token);
                        Bit24Catalog.Log("download " + track.Id + " -> " + path);
                        if (download.IsCancellationRequested || closed)
                            return;
                        Window.Dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (closed)
                                return;
                            track.Downloading = false;
                            track.Downloaded = true;
                            RefreshRail();
                            if (currentTrack == track)
                                SetPlaybackStatus("Saved to your music folder · " + Path.GetFileName(path));
                            else
                                trackStatus.Text = "Downloaded “" + track.Title + "” to your music folder.";
                        }));
                    }
                }
                catch (FormatException)
                {
                    Bit24Catalog.Log("download " + track.Id + " skipped: the source is not lossless");
                    Window.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        track.Downloading = false;
                        SetPlaybackStatus("This upload is not lossless, so there is nothing to download.");
                    }));
                }
                catch (Exception error)
                {
                    if (error is OperationCanceledException)
                        return;
                    Bit24Catalog.Log("download " + track.Id + " failed: " + error.GetType().Name + " " + error.Message);
                    Window.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        track.Downloading = false;
                        SetPlaybackStatus("Download failed.", error.Message);
                    }));
                }
            });
        }

        /// <summary>
        /// Saves a GD Studio row. The service's links are signed and expire, so one is resolved
        /// here unless the row is the one currently playing — a playing row already holds a live
        /// stream, and anything else may have been sitting on screen for an hour. The quality that
        /// was asked for is honoured, which means a lossless request the service answered with MP3
        /// is saved as MP3: a real file, labelled for what it is.
        /// </summary>
        private void StartGdDownload(Track track)
        {
            Uri stream = currentTrack == track ? track.Stream : null;
            string quality = track.Format;

            track.Downloading = true;
            if (currentTrack == track)
                SetPlaybackStatus("Downloading to your music folder…");

            var download = new CancellationTokenSource();
            downloadRequest = download;
#pragma warning disable 4014
            Task.Run(async () =>
            {
                try
                {
                    using (download)
                    {
                        if (stream == null)
                        {
                            // Clear it first: PrepareAsync treats a non-null Stream as already
                            // resolved, and a link left over from an earlier play is stale.
                            track.Stream = null;
                            bool ready = await gdStudio.PrepareAsync(track, download.Token);
                            if (!ready || track.Stream == null)
                                throw new InvalidOperationException(
                                    "This song isn't available on " + gdStudio.UpstreamLabel + " right now.");
                            stream = track.Stream;
                            quality = track.Format;
                        }

                        string path = await bit24.SaveTrackAsync(track, stream, download.Token);
                        Bit24Catalog.Log("download " + track.Id + " -> " + path);
                        if (download.IsCancellationRequested || closed)
                            return;
                        Window.Dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (closed)
                                return;
                            track.Downloading = false;
                            track.Downloaded = true;
                            RefreshRail();
                            string saved = "Saved to your music folder · " + Path.GetFileName(path);
                            if (currentTrack == track)
                                SetPlaybackStatus(saved);
                            else
                                trackStatus.Text = "Downloaded “" + track.Title + "” to your music folder.";
                            // A lossy save is still worth saying out loud: the listener asked for
                            // lossless and the service had none, so the row must not imply FLAC.
                            if (!string.IsNullOrEmpty(quality) && quality.StartsWith("MP3", StringComparison.Ordinal))
                                SetPlaybackStatus(saved + " · the service had no lossless copy of this one.");
                        }));
                    }
                }
                catch (Exception error)
                {
                    if (error is OperationCanceledException)
                        return;
                    Bit24Catalog.Log("download " + track.Id + " failed: " + error.GetType().Name + " " + error.Message);
                    Window.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        track.Downloading = false;
                        SetPlaybackStatus("Download failed.", error.Message);
                    }));
                }
            });
        }

        /// <summary>
        /// Plays a file from the music folder. The file can have been deleted by hand since the
        /// list was built, so its presence is checked rather than assumed, and a row whose file
        /// has gone says so instead of failing somewhere deep in the media stack.
        /// </summary>
        private async Task PlayLocalAsync(Track track, CancellationTokenSource request)
        {
            if (!File.Exists(track.LocalPath))
            {
                SetPlaybackStatus("That file is no longer in your music folder.");
                RefreshRail();
                return;
            }

            SetPlaybackStatus("Opening your download…");
            if (await TryOpenMediaAsync(track, new Uri(track.LocalPath), 15, request.Token))
                return;

            ReleaseMedia();
            SetPlaybackStatus("That file could not be opened. It may be locked by another program.");
        }

        private async Task<bool> PlayLosslessMatchAsync(Track track, CancellationTokenSource request)
        {
            try
            {
                if (await PlayNativeAsync(track, request))
                    return true;
            }
            catch (Exception error)
            {
                if (request.IsCancellationRequested || (!(error is HttpRequestException) &&
                    !(error is OperationCanceledException) && !(error is System.IO.IOException) &&
                    !(error is FormatException) && !(error is NotSupportedException)))
                    throw;
            }
            request.Token.ThrowIfCancellationRequested();
            ReleaseMedia();
            SetTransport("Cancel");
            transport.IsEnabled = true;
            return false;
        }

        private async Task<bool> PlayNativeAsync(Track track, CancellationTokenSource request)
        {
            if (track.Recording.Source == CatalogSource.InternetArchive && track.Codec == LosslessFormat.Flac)
            {
                SetPlaybackStatus("Finding the public audio stream…");
                Uri direct = await archive.ResolvePlaybackUriAsync(track, request.Token);
                request.Token.ThrowIfCancellationRequested();
                if (direct != null)
                {
                    SetPlaybackStatus("Connecting to Internet Archive…");
                    if (await TryOpenMediaAsync(track, direct, 8, request.Token))
                        return true;
                    ReleaseMedia();
                    SetTransport("Cancel");
                    transport.IsEnabled = true;
                }
            }

            SetPlaybackStatus("Loading " + track.Format + "…");
            var progress = new Progress<long>(bytes =>
            {
                if (playbackRequest == request && trackBuffer == null)
                    SetPlaybackStatus("Loading " + track.Format + " · " + (bytes / 1048576.0).ToString("0.0") + " MB");
            });
            var buffer = await CatalogFor(track.Recording.Source).BufferTrackAsync(track, progress, request.Token);
            if (playbackRequest != request)
            {
                CatalogClient.DeleteBuffer(buffer);
                return false;
            }

            trackBuffer = buffer;
            return await TryOpenMediaAsync(track, new Uri(buffer), 12, request.Token);
        }

        private async Task<bool> TryOpenMediaAsync(Track track, Uri source, int seconds, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            var opened = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            try { StartMedia(track, source, opened); }
            catch (System.Runtime.InteropServices.COMException) { return false; }
            catch (InvalidOperationException) { return false; }

            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            {
                var deadline = Task.Delay(TimeSpan.FromSeconds(seconds), timeout.Token);
                var finished = await Task.WhenAny(opened.Task, deadline);
                timeout.Cancel();
                cancellation.ThrowIfCancellationRequested();
                return finished == opened.Task && opened.Task.Result;
            }
        }

        private void StartMedia(Track track, Uri source, TaskCompletionSource<bool> directOpened)
        {
            var player = new MediaPlayer { Volume = volume.Value };
            currentTrack = track;
            media = player;
            mediaSource = MediaSource.CreateFromUri(source);
            player.MediaOpened += (sender, args) => OnPlayerThread(sender, () =>
            {
                if (directOpened != null)
                    directOpened.TrySetResult(true);
                SetTransport(wantsPlayback ? "Pause" : "Play");
                transport.IsEnabled = true;
                SetPlaybackStatus(PlaybackLabel(track));
                clock.Start();
                UpdateTimeline();
            });
            player.MediaFailed += (sender, args) =>
            {
                string detail = args.ErrorMessage;
                OnPlayerThread(sender, () =>
                {
                    if (directOpened != null && directOpened.TrySetResult(false))
                        return;
                    ReleaseMedia();
                    SetPlaybackStatus("This " + track.Format + " track couldn't play.", detail);
                });
            };
            player.MediaEnded += (sender, args) => OnPlayerThread(sender, () => FinishTrack(track.PlaybackFormat));
            player.PlaybackSession.BufferingStarted += (sender, args) => OnPlayerThread(player, () =>
            {
                if (wantsPlayback)
                    SetPlaybackStatus("Buffering " + track.PlaybackFormat + "…");
            });
            player.PlaybackSession.BufferingEnded += (sender, args) => OnPlayerThread(player, () =>
            {
                if (wantsPlayback)
                    SetPlaybackStatus(PlaybackLabel(track));
            });
            wantsPlayback = true;
            SetTransport(directOpened == null ? "Pause" : "Cancel");
            player.Source = mediaSource;
            player.Play();
        }

        private string PlaybackLabel(Track track)
        {
            return (trackBuffer == null ? "Streaming · " : "Playing · ") + track.PlaybackFormat;
        }

        private void OnPlayerThread(MediaPlayer player, Action action)
        {
            Window.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!closed && player != null && ReferenceEquals(media, player))
                    action();
            }));
        }

        private void TogglePlayback()
        {
            if (playbackRequest != null && transportState == "Cancel")
            {
                Cancel(ref playbackRequest);
                ReleaseMedia();
                SetPlaybackStatus("Loading canceled.");
                return;
            }
            if (currentVideo != null)
            {
                if (videoReady && Window.IsActive && Window.WindowState != WindowState.Minimized)
                    videoPlayer.Command(wantsPlayback ? "pause()" : "play()");
                return;
            }
            if (media == null)
                return;

            wantsPlayback = !wantsPlayback;
            SetTransport(wantsPlayback ? "Pause" : "Play");
            if (wantsPlayback)
            {
                if (media.PlaybackSession.Position >= media.PlaybackSession.NaturalDuration && media.PlaybackSession.CanSeek)
                    media.PlaybackSession.Position = TimeSpan.Zero;
                media.Play();
                SetPlaybackStatus(PlaybackLabel(currentTrack));
            }
            else
            {
                media.Pause();
                SetPlaybackStatus("Paused · " + currentTrack.PlaybackFormat);
            }
        }

        private void UpdateTimeline()
        {
            if (media == null || holdingSeek)
                return;

            var session = media.PlaybackSession;
            TimeSpan length = session.NaturalDuration;
            TimeSpan position = session.Position;
            SetTimeline(position, length, session.CanSeek);
        }

        private void SetTimeline(TimeSpan position, TimeSpan length, bool canSeek)
        {
            settingSeek = true;
            seek.IsEnabled = canSeek && length > TimeSpan.Zero;
            seek.Maximum = Math.Max(1, length.TotalSeconds);
            seek.Value = Math.Max(0, Math.Min(position.TotalSeconds, seek.Maximum));
            settingSeek = false;
            elapsed.Text = Track.FormatTime(position);
            duration.Text = Track.FormatTime(length);
            HighlightLyric(position.TotalSeconds);
        }

        private void SeekToSlider()
        {
            if (media != null && seek.IsEnabled && media.PlaybackSession.CanSeek)
                media.PlaybackSession.Position = TimeSpan.FromSeconds(seek.Value);
            else if (currentVideo != null && videoReady && seek.IsEnabled)
                videoPlayer.Command("seek(" + seek.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")");
        }

        private void ReleaseMedia()
        {
            HideVideo();
            clock.Stop();
            var oldMedia = media;
            media = null;
            if (oldMedia != null)
                oldMedia.Dispose();
            if (mediaSource != null)
                mediaSource.Dispose();
            mediaSource = null;
            CatalogClient.DeleteBuffer(trackBuffer);
            trackBuffer = null;
            transport.IsEnabled = false;
            SetTransport("Play");
            wantsPlayback = false;
            holdingSeek = false;
            SetTimeline(TimeSpan.Zero, TimeSpan.Zero, false);
        }

        private void SetPlaybackStatus(string message, string detail = null)
        {
            playbackStatus.Text = message;
            playbackStatus.ToolTip = detail ?? message;
        }

        /// <summary>
        /// Puts the current track's cover in the player bar. The 24bit search rows carry a cover
        /// URL, and the saved-track path reconstructs a Recording without one, so an absent
        /// image simply leaves the note glyph showing.
        /// </summary>
        private void ShowArtwork(Track track)
        {
            Uri artwork = track == null || track.Recording == null ? null : track.Recording.Artwork;
            if (artwork == null)
            {
                nowArtwork.Source = null;
                return;
            }
            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.UriSource = artwork;
                image.DecodePixelWidth = 112;
                image.EndInit();
                nowArtwork.Source = image;
            }
            catch (NotSupportedException) { nowArtwork.Source = null; }
            catch (ArgumentException) { nowArtwork.Source = null; }
        }

        /// <summary>
        /// Loads the lrc text 24bit returned with the track. Nothing is asked for here: the lyrics
        /// arrive on the same call that mints the audio URL, and are remembered by track id.
        /// </summary>
        private void ShowLyrics(Track track)
        {
            var lines = new List<LyricLine>();
            string raw = track == null || track.Recording == null || track.Recording.Source != CatalogSource.Bit24
                ? null : bit24.LyricsFor(track.Id);
            if (raw != null)
                lines = Lrc.Parse(raw);

            lyrics = lines;
            activeLyric = -1;
            Find<ItemsControl>("Lyrics").ItemsSource = lines;
            if (sideMode == "lyrics")
                Find<TextBlock>("SideHeading").Text = lines.Count == 0 ? "No lyrics for this track" : "Lyrics";

            // 24bit ships its lyric with the payload that mints the url; GD Studio keeps it
            // behind a second call, so an empty drawer is filled in when the answer arrives.
            if (lines.Count == 0 && track != null && track.Recording != null &&
                track.Recording.Source == CatalogSource.GdStudio)
                LoadGdLyrics(track);
        }

        private async void LoadGdLyrics(Track track)
        {
            try
            {
                string text = await gdStudio.LyricsAsync(track, CancellationToken.None);
                if (closed || currentTrack != track || string.IsNullOrWhiteSpace(text))
                    return;
                var lines = Lrc.Parse(text);
                if (lines.Count == 0)
                    return;
                lyrics = lines;
                activeLyric = -1;
                Find<ItemsControl>("Lyrics").ItemsSource = lines;
                if (sideMode == "lyrics")
                    Find<TextBlock>("SideHeading").Text = "Lyrics";
            }
            catch (Exception error)
            {
                Bit24Catalog.Log("gd lyrics " + track.Id + " failed: " + error.Message);
            }
        }

        private void HighlightLyric(double seconds)
        {
            if (lyrics.Count == 0)
                return;
            int index = Lrc.IndexAt(lyrics, seconds);
            if (index == activeLyric)
                return;
            if (activeLyric >= 0 && activeLyric < lyrics.Count)
                lyrics[activeLyric].IsActive = false;
            activeLyric = index;
            if (index < 0)
                return;
            lyrics[index].IsActive = true;
            if (sideMode != "lyrics")
                return;
            var view = Find<ScrollViewer>("LyricsView");
            var container = Find<ItemsControl>("Lyrics").ItemContainerGenerator.ContainerFromIndex(index) as FrameworkElement;
            if (container == null || view == null)
                return;
            // TransformToAncestor measures from the viewer's top edge, not the top of its
            // content, so the current offset has to be added back or the line lands in the
            // wrong place once the list has already been scrolled.
            double offset = container.TransformToAncestor(view).Transform(new System.Windows.Point(0, 0)).Y;
            view.ScrollToVerticalOffset(Math.Max(0, view.VerticalOffset + offset - view.ViewportHeight / 3));
        }

        private static void OpenSourcePage(Track track, Recording recording)
        {
            Uri details = track != null && track.Details != null ? track.Details : recording == null ? null : recording.Details;
            OpenLink(details);
        }

        private static void OpenLink(Uri details)
        {
            if (details == null)
                return;
            try
            {
                Process.Start(new ProcessStartInfo(details.AbsoluteUri) { UseShellExecute = true });
            }
            catch (System.ComponentModel.Win32Exception)
            {
                MessageBox.Show(details.AbsoluteUri, "Recording source", MessageBoxButton.OK);
            }
        }

        private static void ShowStatus(TextBlock status, string action, Exception error)
        {
            // The bridge subtype has to be tested first: it descends from HttpRequestException,
            // and its messages are the specific ones worth showing ("Chrome was not found",
            // "Cloudflare's check did not finish") rather than the generic network advice.
            status.Text = action + (error is BridgeException ? ". " + error.Message :
                error is OperationCanceledException ? ". The request timed out." :
                error is HttpRequestException ? ". Check your connection and try again." : ". " + error.Message);
            status.ToolTip = error.GetBaseException().Message;
        }

        private static void Cancel(ref CancellationTokenSource request)
        {
            var previous = request;
            request = null;
            if (previous == null)
                return;
            try { previous.Cancel(); }
            // A finished background task disposes its own source, and Close still holds a
            // reference to it. Cancelling a disposed source throws, which would take the whole
            // window down on exit for no reason at all.
            catch (ObjectDisposedException) { }
        }

        private CatalogClient CatalogFor(CatalogSource source)
        {
            switch (source)
            {
                case CatalogSource.Funkwhale: return funkwhale;
                case CatalogSource.InternetArchive: return archive;
                case CatalogSource.MusicDL: return musicDl;
                case CatalogSource.Bit24: return bit24;
                case CatalogSource.GdStudio: return gdStudio;
                case CatalogSource.MusicBrainz: return musicBrainz;
                case CatalogSource.YouTube: return youtube;
                default: throw new ArgumentOutOfRangeException("source");
            }
        }

        private void Close()
        {
            closed = true;
            Cancel(ref searchRequest);
            Cancel(ref tracksRequest);
            Cancel(ref playbackRequest);
            Cancel(ref downloadRequest);
            Cancel(ref titleRequest);
            ReleaseMedia();
            if (videoPlayer != null)
                videoPlayer.Dispose();
            archive.Dispose();
            funkwhale.Dispose();
            musicDl.Dispose();
            bit24.Dispose();
            musicBrainz.Dispose();
            youtube.Dispose();
        }
    }
}
