using System.IO;
using System.Reflection;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using IptvPlayer;

internal static class PlaylistChecks
{
    public static void Run(MainWindow window)
    {
        var type = typeof(MainWindow);
        var settings = (PlayerSettings)type.GetField("settings", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
        var restoring = type.GetField("restoring", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var method = type.GetMethod("ChangePlaylist", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var playing = type.GetField("playingChannel", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var archive = type.GetField("archiveProgramme", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var files = new[] { Path.Combine(AppPaths.ResourcesDirectory, Guid.NewGuid() + ".m3u"), Path.Combine(AppPaths.ResourcesDirectory, Guid.NewGuid() + ".m3u") };
        var epgUrl = $"https://example.invalid/{Guid.NewGuid()}.xml.gz";
        var epgCache = RemoteSource.CachePath(epgUrl, ".xml.gz");
        void Check(bool value) { if (!value) throw new Exception("Playlist isolation or management failed"); }
        bool Change(SavedPlaylist? previous, SavedPlaylist? replacement)
        {
            bool result = false;
            Exception? error = null;
            var frame = new DispatcherFrame();
            window.Dispatcher.BeginInvoke(async () =>
            {
                try
                {
                    result = await (Task<bool>)method.Invoke(window, [previous, replacement])!;
                    if (replacement?.CheckingEpg == true)
                    {
                        var checkedEpg = new TaskCompletionSource();
                        void OnStatusChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
                        {
                            if (!replacement.CheckingEpg) checkedEpg.TrySetResult();
                        }
                        replacement.PropertyChanged += OnStatusChanged;
                        try { await checkedEpg.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
                        finally { replacement.PropertyChanged -= OnStatusChanged; }
                    }
                }
                catch (Exception e) { error = e; }
                finally { frame.Continue = false; }
            });
            Dispatcher.PushFrame(frame);
            if (error is not null) throw error;
            return result;
        }
        try
        {
            restoring.SetValue(window, true); // Keep the user's settings untouched.
            var addTimer = type.GetMethod("AddProgrammeTimer", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var finishTimer = type.GetMethod("FinishProgrammeTimer", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var start = DateTimeOffset.UtcNow.AddMinutes(5);
            var target = new RecentView("playlist", "stream", "Channel", "", "", start, start.AddHours(1), "Show");
            var switchTimer = new ProgrammeTimer(Guid.NewGuid(), target, null);
            var recordTimer = new ProgrammeTimer(Guid.NewGuid(), target, "unused.ts");
            Check((bool)addTimer.Invoke(window, [switchTimer])! && (bool)addTimer.Invoke(window, [recordTimer])!);
            Check(!(bool)addTimer.Invoke(window, [switchTimer with { Id = Guid.NewGuid() }])!);
            finishTimer.Invoke(window, [switchTimer, ""]);
            finishTimer.Invoke(window, [recordTimer, ""]);
            Check(settings.ProgrammeTimers.Count == 0);
            File.WriteAllText(files[0], "#EXTM3U\n#EXTINF:-1,List\nhttps://example.invalid/0\n");
            File.WriteAllText(files[1], $"#EXTM3U url-tvg=\"{epgUrl}\"\n#EXTINF:-1 tvg-id=\"provider\",List\nhttps://example.invalid/1\n");
            var now = DateTime.UtcNow;
            using (var output = File.Create(epgCache))
            using (var gzip = new System.IO.Compression.GZipStream(output, System.IO.Compression.CompressionMode.Compress))
            using (var writer = new StreamWriter(gzip))
                writer.Write($"<tv><programme channel='provider' start='{now:yyyyMMddHHmmss} +0000' stop='{now.AddHours(1):yyyyMMddHHmmss} +0000'><title>Provider show</title></programme></tv>");
            var first = new SavedPlaylist { Name = "First", Source = files[0] };
            var second = new SavedPlaylist { Name = "Second", Source = files[1],
                BackupEpgSource = epgUrl, BackupEpgSources = [epgUrl] };
            var channels = (ListBox)window.FindName("Channels");
            Check(Change(null, first));
            Check(first.EpgStatus == PlaylistEpgStatus.Missing);
            Check(channels.Items.Count == 1 && ((Channel)channels.Items[0]).Stream.AbsolutePath == "/0");
            Check(Change(null, second));
            Check(second.EpgStatus == PlaylistEpgStatus.Cached && !second.CheckingEpg);
            Check(second.ProviderEpgUrl == epgUrl && first.ProviderEpgUrl is null);
            var guide = (Epg)type.GetField("epg", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
            Check(guide.Match((Channel)channels.Items[0]) == "playlist:provider");
            Check(settings.Playlists.Count == 2 && channels.Items.Count == 1 && ((Channel)channels.Items[0]).Stream.AbsolutePath == "/1");
            var playingChannel = (Channel)channels.Items[0];
            playing.SetValue(window, playingChannel);
            var search = (TextBox)window.FindName("Search");
            search.Text = "List";
            Check(channels.Items.Cast<Channel>().Select(c => c.PlaylistName).SequenceEqual(new[] { "First", "Second" }));
            channels.SelectedItem = channels.Items[0];
            Check(settings.ActivePlaylistId == first.Id && channels.Items.Count == 2 && search.Text == "List");
            Check(ReferenceEquals(playing.GetValue(window), playingChannel));
            channels.SelectedItem = playingChannel;
            Check(settings.ActivePlaylistId == second.Id && channels.Items.Count == 2);
            File.WriteAllText(files[1], $"#EXTM3U url-tvg=\"{epgUrl}\"\n#EXTINF:-1 tvg-id=\"provider\",List refreshed\nhttps://example.invalid/new\n");
            var refresh = type.GetMethod("RefreshPlaylists", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var refreshFrame = new DispatcherFrame();
            window.Dispatcher.BeginInvoke(async () =>
            {
                try { await (Task)refresh.Invoke(window, [true])!; }
                finally { refreshFrame.Continue = false; }
            });
            Dispatcher.PushFrame(refreshFrame);
            Check(channels.Items.Cast<Channel>().Select(c => c.Stream.AbsolutePath).SequenceEqual(new[] { "/0", "/new" }));
            Check(ReferenceEquals(playing.GetValue(window), playingChannel) && search.Text == "List");
            Check(((TextBlock)window.FindName("Status")).Text.Contains("First: 1 каналов · добавлено 0, удалено 0.") &&
                ((TextBlock)window.FindName("Status")).Text.Contains("Second: 1 каналов · добавлено 1, удалено 1."));
            search.Clear();
            var edited = new SavedPlaylist { Id = second.Id, Name = "Renamed", Source = files[0] };
            Check(Change(second, edited));
            Check(settings.Playlists.Count == 2 && channels.Items.Count == 1 && ((Channel)channels.Items[0]).Stream.AbsolutePath == "/0");
            Check(ReferenceEquals(playing.GetValue(window), playingChannel) &&
                ((TextBlock)window.FindName("NowTitle")).Text == "Provider show");
            var recording = new Programme(DateTimeOffset.UtcNow.AddHours(-2), DateTimeOffset.UtcNow.AddHours(-1), "Archive playback");
            archive.SetValue(window, recording);
            Check(Change(edited, null) && settings.ActivePlaylistId == first.Id);
            Check(ReferenceEquals(playing.GetValue(window), playingChannel) && ReferenceEquals(archive.GetValue(window), recording) &&
                ((TextBlock)window.FindName("NowTitle")).Text == recording.Title);
            Check(Change(first, null) && channels.Items.Count == 0 && settings.PlaylistPath is null);
            Check(files.All(File.Exists));
            var settingsPath = files[0] + ".json";
            try
            {
                new PlayerSettings { PlaylistPath = files[0] }.Save(settingsPath);
                var migrated = PlayerSettings.Read(settingsPath);
                Check(migrated.Playlists.Count == 1 && migrated.Playlists[0].Source == files[0]);
                migrated.Playlists.Add(second);
                migrated.ActivePlaylistId = second.Id;
                migrated.Save(settingsPath);
                var restored = PlayerSettings.Read(settingsPath);
                Check(restored.Playlists.Count == 2 && restored.ActivePlaylistId == second.Id && restored.PlaylistPath == second.Source);
                Check(restored.Playlists[1].EpgStatus == PlaylistEpgStatus.Cached);
                Check(restored.Playlists[1].BackupEpgSource == epgUrl && restored.Playlists[1].BackupEpgSources.Single() == epgUrl &&
                    restored.Playlists[0].BackupEpgSource is null);
                Check(restored.Playlists[1].ProviderEpgUrl == epgUrl);
                var links = PlaylistManager.Create(window, [second], (_, _) => Task.FromResult(true));
                var addressFields = ((Panel)links.Content).Children.OfType<TextBox>().Where(box => box.IsReadOnly).ToArray();
                foreach (var field in addressFields) field.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
                Check(addressFields.Length == 2 && addressFields.All(box => box.Text == epgUrl));
                links.Close();
                var createSources = type.GetMethod("CreatePlaylistEpgSourcesDialog", BindingFlags.NonPublic | BindingFlags.Instance)!;
                settings.Playlists.Add(first);
                settings.Playlists.Add(second);
                var editorOwner = new Window { ShowInTaskbar = false, Resources = window.Resources };
                _ = new System.Windows.Interop.WindowInteropHelper(editorOwner).EnsureHandle();
                var editor = (Window)createSources.Invoke(window, [editorOwner, first])!;
                var editorFields = ((Panel)editor.Content).Children;
                var providerField = editorFields.OfType<TextBox>().Single(box => box.IsReadOnly);
                var backupField = editorFields.OfType<TextBox>().Single(box => !box.IsReadOnly);
                var presets = editorFields.OfType<ListBox>().Single();
                Check(providerField.Text == "В плейлисте нет ссылки на EPG" && presets.Items.Contains(EpgUpdater.DefaultUrl));
                presets.SelectedItem = EpgUpdater.DefaultUrl;
                Check(backupField.Text == EpgUpdater.DefaultUrl);
                var destinations = editorFields.OfType<ComboBox>().Single();
                destinations.SelectedItem = destinations.Items.OfType<ComboBoxItem>().Single(item => ReferenceEquals(item.Tag, second));
                Check(providerField.Text == epgUrl && backupField.Text == epgUrl);
                editor.Close();
                var createAdd = type.GetMethod("CreateAddEpgSourceDialog", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var addEpg = (Window)createAdd.Invoke(window, [editorOwner])!;
                var addPanel = (Panel)addEpg.Content;
                var addTargets = addPanel.Children.OfType<ComboBox>().Single();
                Check(((ComboBoxItem)addTargets.SelectedItem).Tag is null);
                var addAddress = addPanel.Children.OfType<TextBox>().Single();
                addAddress.Text = epgUrl;
                addTargets.SelectedItem = addTargets.Items.OfType<ComboBoxItem>().Single(item => ReferenceEquals(item.Tag, first));
                Check(addAddress.Text == epgUrl);
                var fileMode = addPanel.Children.OfType<Panel>().SelectMany(panel => panel.Children.OfType<RadioButton>())
                    .Single(button => Equals(button.Content, "С диска"));
                fileMode.IsChecked = true;
                addAddress.Text = epgCache;
                var connect = addPanel.Children.OfType<Button>().Single(button => Equals(button.Content, "Добавить"));
                connect.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(first.BackupEpgSource == epgCache && settings.EpgPath != epgCache);
                var createTimers = type.GetMethod("CreatePlaybackTimersWindow", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var timers = (Window)createTimers.Invoke(window, [editorOwner])!;
                var timersPanel = (StackPanel)timers.Content;
                var sleepPanel = (StackPanel)((Border)timersPanel.Children[1]).Child;
                var timerActions = (StackPanel)sleepPanel.Children[2];
                var sleepButtons = timerActions.Children.OfType<Button>().ToArray();
                Check(sleepButtons[1].Visibility == Visibility.Collapsed);
                sleepButtons[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(sleepButtons[1].Visibility == Visibility.Visible);
                var createWarning = type.GetMethod("CreateSleepWarning", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var updateCountdown = type.GetMethod("UpdateSleepCountdown", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var warning = (Window)createWarning.Invoke(window, [editorOwner])!;
                var warningPanel = (Panel)warning.Content;
                var countdown = warningPanel.Children.OfType<TextBlock>().Last();
                var warningActions = warningPanel.Children.OfType<Panel>().Single().Children.OfType<Button>().ToArray();
                updateCountdown.Invoke(window, [TimeSpan.FromMilliseconds(59_400)]);
                Check(countdown.Text == "01:00");
                warningActions[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                updateCountdown.Invoke(window, [TimeSpan.FromSeconds(27)]);
                Check(countdown.Text == "00:27" && !warningActions[0].IsEnabled && sleepButtons[1].Visibility == Visibility.Visible);
                warningActions[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(sleepButtons[1].Visibility == Visibility.Collapsed);
                sleepButtons[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (Environment.GetEnvironmentVariable("CATLU_TIMER_QA_IMAGE") is { Length: > 0 } timerImage)
                {
                    timersPanel.Background = window.Background;
                    timersPanel.Measure(new Size(470, 800));
                    var height = (int)Math.Ceiling(timersPanel.DesiredSize.Height);
                    timersPanel.Arrange(new Rect(0, 0, 470, height));
                    timersPanel.UpdateLayout();
                    var image = new RenderTargetBitmap(470, height, 96, 96, PixelFormats.Pbgra32);
                    image.Render(timersPanel);
                    var png = new PngBitmapEncoder();
                    png.Frames.Add(BitmapFrame.Create(image));
                    using var output = File.Create(timerImage);
                    png.Save(output);
                }
                sleepButtons[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(sleepButtons[1].Visibility == Visibility.Collapsed);
                timers.Close();
                var createRestart = type.GetMethod("CreateLanguageRestartDialog", BindingFlags.NonPublic | BindingFlags.Instance)!;
                foreach (var restart in new[] { true, false })
                {
                    var prompt = (Window)createRestart.Invoke(window, [editorOwner])!;
                    var promptButtons = ((Panel)prompt.Content).Children.OfType<Panel>().Single().Children.OfType<Button>().ToArray();
                    Check(Equals(promptButtons[0].Content, "Перезапустить") && Equals(promptButtons[1].Content, "Отмена"));
                    prompt.Loaded += (_, _) => promptButtons[restart ? 0 : 1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(prompt.ShowDialog() == restart);
                }
                editorOwner.Close();
                settings.Playlists.Clear();
                restored.Playlists.Clear(); restored.ActivePlaylistId = null; restored.PlaylistPath = null;
                restored.Save(settingsPath);
                Check(PlayerSettings.Read(settingsPath).Playlists.Count == 0);
            }
            finally { if (File.Exists(settingsPath)) File.Delete(settingsPath); }
            if (Environment.GetEnvironmentVariable("CATLU_QA_IMAGE") is { Length: > 0 } imagePath)
            {
                var dialog = PlaylistManager.Create(window, [first, second], (_, _) => Task.FromResult(true));
                var content = (FrameworkElement)dialog.Content;
                ((Panel)content).Background = window.Background;
                content.Measure(new Size(600, 900)); content.Arrange(new Rect(0, 0, 600, content.DesiredSize.Height)); content.UpdateLayout();
                var bitmap = new RenderTargetBitmap(600, (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(content);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var output = File.Create(imagePath); encoder.Save(output);
                dialog.Close();
            }
        }
        finally
        {
            restoring.SetValue(window, false);
            playing.SetValue(window, null);
            archive.SetValue(window, null);
            type.GetField("detachedPlaybackSchedule", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(window, null);
            foreach (var path in files) if (File.Exists(path)) File.Delete(path);
            if (File.Exists(epgCache)) File.Delete(epgCache);
        }
    }
}
