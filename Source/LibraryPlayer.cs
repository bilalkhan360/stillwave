using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Data;
using System.Windows.Media;

namespace Stillwave
{
    internal sealed partial class PlayerWindow
    {
        private readonly MusicBrainzCatalog musicBrainz = new MusicBrainzCatalog();
        private readonly YouTubeCatalog youtube = new YouTubeCatalog();
        private List<Playlist> playlists = new List<Playlist>();
        private Playlist activePlaylist;
        private List<Recording> chart;
        private DateTime chartLoaded;
        /// <summary>Which chart the cache above holds, so changing it reloads instead of reusing.</summary>
        private string chartId = GdStudioCatalog.Charts[0][0];
        private string homeChart = GdStudioCatalog.Charts[0][0];
        private bool onHome;
        private bool changingPlaylist;
        private string currentVideo;
        private YouTubePlayer videoPlayer;
        private List<Track> queue = new List<Track>();
        private int queueIndex = -1;
        private bool videoReady;
        private ICollectionView filteredView;
        private CatalogKind filteredKind;
        private bool shuffle;
        private int repeatMode; // 0 off, 1 all, 2 one
        private readonly Random random = new Random();
        private const string LikedName = "Liked songs";
        private const string LocalName = "Local";
        private CancellationTokenSource titleRequest;

        /// <summary>
        /// What the rail shows: Local first, then the saved playlists. Local is rebuilt from the
        /// music folder on every bind, so a download that has just landed appears without a
        /// restart and a file deleted by hand disappears instead of leaving a dead row.
        /// </summary>
        private List<Playlist> RailItems()
        {
            var items = new List<Playlist> { LocalPlaylist() };
            items.AddRange(playlists);
            return items;
        }

        private Playlist LocalPlaylist()
        {
            var tracks = bit24.LocalTracks();
            return new Playlist
            {
                Name = LocalName,
                IsLocal = true,
                Tracks = tracks.Select(track => SavedTrack.FromTrack(track)).ToList()
            };
        }

        /// <summary>
        /// Re-reads the music folder and re-selects whatever was showing. Called after a download
        /// finishes, because the Local entry is the one place that has to notice.
        /// </summary>
        private void RefreshRail()
        {
            var sidebar = Find<ListBox>("Playlists");
            string show = activePlaylist == null ? null : activePlaylist.Name;
            changingPlaylist = true;
            sidebar.ItemsSource = RailItems();
            sidebar.SelectedItem = show == null ? null :
                ((List<Playlist>)sidebar.ItemsSource).FirstOrDefault(list => list.Name == show);
            changingPlaylist = false;
            if (activePlaylist != null && activePlaylist.IsLocal)
                ShowLocal();
        }

        private void InitializeLibrary()
        {
            bit24 = new Bit24Catalog();
            try { playlists = LibraryStore.Load(); }
            catch (Exception error) { ShowStatus(Find<TextBlock>("SearchStatus"), "Couldn't load playlists", error); }

            Find<ListBox>("Playlists").ItemsSource = RailItems();
            Find<ListBox>("Playlists").SelectionChanged += (sender, args) =>
            {
                if (changingPlaylist)
                    return;
                var selected = Find<ListBox>("Playlists").SelectedItem as Playlist;
                if (selected != null && selected.IsLocal)
                    ShowLocal();
                else if (selected != null)
                    ShowPlaylist(selected);
            };
            Find<Button>("Home").Click += async (sender, args) => await ShowHomeAsync();
            Find<Button>("NewPlaylist").Click += (sender, args) => CreatePlaylist(null);
            Find<Button>("SaveTrack").Click += (sender, args) => SaveSelectedTrack();
            Find<Button>("RemoveTrack").Click += (sender, args) => RemoveSelectedTrack();
            Find<Button>("Settings").Click += async (sender, args) => await ShowSettingsAsync();
            Find<Button>("NextTrack").Click += async (sender, args) => await MoveQueueAsync(1);
            Find<Button>("PreviousTrack").Click += async (sender, args) => await MoveQueueAsync(-1);
            Find<Button>("Shuffle").Click += (sender, args) =>
            {
                shuffle = !shuffle;
                UpdateModeButtons();
                UpdateQueueButtons();
            };
            Find<Button>("Repeat").Click += (sender, args) =>
            {
                repeatMode = (repeatMode + 1) % 3;
                UpdateModeButtons();
                UpdateQueueButtons();
            };
            Find<Button>("ShowLyrics").Click += (sender, args) => ToggleSide("lyrics");
            Find<Button>("ShowQueue").Click += (sender, args) => ToggleSide("queue");
            Find<Button>("WatchOnYouTube").Click += (sender, args) =>
            {
                if (currentVideo != null)
                    OpenLink(YouTubeCatalog.WatchUri(currentVideo));
            };
            Find<Button>("FindOnYouTube").Click += (sender, args) =>
            {
                var track = tracks.SelectedItem as Track;
                if (track != null)
                    OpenLink(track.VideoId == null ? YouTubeCatalog.SearchUri(YouTubeCatalog.SearchText(track)) :
                        YouTubeCatalog.WatchUri(track.VideoId));
            };
            foreach (string filter in new[] { "AllResults", "SongResults", "ArtistResults", "AlbumResults" })
                Find<RadioButton>(filter).Checked += (sender, args) => FilterResults();

            UpdateModeButtons();

            Window.Loaded += async (sender, args) => await ShowHomeAsync();
            Window.Deactivated += (sender, args) => PauseHiddenVideo();
            Window.StateChanged += (sender, args) =>
            {
                if (Window.WindowState == WindowState.Minimized)
                    PauseHiddenVideo();
            };
        }

