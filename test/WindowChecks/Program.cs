using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using IptvPlayer;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        if (Environment.GetEnvironmentVariable("EPG_RECORDING_FIXTURE") is { Length: > 0 } fixture)
            Task.Run(() => RecordingChecks.Run(fixture)).GetAwaiter().GetResult();
        Task.Run(SourceChecks.Run).GetAwaiter().GetResult();
        Task.Run(AppUpdateChecks.Run).GetAwaiter().GetResult();
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var window = new MainWindow();
        object Named(string name) => window.FindName(name) ?? throw new Exception("Missing control: " + name);
        T Field<T>(string name) => (T)(typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!);
        void Call(string name, params object?[] args) => typeof(MainWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, args);
        void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
        var channels = (ColumnDefinition)Named("ChannelsColumn");
        var guide = (ColumnDefinition)Named("GuideColumn");
        var gap = (ColumnDefinition)Named("GuideGapColumn");
        var controls = (Border)Named("ControlsPanel");
        var normalHost = (ContentControl)Named("WindowControlsHost");
        var fullscreenHost = (ContentControl)Named("FullscreenControlsHost");
        var root = (DockPanel)Named("RootDock");
            var clockSettings = Field<PlayerSettings>("settings");
            var clock = (Border)Named("VideoClock");
            foreach (var (corner, horizontal, vertical) in new[]
            {
                (VideoClockCorner.TopRight, HorizontalAlignment.Right, VerticalAlignment.Top),
                (VideoClockCorner.TopLeft, HorizontalAlignment.Left, VerticalAlignment.Top),
                (VideoClockCorner.BottomRight, HorizontalAlignment.Right, VerticalAlignment.Bottom),
                (VideoClockCorner.BottomLeft, HorizontalAlignment.Left, VerticalAlignment.Bottom)
            })
            {
                clockSettings.ClockCorner = corner;
                clockSettings.ShowVideoClock = true;
                Call("ApplyVideoClockSettings");
                Check(clock.Visibility == Visibility.Visible && clock.HorizontalAlignment == horizontal &&
                    clock.VerticalAlignment == vertical, "Clock appears in its selected corner");
            }
            clockSettings.ShowVideoClock = false;
            Call("ApplyVideoClockSettings");
            Check(clock.Visibility == Visibility.Collapsed, "Clock can be disabled");
        try
        {
            Check(((Button)Named("RecordButton")).Content.ToString() == "● Запись" && ((TextBlock)Named("RecordingInfo")).Visibility == Visibility.Collapsed,
                "Recording control uses the existing player panel without an idle status row");
            Call("Record_Click", null, new RoutedEventArgs());
            Check(Field<StreamRecording?>("streamRecording") is null, "Recording requires an active live channel");
            Call("UpdateNow");
            Check(((StackPanel)Named("ArchiveSeekControls")).Visibility == Visibility.Collapsed, "Seek buttons hidden in live mode");
            typeof(MainWindow).GetField("archiveProgramme", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window,
                new Programme(DateTimeOffset.UtcNow.AddHours(-2), DateTimeOffset.UtcNow.AddHours(-1), "Archive"));
            Call("UpdateNow");
            Check(((StackPanel)Named("ArchiveSeekControls")).Visibility == Visibility.Visible, "Seek buttons visible for archive playback");
            typeof(MainWindow).GetField("archiveProgramme", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, null);
            Call("UpdateNow");
            Check(((StackPanel)Named("ArchiveSeekControls")).Visibility == Visibility.Collapsed, "Return to live hides archive seeking");
            var sources = (Button)Named("SourcesButton");
            Call("Sources_Click", sources, new RoutedEventArgs());
            Check(sources.ContextMenu.IsOpen && sources.ContextMenu.Items.Count == 7 &&
                ReferenceEquals(Named("SettingsBackupMenu"), sources.ContextMenu.Items[3]) &&
                ReferenceEquals(Named("PlaybackTimersMenu"), sources.ContextMenu.Items[4]) &&
                ReferenceEquals(Named("RecentViews"), sources.ContextMenu.Items[5]) &&
                ReferenceEquals(Named("AboutPlayer"), sources.ContextMenu.Items[6]), "Settings menu includes backup and playback actions");
            Check(((Button)Named("AppUpdateLink")).Visibility == Visibility.Collapsed && Named("OpenPlayerSettings") is MenuItem,
                "Player settings are accessible and the update link is hidden until a new release is found");
            var playlistMenu = (MenuItem)Named("PlaylistMenu");
            var epgMenu = (MenuItem)Named("OpenEpg");
            Check(ReferenceEquals(playlistMenu, sources.ContextMenu.Items[0]) &&
                ReferenceEquals(epgMenu, sources.ContextMenu.Items[1]) &&
                ReferenceEquals(Named("OpenPlayerSettings"), sources.ContextMenu.Items[2]), "Settings are grouped by purpose");
            Check(playlistMenu.Items.Cast<object>().SequenceEqual(new[]
                { Named("OpenPlaylist"), Named("RefreshPlaylist"), Named("RefreshAllPlaylists"), Named("AutoRefreshPlaylists") }) &&
                epgMenu.Items.Count == 4 && ReferenceEquals(Named("AddEpgSource"), epgMenu.Items[0]) &&
                ReferenceEquals(Named("PlaylistEpgSources"), epgMenu.Items[1]) && ReferenceEquals(Named("RefreshEpg"), epgMenu.Items[2]) &&
                ReferenceEquals(Named("EpgDiagnostics"), epgMenu.Items[3]),
                "Playlist and programme guide actions are in their own submenus");
            Check(Named("TracksButton") is Button, "Playback controls offer audio and subtitle tracks");
            var findTrack = typeof(MainWindow).GetMethod("FindTrack", BindingFlags.Static | BindingFlags.NonPublic)!;
            static LibVLCSharp.Shared.Structures.TrackDescription Track(int id, string name) =>
                (LibVLCSharp.Shared.Structures.TrackDescription)Activator.CreateInstance(
                    typeof(LibVLCSharp.Shared.Structures.TrackDescription),
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, [id, name], null)!;
            var tracks = new[] { Track(10, "Russian"), Track(11, "English") };
            Check(Equals(findTrack.Invoke(null, [tracks, new TrackPreference(10, "English")]), 11) &&
                findTrack.Invoke(null, [tracks, new TrackPreference(10, "French")]) is null &&
                Equals(findTrack.Invoke(null, [tracks, new TrackPreference(-1, "")]), -1),
                "Track restoration tolerates changed IDs and does not select a different language");
            sources.ContextMenu.IsOpen = false;
            typeof(MainWindow).GetField("updatingEpg", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
            Call("RefreshEpg_Click", null, new RoutedEventArgs());
            Check(((MenuItem)Named("OpenPlaylist")).IsEnabled && ((MenuItem)Named("OpenEpg")).IsEnabled &&
                ((MenuItem)Named("RefreshEpg")).IsEnabled, "An ongoing update leaves source actions accessible");
            Check(((TextBlock)Named("Status")).Text == "Обновление EPG уже выполняется.", "Repeated refresh explains the ongoing update");
            typeof(MainWindow).GetField("updatingEpg", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, false);
            var settings = Field<PlayerSettings>("settings");
            PlaylistChecks.Run(window);
            var protectedChannel = new Channel { Name = "Locked", Group = "Adults", Stream = new Uri("https://example.invalid/locked") };
            settings.ParentalControl = new ParentalControlSettings { Enabled = true, Groups = ["Adults"] };
            var playProtected = typeof(MainWindow).GetMethod("PlayChannel", BindingFlags.NonPublic | BindingFlags.Instance)!;
            Check(Equals(playProtected.Invoke(window, [protectedChannel, null, 0d, false, false, false, null]), false) &&
                Field<Channel?>("playingChannel") is null, "Automatic playback does not bypass parental controls");
            settings.ParentalControl = new ParentalControlSettings();
            settings.ChannelName = "Last played";
            settings.ChannelGroup = "Saved group";
            var list = (ListBox)Named("Channels");
            list.ItemsSource = new[] { new Channel { Name = "Only highlighted", Group = "Other group", Stream = new Uri("https://example.invalid/test") } };
            list.SelectedIndex = 0;
            Check(!((Button)Named("ArchiveToggle")).IsEnabled, "Archive disabled for live-only channel");
            list.ItemsSource = new[] { new Channel { Name = "Archive channel", ArchiveDays = 7, Stream = new Uri("https://example.invalid/test") } };
            list.SelectedIndex = 0;
            Check(((Button)Named("ArchiveToggle")).IsEnabled, "Archive enabled for supported channel");
            var guideActions = (WrapPanel)Named("GuideActions");
            guideActions.Measure(new Size(318, 100));
            guideActions.Arrange(new Rect(0, 0, 318, guideActions.DesiredSize.Height));
            var archivePosition = ((Button)Named("ArchiveToggle")).TranslatePoint(new Point(0, 0), guideActions);
            var timerPosition = ((Button)Named("ProgrammeTimerButton")).TranslatePoint(new Point(0, 0), guideActions);
            Check(archivePosition.Y == timerPosition.Y && timerPosition.X > archivePosition.X,
                "Archive and programme timer fit on one line at the guide panel width");
            Call("ArchiveToggle_Click", null, new RoutedEventArgs());
            Check(((ComboBox)Named("ArchiveDate")).Visibility == Visibility.Visible && ((ComboBox)Named("ArchiveDate")).Items.Count == 8, "Archive days fit existing guide");
            Call("ArchiveToggle_Click", null, new RoutedEventArgs());
            Check(((ComboBox)Named("ArchiveDate")).Visibility == Visibility.Collapsed, "Programme view restored");
            Call("ArchiveToggle_Click", null, new RoutedEventArgs());
            Call("Live_Click", null, new RoutedEventArgs());
            Check(!Field<bool>("archiveMode") && ((ComboBox)Named("ArchiveDate")).Visibility == Visibility.Collapsed && ((Button)Named("ReplayButton")).Visibility == Visibility.Collapsed,
                "Return to live also leaves the archive guide and date filter");
            Check(settings.ChannelName == "Last played" && settings.ChannelGroup == "Saved group", "Highlighting a channel preserves the last played channel");
            Check(guide.Width.Value == 350, "Guide starts open");
            Call("ToggleGuide_Click", null, new RoutedEventArgs());
            Check(guide.Width.Value == 0 && gap.Width.Value == 0, "Guide collapses including gap");
            Call("ToggleGuide_Click", null, new RoutedEventArgs());
            Check(guide.Width.Value == 350 && gap.Width.Value == 12, "Guide reopens");
            Call("ToggleChannels_Click", null, new RoutedEventArgs());
            var mediaPlayer = Field<object?>("player");
            Check(mediaPlayer is not null, "Native media player initialized");

            foreach (var guideInitiallyOpen in new[] { true, false })
            {
                if (!guideInitiallyOpen) Call("ToggleGuide_Click", null, new RoutedEventArgs());
                if (!guideInitiallyOpen) window.WindowState = WindowState.Maximized;
                var stateBefore = window.WindowState;
                var channelsBefore = channels.Width;
                var guideBefore = guide.Width;
                Call("ToggleFullscreen");
                Check(Field<bool>("fullscreen") && window.WindowStyle == WindowStyle.None, "Borderless fullscreen");
                Check(root.Margin == new Thickness(0) && ((Grid)Named("TopBar")).Visibility == Visibility.Collapsed && ((TextBlock)Named("Status")).Visibility == Visibility.Collapsed, "No window chrome in fullscreen");
                Check(channels.Width.Value == 0 && guide.Width.Value == 0 && gap.Width.Value == 0, "Sidebars do not reserve video space");
                root.Measure(new Size(1280, 720));
                root.Arrange(new Rect(0, 0, 1280, 720));
                root.UpdateLayout();
                var video = (FrameworkElement)Named("Video");
                var origin = video.TranslatePoint(new Point(0, 0), root);
                Check(Math.Abs(video.ActualWidth - 1280) < 1 && Math.Abs(video.ActualHeight - 720) < 1 && origin.X == 0 && origin.Y == 0, "Video fills the entire fullscreen viewport");
                Check(normalHost.Content is null && ReferenceEquals(fullscreenHost.Content, controls), "Same playback controls move over video");
                Check(ReferenceEquals(mediaPlayer, Field<object?>("player")), "Fullscreen keeps same media player");

                Call("ControlsIdle_Tick", null, EventArgs.Empty);
                Check(fullscreenHost.Visibility == Visibility.Collapsed && ((Grid)Named("VideoOverlay")).Cursor == Cursors.None, "Idle hides controls and cursor");
                Call("ShowFullscreenControls");
                Check(fullscreenHost.Visibility == Visibility.Visible, "Controls can reappear after hiding");
                Call("ToggleFullscreen");
                Check(!Field<bool>("fullscreen") && root.Margin == new Thickness(18) && window.WindowState == stateBefore, "Exit restores previous window state");
                Check(channels.Width == channelsBefore && guide.Width == guideBefore, "Exit restores panel visibility");
                Check(ReferenceEquals(normalHost.Content, controls) && fullscreenHost.Content is null, "Controls restored without duplication");
                Check(!Field<System.Windows.Threading.DispatcherTimer>("controlsIdle").IsEnabled, "Exit stops idle timer");
            }
            Console.WriteLine("Проверки сворачивания EPG, полного экрана, скрытия и восстановления панели: OK");

            var setLanguage = typeof(MainWindow).Assembly.GetType("IptvPlayer.Ui")!.GetMethod("SetLanguage", [typeof(string)])!;
            setLanguage.Invoke(null, ["en"]);
            try
            {
                var english = new MainWindow();
                try
                {
                    Check(((MenuItem)english.FindName("OpenEpg")).Header.ToString() == "Programme guide" &&
                        ((MenuItem)english.FindName("AddEpgSource")).Header.ToString() == "Add EPG source…" &&
                        ((Button)english.FindName("RecordButton")).Content.ToString() == "● Record",
                        "English is applied to XAML menus and playback controls");
                    typeof(MainWindow).GetMethod("UpdateGuide", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(english, null);
                    Check(((TextBlock)english.FindName("GuideTitle")).Text == "Select a channel", "English is applied to guide updates");
                }
                finally { english.Close(); }
            }
            finally { setLanguage.Invoke(null, ["ru"]); }
        }
        finally { window.Close(); application.Shutdown(); }
    }
}