        /// <summary>
        /// Opens or closes the right-hand drawer. The two share one panel because only one of them
        /// is ever wanted at a time, and a 1280-wide window cannot spare room for both.
        /// </summary>
        private void ToggleSide(string mode)
        {
            sideMode = sideMode == mode ? null : mode;
            var panel = Find<FrameworkElement>("SidePanel");
            panel.Visibility = sideMode == null ? Visibility.Collapsed : Visibility.Visible;
            Find<FrameworkElement>("LyricsView").Visibility = sideMode == "lyrics" ? Visibility.Visible : Visibility.Collapsed;
            Find<FrameworkElement>("QueueView").Visibility = sideMode == "queue" ? Visibility.Visible : Visibility.Collapsed;

            if (sideMode == "lyrics")
            {
                Find<TextBlock>("SideHeading").Text = lyrics.Count == 0 ? "No lyrics for this track" : "Lyrics";
                HighlightLyric(media == null ? 0 : media.PlaybackSession.Position.TotalSeconds);
            }
            else if (sideMode == "queue")
            {
                Find<TextBlock>("SideHeading").Text = "Queue";
                var view = Find<ListBox>("QueueView");
                view.ItemsSource = null;
                view.ItemsSource = queue;
                view.SelectedIndex = queueIndex;
            }
        }

        /// <summary>
        /// Lights the shuffle and repeat buttons when they are on. Accent colour alone would be
        /// easy to miss on a dark bar, so the repeat button also swaps to its repeat-one glyph.
        /// </summary>
        private void UpdateModeButtons()
        {
            var accent = (Brush)Window.FindResource("Accent");
            var muted = (Brush)Window.FindResource("Muted");
            Find<Button>("Shuffle").Foreground = shuffle ? accent : muted;
            Find<Button>("Repeat").Foreground = repeatMode == 0 ? muted : accent;
            Find<FrameworkElement>("RepeatAll").Visibility = repeatMode == 2 ? Visibility.Collapsed : Visibility.Visible;
            Find<FrameworkElement>("RepeatOne").Visibility = repeatMode == 2 ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetName(Find<Button>("Shuffle"), shuffle ? "Shuffle on" : "Shuffle off");
            AutomationProperties.SetName(Find<Button>("Repeat"),
                repeatMode == 0 ? "Repeat off" : repeatMode == 1 ? "Repeat all" : "Repeat one");
        }

        /// <summary>
        /// Reads the stored playlists and marks every visible row. A track's Liked and Downloaded
        /// flags are derived, not stored on the track, so they have to be re-applied whenever the
        /// list is rebuilt or the library changes underneath it.
        /// </summary>
        private void RefreshTrackState()
        {
            var liked = playlists.FirstOrDefault(list => string.Equals(list.Name, LikedName, StringComparison.OrdinalIgnoreCase));
            foreach (var track in tracks.Items.OfType<Track>())
            {
                track.Liked = liked != null && liked.Tracks.Any(saved => saved != null && saved.TrackId == track.Id &&
                    saved.RecordingId == track.Recording.Id && saved.Source == track.Recording.Source.ToString());
                track.Downloaded = IsOnDisk(track);
            }
            if (currentTrack != null)
            {
                currentTrack.Liked = liked != null && liked.Tracks.Any(saved => saved != null && saved.TrackId == currentTrack.Id &&
                    saved.RecordingId == currentTrack.Recording.Id && saved.Source == currentTrack.Recording.Source.ToString());
                currentTrack.Downloaded = IsOnDisk(currentTrack);
            }
        }

        /// <summary>
        /// Whether a row already has a file. The name index is keyed by id and both sources write
        /// through it, so one lookup covers 24bit and GD Studio alike; the path check catches the
        /// Local rows, which are the file rather than a catalog id.
        /// </summary>
        private bool IsOnDisk(Track track)
        {
            return track.LocalPath != null ||
                (track.CanDownload && bit24.IsSaved(track.DownloadKey));
        }

        /// <summary>
        /// Adds a track to Liked songs, or takes it out if it is already there. The playlist is
        /// created on first use, so liking never forces a name prompt on the listener.
        /// </summary>
        private void ToggleLike(Track track)
        {
            if (track == null)
                return;

            bool wasLiked = track.Liked;
            try
            {
                playlists = LibraryStore.Update(lists =>
                {
                    var liked = lists.FirstOrDefault(list => string.Equals(list.Name, LikedName, StringComparison.OrdinalIgnoreCase));
                    if (liked == null)
                    {
                        liked = new Playlist { Name = LikedName, Tracks = new List<SavedTrack>() };
                        lists.Insert(0, liked);
                    }

                    int index = liked.Tracks.FindIndex(saved => saved != null && saved.TrackId == track.Id &&
                        saved.RecordingId == track.Recording.Id && saved.Source == track.Recording.Source.ToString());
                    if (wasLiked)
                    {
                        if (index >= 0)
                            liked.Tracks.RemoveAt(index);
                    }
                    else if (index < 0)
                        liked.Tracks.Add(SavedTrack.FromTrack(track));
                });
            }
            catch (Exception error)
            {
                ShowStatus(playbackStatus, "Couldn't update Liked songs", error);
                return;
            }

            changingPlaylist = true;
            Find<ListBox>("Playlists").ItemsSource = RailItems();
            changingPlaylist = false;
            RefreshTrackState();
            SetPlaybackStatus(wasLiked ? "Removed from Liked songs" : "Added to Liked songs");
        }

        private void UpdatePageLayout(bool playlist)
        {
            var results = Find<FrameworkElement>("ResultPanel");
            results.Visibility = playlist ? Visibility.Collapsed : Visibility.Visible;
            // Reset the span as well: a search view stretches the results list over the whole
            // width, and without this the next playlist view would keep that span and overlap
            // the detail pane.
            Grid.SetColumn(results, 0);
            Grid.SetColumnSpan(results, 1);
            var detail = Find<FrameworkElement>("TrackPanel");
            // A playlist is the tracks pane spanning the whole page. It has to be made visible
            // here as well as moved: every route into a playlist passes through a search or a
            // song row, and both collapse the pane with ShowTrackPanel(false) — moving a
            // collapsed pane leaves the page blank, which is what a playlist looked like.
            detail.Visibility = playlist ? Visibility.Visible : Visibility.Collapsed;
            Grid.SetColumn(detail, playlist ? 0 : 2);
            Grid.SetColumnSpan(detail, playlist ? 3 : 1);
            // Local rows are files, not entries in a saved list, so there is nothing to remove
            // from and no saved copy to rewrite. Deleting the audio itself is not offered here.
            bool removable = playlist && activePlaylist != null && !activePlaylist.IsLocal;
            Find<Button>("RemoveTrack").Visibility = removable ? Visibility.Visible : Visibility.Collapsed;
        }

        private void LeavePlaylist()
        {
            activePlaylist = null;
            changingPlaylist = true;
            Find<ListBox>("Playlists").SelectedItem = null;
            changingPlaylist = false;
            UpdatePageLayout(false);
        }

        private async Task ShowHomeAsync()
        {
            LeavePlaylist();
            onHome = true;
            Find<TextBlock>("ResultHeading").Text = "Trending";
            Find<FrameworkElement>("ResultFilters").Visibility = Visibility.Collapsed;
            pageControls.Visibility = Visibility.Collapsed;
            ShowTrackPanel(false);
            Cancel(ref searchRequest);

            if (chart != null && chartId == homeChart && DateTime.UtcNow - chartLoaded < TimeSpan.FromMinutes(30))
            {
                PresentChart();
                return;
            }

            var request = new CancellationTokenSource();
            searchRequest = request;
            recordings.ItemsSource = null;
            searchStatus.ToolTip = null;
            searchStatus.Text = "Loading " + ChartLabel(homeChart) + "…";
            try
            {
                // GD Studio charts are playable straight away; ListenBrainz only names
                // recordings that then need a video lookup, so it is the fallback.
                List<Recording> result = null;
                Exception failure = null;
                try
                {
                    result = await gdStudio.ChartAsync(homeChart, request.Token);
                    if (searchRequest != request)
                        return;
                    if (result.Count > 0)
                        chartId = homeChart;
                    else
                        result = null;
                }
                catch (Exception error)
                {
                    if (searchRequest != request)
                        return;
                    failure = error;
                }

                if (result == null)
                {
                    searchStatus.Text = "Loading ListenBrainz chart…";
                    try
                    {
                        result = await musicBrainz.TrendingAsync(request.Token);
                        if (searchRequest != request)
                            return;
                    }
                    catch (Exception error)
                    {
                        if (searchRequest != request)
                            return;
                        if (failure == null)
                            failure = error;
                        result = new List<Recording>();
                    }
                    chartId = null;
                }

                chart = result;
                chartLoaded = DateTime.UtcNow;
                PresentChart();
                if (chart.Count == 0 && failure != null)
                    ShowStatus(searchStatus, "Couldn't load a chart", failure);
            }
            finally
            {
                if (searchRequest == request)
                    searchRequest = null;
                request.Dispose();
            }
        }

        private void PresentChart()
        {
            recordings.ItemsSource = chart;
            string label = chartId == null ? null : ChartLabel(chartId);
            searchStatus.Text = chart.Count == 0 ? "The chart is temporarily unavailable."
                : label != null ? label + " · GD Studio" : "Weekly top tracks · ListenBrainz";
            searchStatus.ToolTip = null;
            recordings.SelectedIndex = chart.Count == 0 ? -1 : 0;
        }

        private static string ChartLabel(string id)
        {
            foreach (var entry in GdStudioCatalog.Charts)
                if (entry[0] == id)
                    return entry[1];
            return "Top tracks";
        }

        private void BeginSearchView()
        {
            LeavePlaylist();
            onHome = false;
            Find<TextBlock>("ResultHeading").Text = "Search results";
            Find<FrameworkElement>("ResultFilters").Visibility = selectedSource == CatalogSource.All ? Visibility.Visible : Visibility.Collapsed;
            ShowTrackPanel(false);
        }

        private void FilterResults()
        {
            if (recordings.ItemsSource == null || onHome || activePlaylist != null)
                return;

            var view = CollectionViewSource.GetDefaultView(recordings.ItemsSource);
            CatalogKind kind = Find<RadioButton>("ArtistResults").IsChecked == true ? CatalogKind.Artist :
                Find<RadioButton>("AlbumResults").IsChecked == true ? CatalogKind.Album :
                Find<RadioButton>("SongResults").IsChecked == true ? CatalogKind.Song : CatalogKind.Source;
            if (selectedSource != CatalogSource.All)
                kind = CatalogKind.Source;
            if (view != filteredView || kind != filteredKind)
            {
                filteredView = view;
                filteredKind = kind;
                view.Filter = kind == CatalogKind.Source ? null : new Predicate<object>(item => ((Recording)item).Kind == kind);
            }
            if (recordings.SelectedIndex < 0 && recordings.Items.Count > 0)
                recordings.SelectedIndex = 0;
        }

        /// <summary>
        /// The downloads, shown from the files themselves. Nothing here comes from playlists.json:
        /// the rows carry their own path, so a track plays even if the id index lost it.
        /// </summary>
        private void ShowLocal()
        {
            Cancel(ref searchRequest);
            Cancel(ref tracksRequest);
            onHome = false;
            recordings.ItemsSource = null;
            activePlaylist = LocalPlaylist();
            UpdatePageLayout(true);
            Find<TextBlock>("TrackHeading").Text = LocalName;

            var entries = bit24.LocalTracks();
            tracks.ItemsSource = entries;
            tracks.SelectedIndex = entries.Count > 0 ? 0 : -1;
            trackStatus.Text = entries.Count > 0
                ? entries.Count + (entries.Count == 1 ? " downloaded track" : " downloaded tracks") + " in your music folder."
                : "Nothing downloaded yet — press the download button on any 24bit track.";
            openRecording.IsEnabled = false;
            RefreshTrackState();
            UpdateTrackSelection();
            ResolveLocalTitles();
        }

        /// <summary>
        /// Fills in titles for downloads 24bit has never named. This runs beside the list rather
        /// than before it: the rows are already playable, and a title is not worth making the
        /// listener wait on a Cloudflare handshake. The rail refreshes once the answers land.
        /// </summary>
        private void ResolveLocalTitles()
        {
            var pending = bit24.LocalTracks()
                .Where(track => bit24.TitleFor(track.Id) == null && track.LocalPath != null)
                .Select(track => track.Id)
                .Where(id => !string.IsNullOrEmpty(id))
                .ToList();
            if (pending.Count == 0)
                return;

            var request = new CancellationTokenSource();
            titleRequest = request;
#pragma warning disable 4014
            Task.Run(async () =>
            {
                bool changed = false;
                try
                {
                    using (request)
                    {
                        foreach (string id in pending)
                        {
                            request.Token.ThrowIfCancellationRequested();
                            try
                            {
                                if (await bit24.ResolveTitleAsync(id, request.Token).ConfigureAwait(false))
                                    changed = true;
                            }
                            catch (Exception error)
                            {
                                // One refused id must not abandon the rest, and a title that
                                // cannot be had is not worth a dialog: the row keeps its stem.
                                Bit24Catalog.Log("title " + id + " unavailable: " + error.GetType().Name + " " + error.Message);
                            }
                        }
                    }
                }
                catch (OperationCanceledException) { return; }
                catch (Exception error) { Bit24Catalog.Log("title pass failed: " + error.Message); }

                if (!changed || closed || request.IsCancellationRequested)
                    return;
                Window.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (closed || titleRequest != request)
                        return;
                    if (activePlaylist != null && activePlaylist.IsLocal)
                        ShowLocal();
                }));
            });
        }

        private void ShowPlaylist(Playlist playlist)
        {
            Cancel(ref searchRequest);
            Cancel(ref tracksRequest);
            onHome = false;
            recordings.ItemsSource = null;
            activePlaylist = playlist;
            UpdatePageLayout(true);
            Find<TextBlock>("TrackHeading").Text = playlist.Name;
            var entries = new List<Track>();
            foreach (var saved in playlist.Tracks)
            {
                var track = saved == null ? null : saved.ToTrack();
                if (track != null)
                {
                    track.SavedFrom = saved;
                    entries.Add(track);
                }
            }
            tracks.ItemsSource = entries;
            tracks.SelectedIndex = entries.Count > 0 ? 0 : -1;
            trackStatus.Text = entries.Count > 0 ? TrackCountLabel() : "Add tracks from search or Home.";
            openRecording.IsEnabled = false;
            RefreshTrackState();
            UpdateTrackSelection();
        }

        private void CreatePlaylist(Track track)
        {
            var dialog = Dialog("New playlist");
            dialog.Body.Children.Add(new TextBlock { Text = "Playlist name", Margin = new Thickness(0, 0, 0, 6) });
            var name = new TextBox { MaxLength = 80, MinHeight = 30 };
            dialog.Body.Children.Add(name);
            dialog.Window.Loaded += (sender, args) => name.Focus();
            if (dialog.Confirm("Create") != true || string.IsNullOrWhiteSpace(name.Text))
                return;

            string label = name.Text.Trim();
            if (string.Equals(label, LocalName, StringComparison.OrdinalIgnoreCase))
            {
                ShowStatus(trackStatus, "Couldn't create the playlist",
                    new InvalidOperationException("“" + LocalName + "” is where your downloads live."));
                return;
            }
            ChangePlaylists(lists =>
            {
                if (lists.Any(list => string.Equals(list.Name, label, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("A playlist with that name already exists.");
                var listTracks = new List<SavedTrack>();
                if (track != null)
                    listTracks.Add(SavedTrack.FromTrack(track));
                lists.Add(new Playlist { Name = label, Tracks = listTracks });
            }, label);
        }

        private void SaveSelectedTrack()
        {
            AddTrackToPlaylist(tracks.SelectedItem as Track);
        }

        /// <summary>
        /// Adds one track to a playlist, asking which when there is a choice. Shared by the
        /// Add to playlist button and the result row's context menu.
        /// </summary>
        private void AddTrackToPlaylist(Track track)
        {
            if (track == null)
                return;
            if (playlists.Count == 0)
            {
                CreatePlaylist(track);
                return;
            }

            var dialog = Dialog("Add to playlist");
            dialog.Body.Children.Add(new TextBlock
            {
                Text = track.Title, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8),
                Foreground = (Brush)Window.FindResource("Text")
            });
            // Local is deliberately absent: it mirrors the music folder, so adding to it would
            // either do nothing or write a duplicate of a file that is already on disk.
            var options = new ComboBox { ItemsSource = playlists, DisplayMemberPath = "Name", MinHeight = 28 };
            options.SelectedItem = activePlaylist != null && !activePlaylist.IsLocal ? activePlaylist : playlists[0];
            dialog.Body.Children.Add(options);
            var create = new Button { Content = "New playlist", Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 4, 8, 4) };
            dialog.Body.Children.Add(create);
            bool createNew = false;
            create.Click += (sender, args) => { createNew = true; dialog.Window.DialogResult = false; };
            if (dialog.Confirm("Add track") == true)
            {
                var selected = (Playlist)options.SelectedItem;
                ChangePlaylists(lists => FindPlaylist(lists, selected.Name).Tracks.Add(SavedTrack.FromTrack(track)),
                    activePlaylist == null ? null : activePlaylist.Name);
                if (activePlaylist == null)
                    trackStatus.Text = "Added to " + selected.Name + ".";
                SetPlaybackStatus("Added to " + selected.Name);
            }
            else if (createNew)
                CreatePlaylist(track);
        }

        /// <summary>Adds to Liked songs; a no-op when it is already there.</summary>
        private void LikeTrack(Track track)
        {
            if (track == null)
                return;
            if (track.Liked)
            {
                SetPlaybackStatus("Already in Liked songs");
                return;
            }
            ToggleLike(track);
        }

        private void QueueTrack(Track track)
        {
            if (track == null || !track.IsPlayable)
                return;
            queue.Add(track);
            UpdateQueueButtons();
            RefreshTrackState();
            SetPlaybackStatus("Added “" + track.Title + "” to the queue");
        }

        /// <summary>
        /// Right-click actions for a search result. The row is selected on right-click first, so
        /// these handlers can simply read the current selection.
        /// </summary>
        private ContextMenu BuildResultMenu()
        {
            // The default menu is a light system popup, which looks pasted onto this dark shell.
            var menu = new ContextMenu
            {
                Background = (Brush)Window.FindResource("Raised"),
                Foreground = (Brush)Window.FindResource("Text"),
                BorderBrush = (Brush)Window.FindResource("Hover")
            };
            menu.Items.Add(MenuAction("Add to playlist", () => AddTrackToPlaylist(SelectedResultTrack())));
            menu.Items.Add(MenuAction("Add to Liked songs", () => LikeTrack(SelectedResultTrack())));
            menu.Items.Add(MenuAction("Add to queue", () => QueueTrack(SelectedResultTrack())));
            return menu;
        }

        private MenuItem MenuAction(string label, Action action)
        {
            var item = new MenuItem
            {
                Header = label,
                Foreground = (Brush)Window.FindResource("Text"),
                Padding = new Thickness(10, 5, 10, 5)
            };
            item.Click += (sender, args) => action();
            return item;
        }

        private Track SelectedResultTrack()
        {
            var recording = recordings.SelectedItem as Recording;
            if (recording == null || recording.MatchedTracks == null || recording.MatchedTracks.Count == 0)
                return null;
            return recording.MatchedTracks[0];
        }

        private void RemoveSelectedTrack()
        {
            var selected = tracks.SelectedItem as Track;
            if (selected == null || selected.SavedFrom == null || activePlaylist == null || activePlaylist.IsLocal)
                return;

            string name = activePlaylist.Name;
            var saved = selected.SavedFrom;
            ChangePlaylists(lists =>
            {
                var latest = FindPlaylist(lists, name);
                int index = latest.Tracks.FindIndex(item => item != null && item.TrackId == saved.TrackId &&
                    item.RecordingId == saved.RecordingId && item.FileName == saved.FileName && item.Source == saved.Source);
                if (index >= 0)
                    latest.Tracks.RemoveAt(index);
            }, name);
        }

        private static Playlist FindPlaylist(List<Playlist> lists, string name)
        {
            var playlist = lists.FirstOrDefault(list => list.Name == name);
            if (playlist == null)
                throw new InvalidOperationException("This playlist is no longer available.");
            return playlist;
        }

        private void ChangePlaylists(Action<List<Playlist>> change, string show)
        {
            try
            {
                playlists = LibraryStore.Update(change);
                changingPlaylist = true;
                var sidebar = Find<ListBox>("Playlists");
                var items = RailItems();
                sidebar.ItemsSource = items;
                sidebar.SelectedItem = items.FirstOrDefault(list => list.Name == show);
                changingPlaylist = false;
                if (sidebar.SelectedItem != null)
                {
                    var picked = (Playlist)sidebar.SelectedItem;
                    if (picked.IsLocal)
                        ShowLocal();
                    else
                        ShowPlaylist(picked);
                }
                RefreshTrackState();
            }
            catch (Exception error)
            {
                ShowStatus(trackStatus, "Couldn't save the playlist", error);
            }
        }

        private async Task ShowSettingsAsync()
        {
            var dialog = Dialog("Settings");
            string startingService = gdStudio.Upstream;

            dialog.Body.Children.Add(Heading("Search source", 0));
            dialog.Body.Children.Add(MutedText(
                "Where a search looks for music. GD Studio covers seven services in one call; 24bit stays as the lossless fallback."));

            // MusicDL is only offered when its package can really be imported. Without this the
            // option looked available and every search died inside the bridge with a traceback.
            bool musicDlReady = musicDl.IsAvailable;
            var choices = new List<KeyValuePair<CatalogSource, string>>
            {
                new KeyValuePair<CatalogSource, string>(CatalogSource.GdStudio, "GD Studio"),
                new KeyValuePair<CatalogSource, string>(CatalogSource.Bit24, "24bit"),
                new KeyValuePair<CatalogSource, string>(CatalogSource.All, "All sources"),
                new KeyValuePair<CatalogSource, string>(CatalogSource.MusicDL,
                    musicDlReady ? "MusicDL" : "MusicDL — needs the musicdl package"),
                new KeyValuePair<CatalogSource, string>(CatalogSource.Funkwhale, "Funkwhale"),
                new KeyValuePair<CatalogSource, string>(CatalogSource.InternetArchive, "Archive")
            };

            var picked = new Dictionary<CatalogSource, RadioButton>();
            foreach (var choice in choices)
            {
                var option = new RadioButton
                {
                    Content = choice.Value, GroupName = "Source", Margin = new Thickness(0, 0, 0, 6), MinHeight = 22,
                    IsChecked = choice.Key == selectedSource,
                    IsEnabled = choice.Key != CatalogSource.MusicDL || musicDlReady
                };
                AutomationProperties.SetName(option, choice.Value);
                picked[choice.Key] = option;
                dialog.Body.Children.Add(option);
            }

            dialog.Body.Children.Add(Heading("GD Studio service", 12));
            dialog.Body.Children.Add(MutedText("Which of the seven services to search, and where a stream is resolved from."));
            var pickedService = new Dictionary<string, RadioButton>();
            for (int i = 0; i < GdStudioCatalog.UpstreamIds.Length; i++)
            {
                string id = GdStudioCatalog.UpstreamIds[i];
                var option = new RadioButton
                {
                    Content = GdStudioCatalog.UpstreamLabels[i], GroupName = "Service",
                    Margin = new Thickness(0, 0, 0, 6), MinHeight = 22,
                    IsChecked = id == gdStudio.Upstream
                };
                AutomationProperties.SetName(option, GdStudioCatalog.UpstreamLabels[i]);
                pickedService[id] = option;
                dialog.Body.Children.Add(option);
            }

            dialog.Body.Children.Add(Heading("Quality", 12));
            dialog.Body.Children.Add(MutedText(
                "The bitrate to ask for. Lossless falls back to 320 and then 128 when a service has no master."));
            var qualityChoices = new[]
            {
                new KeyValuePair<int, string>(999, "Lossless"),
                new KeyValuePair<int, string>(320, "320 kbps"),
                new KeyValuePair<int, string>(128, "128 kbps")
            };
            var pickedQuality = new Dictionary<int, RadioButton>();
            foreach (var choice in qualityChoices)
            {
                var option = new RadioButton
                {
                    Content = choice.Value, GroupName = "Quality", Margin = new Thickness(0, 0, 0, 6), MinHeight = 22,
                    IsChecked = choice.Key == gdStudio.Quality
                };
                AutomationProperties.SetName(option, choice.Value);
                pickedQuality[choice.Key] = option;
                dialog.Body.Children.Add(option);
            }

            dialog.Body.Children.Add(Heading("Home chart", 12));
            dialog.Body.Children.Add(MutedText("Which chart the Home button shows."));
            var pickedChart = new Dictionary<string, RadioButton>();
            foreach (var entry in GdStudioCatalog.Charts)
            {
                var option = new RadioButton
                {
                    Content = entry[1], GroupName = "Chart", Margin = new Thickness(0, 0, 0, 6), MinHeight = 22,
                    IsChecked = entry[0] == homeChart
                };
                AutomationProperties.SetName(option, entry[1]);
                pickedChart[entry[0]] = option;
                dialog.Body.Children.Add(option);
            }

            if (dialog.Confirm("Save") != true)
                return;
            CatalogSource wanted = selectedSource;
            foreach (var pair in picked)
                if (pair.Value.IsChecked == true)
                    wanted = pair.Key;

            foreach (var pair in pickedService)
                if (pair.Value.IsChecked == true)
                    gdStudio.Upstream = pair.Key;

            foreach (var pair in pickedQuality)
                if (pair.Value.IsChecked == true)
                    gdStudio.Quality = pair.Key;

            foreach (var pair in pickedChart)
                if (pair.Value.IsChecked == true && pair.Key != homeChart)
                {
                    homeChart = pair.Key;
                    // The cached list belongs to the old chart, so drop it.
                    chartLoaded = default(DateTime);
                }

            // Applied after the dialog closes: switching source re-runs the current search, which
            // touches the lists behind the modal window. A service change has to re-run it even
            // when the source itself did not change, or the old rows would stay on screen.
            bool serviceChanged = gdStudio.Upstream != startingService;
            if (serviceChanged && wanted == selectedSource && !string.IsNullOrWhiteSpace(query.Text))
                await SearchAsync(query.Text, 1);
            else
                await SelectSourceAsync(wanted);
        }

        /// <summary>
        /// The tracks pane only earns its space when a result really has more than one track.
        /// A song plays straight from the results list, so the pane collapses for it and the
        /// list takes the whole width — no second step just to press Play.
        /// </summary>
        private void ShowTrackPanel(bool visible)
        {
            var panel = Window.FindName("TrackPanel") as FrameworkElement;
            var results = Window.FindName("ResultPanel") as FrameworkElement;
            if (panel != null)
                panel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (results != null)
                Grid.SetColumnSpan(results, visible ? 1 : 3);
        }

        private static TextBlock Heading(string text, double top)
        {            return new TextBlock
            {
                Text = text, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, top, 0, 6)
            };
        }

        private TextBlock MutedText(string text)
        {
            return new TextBlock
            {
                Text = text, TextWrapping = TextWrapping.Wrap, Foreground = MutedBrush(),
                Margin = new Thickness(0, 0, 0, 10)
            };
        }

        /// <summary>The muted text colour the theme uses, for dialog text that is not a heading.</summary>
        private Brush MutedBrush()
        {
            return (Brush)Window.FindResource("Muted");
        }

        private DialogWindow Dialog(string title)
        {
            var window = new Window
            {
                Owner = Window, Title = title, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, Width = 410, SizeToContent = SizeToContent.Height,
                // A dialog is a separate window, so it does not inherit the player's styles. Text
                // left at the default is black on this dark surface and effectively unreadable, so
                // the colours are stated here rather than inherited.
                Background = (Brush)Window.FindResource("Surface"),
                Foreground = (Brush)Window.FindResource("Text"),
                FontSize = 14
            };
            return new DialogWindow(window);
        }

        private sealed class DialogWindow
        {
            internal readonly Window Window;
            internal readonly StackPanel Body = new StackPanel { Margin = new Thickness(18) };

            internal DialogWindow(Window window)
            {
                Window = window;
                // The settings dialog now holds four groups, which is taller than a 900px window.
                // Scrolling keeps every group reachable instead of letting the buttons fall off
                // the bottom of the screen.
                Window.Content = new ScrollViewer
                {
                    Content = Body,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    MaxHeight = Math.Max(320, SystemParameters.WorkArea.Height - 180)
                };
            }

            internal bool? Confirm(string label)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 15, 0, 0) };
                row.Children.Add(new Button { Content = "Cancel", IsCancel = true, MinWidth = 70, MinHeight = 30, Margin = new Thickness(0, 0, 7, 0) });
                var confirm = new Button { Content = label, IsDefault = true, MinWidth = 82, MinHeight = 30 };
                confirm.Click += (sender, args) => Window.DialogResult = true;
                row.Children.Add(confirm);
                Body.Children.Add(row);
                return Window.ShowDialog();
            }
        }

        private Task PlaySelectionAsync(Track selected)
        {
            if (selected == null || !selected.IsPlayable)
                return Task.FromResult(0);

            var recording = recordings.SelectedItem as Recording;
            if (recording != null && recording.Kind == CatalogKind.Song && tracks.Items.Count == 1)
                queue = recordings.Items.OfType<Recording>().Where(item => item.Kind == CatalogKind.Song && item.MatchedTracks != null)
                    .SelectMany(item => item.MatchedTracks).Where(item => item.IsPlayable).ToList();
            else
                queue = tracks.Items.OfType<Track>().Where(item => item.IsPlayable).ToList();

            queueIndex = queue.IndexOf(selected);
            if (queueIndex < 0)
            {
                queue = new List<Track> { selected };
                queueIndex = 0;
            }
            RefreshTrackState();
            UpdateQueueButtons();
            return PlayAsync(selected);
        }

        /// <summary>
        /// Plays a single-track search result straight from the results list, so a song does not
        /// need to be opened into the tracks pane first. The queue is every playable single
        /// result on the page, which is what Next should walk through.
        /// </summary>
        private async Task PlayRecordingAsync(Recording recording)
        {
            if (recording == null || recording.MatchedTracks == null || recording.MatchedTracks.Count != 1)
                return;
            var track = recording.MatchedTracks[0];
            if (!track.IsPlayable)
                return;

            recordings.SelectedItem = recording;
            tracks.SelectedItem = track;

            queue = recordings.Items.OfType<Recording>()
                .Where(item => item.Kind == CatalogKind.Song && item.MatchedTracks != null && item.MatchedTracks.Count == 1)
                .SelectMany(item => item.MatchedTracks).Where(item => item.IsPlayable).ToList();
            queueIndex = queue.IndexOf(track);
            if (queueIndex < 0)
            {
                queue = new List<Track> { track };
                queueIndex = 0;
            }
            RefreshTrackState();
            UpdateQueueButtons();
            await PlayAsync(track);
        }

        /// <summary>
        /// Moves through the queue. Shuffle picks any other track rather than the next one, and
        /// repeat-all lets Next wrap past the end instead of stopping — both are what the buttons
        /// in the player bar promise, so the queue maths has to honour them.
        /// </summary>
        private async Task MoveQueueAsync(int delta)
        {
            if (closed || queue.Count == 0)
                return;

            int next;
            if (shuffle && queue.Count > 1 && delta > 0)
                next = NextShuffled();
            else
                next = queueIndex + delta;

            if (next >= queue.Count)
            {
                if (repeatMode != 1)
                    return;
                next = 0;
            }
            if (next < 0)
                return;

            queueIndex = next;
            UpdateQueueButtons();
            await PlayAsync(queue[next]);
        }

        private int NextShuffled()
        {
            int pick = queueIndex;
            for (int attempt = 0; attempt < 8 && pick == queueIndex; attempt++)
                pick = random.Next(queue.Count);
            return pick == queueIndex ? (queueIndex + 1) % queue.Count : pick;
        }

        private void UpdateQueueButtons()
        {
            Find<Button>("PreviousTrack").IsEnabled = queueIndex > 0;
            Find<Button>("NextTrack").IsEnabled = queueIndex >= 0 &&
                (queueIndex + 1 < queue.Count || repeatMode == 1 || (shuffle && queue.Count > 1));
            if (sideMode == "queue")
            {
                var view = Find<ListBox>("QueueView");
                view.ItemsSource = null;
                view.ItemsSource = queue;
                view.SelectedIndex = queueIndex;
            }
        }

        /// <summary>
        /// A track ran out. Repeat-one replays it; otherwise the queue advances, wrapping when
        /// repeat-all is on, and playback simply stops when repeat is off and the queue is done.
        /// </summary>
        private async void FinishTrack(string format)
        {
            wantsPlayback = false;
            SetTransport("Play");
            if (repeatMode == 2 && queueIndex >= 0 && queueIndex < queue.Count)
            {
                await PlayAsync(queue[queueIndex]);
                return;
            }
            SetPlaybackStatus("Finished · " + format);
            if (queueIndex + 1 < queue.Count || repeatMode == 1 || shuffle)
                await MoveQueueAsync(1);
        }

        private async Task<Track> FindFlacAsync(Track song, CancellationToken cancellation)
        {
            if (string.IsNullOrWhiteSpace(song.Artist))
                return null;

            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                var lookups = new List<Task<Track>>
                {
                    MatchFlacAsync(archive, song, timeout.Token),
                    MatchFlacAsync(funkwhale, song, timeout.Token)
                };
                while (lookups.Count != 0)
                {
                    var done = await Task.WhenAny(lookups);
                    lookups.Remove(done);
                    Track found = await done;
                    cancellation.ThrowIfCancellationRequested();
                    if (found != null)
                    {
                        timeout.Cancel();
                        return found;
                    }
                }
                return null;
            }
        }

        private async Task<Track> MatchFlacAsync(CatalogClient catalog, Track song, CancellationToken cancellation)
        {
            try
            {
                var archiveCatalog = catalog as ArchiveCatalog;
                if (archiveCatalog != null && ArchiveCatalog.SearchUri(song.Title, 1, false) == null)
                    return null;
                var page = archiveCatalog == null ? await funkwhale.SearchAsync(song.Title, 1, cancellation) :
                    await archiveCatalog.SearchAsync(song.Title, 1, null, cancellation);
                var artist = new SearchMatch(song.Artist);
                var title = new SearchMatch(song.Title);
                var matches = page.Recordings.Where(row => artist.Score(row.Artist) >= 2).Take(4);
                foreach (var recording in matches)
                {
                    var available = await catalog.TracksAsync(recording, cancellation);
                    var match = available.FirstOrDefault(candidate => candidate.Codec == LosslessFormat.Flac && candidate.Stream != null &&
                        title.Score(candidate.Title) == 3 && SimilarLength(song, candidate));
                    if (match != null)
                        return match;
                }
            }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) { }
            catch (FormatException) { }
            return null;
        }

        private static bool SimilarLength(Track song, Track matched)
        {
            TimeSpan expected, actual;
            return !TryLength(song.Length, out expected) || !TryLength(matched.Length, out actual) ||
                Math.Abs((expected - actual).TotalSeconds) <= Math.Max(6, expected.TotalSeconds * 0.04);
        }

        private static bool TryLength(string length, out TimeSpan time)
        {
            return TimeSpan.TryParseExact(length, new[] { @"m\:ss", @"mm\:ss", @"h\:mm\:ss" }, CultureInfo.InvariantCulture, out time);
        }

        private async Task<Track> RefreshSavedTrackAsync(Track selected, CancellationToken cancellation)
        {
            var recording = selected.Recording;
            var catalog = CatalogFor(recording.Source);
            IEnumerable<Track> choices;
            if (recording.Source == CatalogSource.MusicDL)
            {
                var page = await musicDl.SearchAsync(selected.Title, cancellation);
                choices = page.Recordings.SelectMany(group => group.MatchedTracks);
            }
            else
                choices = await catalog.TracksAsync(recording, cancellation);

            return choices.FirstOrDefault(track => track.IsPlayable &&
                ((!string.IsNullOrEmpty(selected.Id) && selected.Id == track.Id &&
                    (recording.Source != CatalogSource.MusicDL || selected.Artist == null ||
                    new SearchMatch(selected.Artist).Score(track.Artist) >= 2)) || (selected.FileName != null && selected.FileName == track.FileName)));
        }

        private async Task<string> ResolveVideoAsync(Track song, CancellationToken cancellation)
        {
            if (YouTubeCatalog.IsVideoId(song.VideoId))
                return song.VideoId;
            string video = null;
            try { video = await musicBrainz.LinkedVideoAsync(song, cancellation); }
            catch (HttpRequestException) { }
            if (video != null)
                song.VideoId = video;
            return video;
        }

        private async Task OpenVideoAsync(string id, CancellationTokenSource request)
        {
            currentVideo = id;
            videoReady = false;
            Find<FrameworkElement>("YouTubePanel").Visibility = Visibility.Visible;
            SetPlaybackStatus("Loading YouTube player…");
            if (videoPlayer == null)
            {
                videoPlayer = new YouTubePlayer(Find<Grid>("YouTubeHost"));
                videoPlayer.MessageReceived += HandleVideoMessage;
            }
            await videoPlayer.LoadAsync(id, volume.Value, () => playbackRequest == request && !closed);
            if (playbackRequest != request)
                return;

            transport.IsEnabled = true;
            SetTransport("Play");
            if (!videoReady)
                SetPlaybackStatus("YouTube · waiting for the player");
        }

        private void HandleVideoMessage(string message)
        {
            if (closed || currentVideo == null)
                return;
            if (message == "ready")
            {
                videoReady = true;
                if (Window.IsActive && Window.WindowState != WindowState.Minimized)
                    videoPlayer.Command("play()");
                SetPlaybackStatus("YouTube · press play if playback doesn't start");
            }
            else if (message == "state:1")
            {
                if (!Window.IsActive || Window.WindowState == WindowState.Minimized)
                {
                    videoPlayer.Command("pause()");
                    return;
                }
                wantsPlayback = true;
                SetTransport("Pause");
                SetPlaybackStatus("Playing · YouTube");
            }
            else if (message == "state:2")
            {
                wantsPlayback = false;
                SetTransport("Play");
                SetPlaybackStatus("Paused · YouTube");
            }
            else if (message == "state:0")
                FinishTrack("YouTube");
            else if (message == "blocked")
                SetPlaybackStatus("Click play in the YouTube video.");
            else if (message.StartsWith("error:", StringComparison.Ordinal))
            {
                SetTransport("Play");
                transport.IsEnabled = false;
                SetPlaybackStatus("YouTube couldn't play this video. Try Watch on YouTube.", "YouTube player " + message);
            }
            else if (!holdingSeek && message.StartsWith("position:", StringComparison.Ordinal))
            {
                var fields = message.Split(':');
                double position, durationSeconds;
                if (fields.Length == 3 && double.TryParse(fields[1], NumberStyles.Float, CultureInfo.InvariantCulture, out position) &&
                    double.TryParse(fields[2], NumberStyles.Float, CultureInfo.InvariantCulture, out durationSeconds) &&
                    position >= 0 && position < TimeSpan.FromDays(7).TotalSeconds && durationSeconds >= 0 &&
                    durationSeconds < TimeSpan.FromDays(7).TotalSeconds)
                    SetTimeline(TimeSpan.FromSeconds(position), TimeSpan.FromSeconds(durationSeconds), durationSeconds > 0);
            }
        }

        private void PauseHiddenVideo()
        {
            if (currentVideo != null && videoPlayer != null)
                videoPlayer.Command("pause()");
        }

        private void HideVideo()
        {
            if (currentVideo != null && videoPlayer != null)
                videoPlayer.Reset();
            currentVideo = null;
            videoReady = false;
            Find<FrameworkElement>("YouTubePanel").Visibility = Visibility.Collapsed;
        }
    }
}
