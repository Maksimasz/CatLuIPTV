using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;
using System.Windows.Media;
using System.Windows.Media.Animation;
using LibVLCSharp.Shared;
using Microsoft.Win32;

namespace IptvPlayer;

public partial class MainWindow : Window
{
    private static readonly string SettingsPath = AppPaths.SettingsPath;
    private PlayerSettings settings = new();
    private bool restoring;
    private int playlistLoadVersion;
    private int epgLoadVersion;
    private bool epgChosenDuringRestore;
    private bool rebuildingPlaylists;
    private readonly AppUpdater appUpdater = new();
    private AppRelease? availableAppRelease;
    private DateTimeOffset lastAppUpdateCheck = DateTimeOffset.MinValue;
    private bool checkingAppUpdate;
    private bool installingAppUpdate;
    private bool refreshingPlaylists;
    private DateTimeOffset nextPlaylistRefresh = DateTimeOffset.UtcNow.AddHours(6);
    private Button? checkUpdateButton;
    private Button? installUpdateButton;
    private TextBlock? updateFeedback;
    private string updateMessage = "";
    private bool closed;
    private bool rebuildingFilters;
    private sealed record GroupChoice(string? Value, string Label);
    private readonly CancellationTokenSource lifetime = new();
    private LibVLC? vlc;
    private MediaPlayer? player;
    private List<Channel> channels = [];
    private readonly Dictionary<SavedPlaylist, Task<PlaylistData?>> searchPlaylists = [];
    private Epg? epg;
    private Epg? playlistEpg;
    private Epg? playlistBackupEpg;
    private CancellationTokenSource? playlistBackupUpdate;
    private string? loadedPlaylistBackupSource;
    private string? playlistEpgUrl;
    private CancellationTokenSource? playlistEpgUpdate;
    private Epg? defaultEpg;
    private Epg? israelEpg;
    private Epg? regionalEpg;
    private Epg? bcuEpg;
    private Epg? iptvxEpg;
    private Epg? tvteamEpg;
    private bool primaryEpgLoaded;
    private bool updatingEpg;
    private CancellationTokenSource? epgUpdateCancellation;
    private Channel? playingChannel;
    private string? playingPlaylistId;
    private IReadOnlyList<Programme>? detachedPlaybackSchedule;
    private StreamRecording? streamRecording;
    private Channel? manualRecordingChannel;
    private string recordingChannelName = "";
    private long lastRecordingBytes;
    private DateTimeOffset recordingLastGrowth;
    private readonly System.Windows.Threading.DispatcherTimer recordingTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool archiveMode;
    private Programme? archiveProgramme;
    private double archiveOffsetSeconds;
    private DateTimeOffset nextBookmarkSave;
    private bool archiveProgressActive;
    private bool liveReconnectEnabled;
    private bool playbackPaused;
    private int reconnectAttempts;
    private int livePlaybackVersion;
    private bool usedAutomaticAlternative;
    private readonly HashSet<Uri> triedLiveStreams = [];
    private long lastLiveTime = -1;
    private long lastLiveOutput = -1;
    private long lastLiveProgress;
    private long liveStableSince;
    private readonly System.Windows.Threading.DispatcherTimer liveTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly System.Windows.Threading.DispatcherTimer archiveProgressTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private Channel? archiveGuideChannel;
    private sealed record ArchiveDay(DateTime Date, string Label);
    private bool fullscreen;
    private WindowState previousWindowState;
    private GridLength previousChannelsWidth;
    private GridLength previousGuideWidth;
    private Point lastVideoPointer;
    private readonly System.Windows.Threading.DispatcherTimer controlsIdle = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly System.Windows.Threading.DispatcherTimer timer = new() { Interval = TimeSpan.FromMinutes(1) };

    public MainWindow()
    {
        InitializeComponent();
        // VideoView рисует содержимое поверх видео в отдельном окне; передаём ему стили.
        VideoOverlay.Resources.MergedDictionaries.Add(Resources);
        controlsIdle.Tick += ControlsIdle_Tick;
        archiveProgressTimer.Tick += (_, _) =>
        {
            UpdateNow();
            if (DateTimeOffset.UtcNow >= nextBookmarkSave) SaveArchivePosition();
        };
        liveTimer.Tick += (_, _) => CheckLivePlayback();
        playbackTimers.Tick += (_, _) =>
        {
            UpdateVideoClockText();
            CheckPlaybackTimers();
        };
        FullscreenControlsHost.SizeChanged += (_, _) => UpdateVideoClockPosition();
        FullscreenControlsHost.IsVisibleChanged += (_, _) => UpdateVideoClockPosition();
        recordingTimer.Tick += (_, _) => UpdateRecording();
        try
        {
            Core.Initialize();
            vlc = new LibVLC("--quiet", "--no-video-title-show");
            player = new MediaPlayer(vlc) { Volume = 70, EnableMouseInput = false, EnableKeyInput = false };
            Video.MediaPlayer = player;
            player.Playing += (_, _) =>
            {
                SetPlaybackState(Ui.Text("В эфире"));
                _ = Dispatcher.BeginInvoke(RememberCurrentView);
                _ = Dispatcher.BeginInvoke(RestoreTrackChoices);
            };
            player.Paused += (_, _) => SetPlaybackState(Ui.Text("Пауза"));
            player.Stopped += (_, _) => SetPlaybackState(Ui.Text("Остановлено"));
            player.EndReached += (_, _) => SetPlaybackState(Ui.Text("Завершено"));
            player.ESAdded += (_, _) => _ = Dispatcher.BeginInvoke(RestoreTrackChoices);
            player.EncounteredError += (_, _) => Dispatcher.BeginInvoke(() =>
            {
                if (closed) return;
                PlaybackState.Text = Ui.Text("Ошибка потока");
                Status.Text = Ui.Text("Ошибка потока: проверьте доступность канала и подключение.");
            });
        }
        catch { Status.Text = Ui.Text("Не удалось загрузить LibVLC. Проверьте комплект файлов приложения (Windows x64)."); }
        timer.Tick += async (_, _) =>
        {
            UpdateGuide();
            if (!restoring && settings.AutoRefreshPlaylists && DateTimeOffset.UtcNow >= nextPlaylistRefresh)
                await RefreshPlaylists(all: true);
            if (AppUpdater.IsDue(DateTimeOffset.UtcNow, lastAppUpdateCheck)) await CheckAppUpdates(false);
        };
        timer.Start();
        liveTimer.Start();
        playbackTimers.Start();
        Loaded += RestoreSession;
    }

    private async void RestoreSession(object sender, RoutedEventArgs e)
    {
        restoring = true;
        var errors = new List<string>();
        try
        {
            try { Directory.CreateDirectory(AppPaths.ResourcesDirectory); settings = PlayerSettings.Read(SettingsPath); }
            catch { errors.Add(Ui.Text("Настройки повреждены или недоступны; используются стандартные пути.")); }
            ApplyVideoClockSettings();
            RefreshPlaylistSelector();
            _ = CheckAppUpdates(false);
            Status.Text = Ui.Text("Загрузка сохранённых файлов…");
            bool playlistLoaded = false;
            if (!string.IsNullOrEmpty(settings.PlaylistPath) && !(playlistLoaded = await LoadPlaylist(settings.PlaylistPath)))
                errors.Add(Ui.Text("Плейлист недоступен или пуст. Выберите его через «Открыть M3U…»."));
            if (playlistLoaded && !closed)
            {
                var lastChannel = channels.FirstOrDefault(c => c.Name == settings.ChannelName &&
                    (c.Group == settings.ChannelGroup || string.IsNullOrEmpty(settings.ChannelGroup)));
                if (lastChannel is not null) PlayChannel(lastChannel, allowPinPrompt: false);
            }
            if (!closed && !epgChosenDuringRestore && !string.IsNullOrEmpty(settings.EpgPath))
            {
                var source = settings.EpgPath;
                var remote = RemoteSource.IsUrl(source);
                var cachedPath = remote ? RemoteSource.CachePath(source, ".xml.gz") : source;
                if (File.Exists(cachedPath))
                {
                    if (!await LoadEpg(source, useCacheOnly: true))
                        errors.Add(Ui.Text("Сохранённый EPG не прочитан."));
                }
                else if (!remote)
                    errors.Add(Ui.Text("Файл EPG не найден."));
            }
            if (!closed) await LoadDefaultEpg();
            if (!closed) await LoadIsraelEpg();
            if (!closed) await LoadRegionalEpg();
            if (!closed) await LoadBcuEpg();
            if (!closed) await LoadExtraEpg(iptvx: true);
            if (!closed) await LoadExtraEpg(iptvx: false);
        }
        finally
        {
            restoring = false;
            SaveSettings();
            if (!closed)
            {
                OpenPlaylist.IsEnabled = OpenEpg.IsEnabled = RefreshEpg.IsEnabled = true;
                Status.Text = errors.Count > 0 ? string.Join(" ", errors) : playingChannel is not null ? Ui.Format($"Воспроизводится: {playingChannel.Name}") : Ui.Format($"Загружено каналов: {channels.Count}. Для просмотра нажмите «Воспроизвести».");
            }
        }
        if (!closed)
        {
            await UpdateEpg(staleOnly: true);
        }
    }

    private async Task<bool> LoadIsraelEpg()
    {
        var path = File.Exists(EpgUpdater.IsraelPath) ? EpgUpdater.IsraelPath
            : Path.Combine(AppPaths.ResourcesDirectory, "epg-il.xml");
        try
        {
            var loaded = await Task.Run(() => Epg.Read(path));
            if (closed) return false;
            israelEpg = loaded;
            AttachSupplementalEpg();
            UpdateGuide();
            return true;
        }
        catch { return false; }
    }

    private async Task LoadRegionalEpg()
    {
        var path = File.Exists(EpgUpdater.RegionalPath) ? EpgUpdater.RegionalPath
            : Path.Combine(AppPaths.ResourcesDirectory, "epg-zahaujlugl.xml");
        try
        {
            var loaded = await Task.Run(() => Epg.Read(path));
            if (closed) return;
            regionalEpg = loaded;
            AttachSupplementalEpg();
            UpdateGuide();
        }
        catch { }
    }

    private async Task LoadBcuEpg()
    {
        var path = File.Exists(EpgUpdater.BcuPath) ? EpgUpdater.BcuPath
            : Path.Combine(AppPaths.ResourcesDirectory, "epg (1).xml.gz");
        try
        {
            var loaded = await Task.Run(() => Epg.Read(path));
            if (closed) return;
            bcuEpg = loaded;
            AttachSupplementalEpg();
            UpdateGuide();
        }
        catch { }
    }

    private async Task LoadExtraEpg(bool iptvx)
    {
        var cache = iptvx ? EpgUpdater.IptvxPath : EpgUpdater.TvteamPath;
        var original = iptvx ? Path.Combine(AppPaths.ResourcesDirectory, "epg (2).xml.gz")
            : Path.Combine(AppPaths.ResourcesDirectory, "7.2.xml");
        if (iptvx && !File.Exists(original)) original = Path.Combine(AppPaths.ResourcesDirectory, "epg (2).xml", "epg.xml");
        try
        {
            var loaded = await Task.Run(() => Epg.Read(File.Exists(cache) ? cache : original));
            if (closed) return;
            if (iptvx) iptvxEpg = loaded; else tvteamEpg = loaded;
            AttachSupplementalEpg();
            UpdateGuide();
        }
        catch { }
    }

    private bool HasCustomEpg => settings.EpgPath is { Length: > 0 } source &&
        !string.Equals(source, EpgUpdater.TargetPath, StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(source, EpgUpdater.DefaultUrl, StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(source, "https://epg.one/epg2.xml.gz", StringComparison.OrdinalIgnoreCase);

    private async Task LoadDefaultEpg()
    {
        if (!HasCustomEpg || defaultEpg is not null || !File.Exists(EpgUpdater.TargetPath)) return;
        try
        {
            var cached = await Task.Run(() => Epg.Read(EpgUpdater.TargetPath), lifetime.Token);
            if (closed) return;
            defaultEpg = cached;
            AttachSupplementalEpg();
            UpdateGuide();
        }
        catch { }
    }

    private void AttachSupplementalEpg()
    {
        if (epg is null && playlistEpg is null && playlistBackupEpg is null && defaultEpg is null && israelEpg is null && regionalEpg is null &&
            bcuEpg is null && iptvxEpg is null && tvteamEpg is null) return;
        epg ??= new Epg();
        epg.SetPlaylistGuide(playlistEpg, channels);
        epg.SetPlaylistGuide(playlistBackupEpg, channels, backup: true);
        if (HasCustomEpg && defaultEpg is not null) epg.AddDefault(defaultEpg, channels);
        if (israelEpg is not null) epg.AddIsrael(israelEpg, channels);
        if (regionalEpg is not null) epg.AddRegional(regionalEpg, channels);
        if (bcuEpg is not null) epg.AddBcu(bcuEpg, channels);
        if (iptvxEpg is not null) epg.AddRegional(iptvxEpg, channels, "iptvx");
        if (tvteamEpg is not null) epg.AddRegional(tvteamEpg, channels, "tvteam");
    }

    private async Task LoadPlaylistEpg(bool forceRefresh = false)
    {
        if (closed || playlistEpgUrl is not { } url) return;
        var saved = settings.Playlists.FirstOrDefault(p => p.Id == settings.ActivePlaylistId);
        playlistEpgUpdate?.Cancel();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        playlistEpgUpdate = cancellation;
        var token = cancellation.Token;
        var cache = RemoteSource.CachePath(url, ".xml.gz");
        if (saved is not null) saved.CheckingEpg = true;

        void Apply(Epg guide)
        {
            if (token.IsCancellationRequested || closed) return;
            playlistEpg = guide;
            epg ??= new Epg();
            epg.SetPlaylistGuide(guide, channels);
            UpdateGuide();
        }

        try
        {
            if (playlistEpg is null && File.Exists(cache))
            {
                try { Apply(await Task.Run(() => Epg.Read(cache), token)); }
                catch (IOException) { }
                catch (System.Xml.XmlException) { }
            }
            token.ThrowIfCancellationRequested();
            if (forceRefresh || playlistEpg is null || EpgUpdater.NeedsUpdate(cache, DateTimeOffset.UtcNow))
            {
                Apply((await EpgUpdater.UpdateAsync(cache, cancellation: token, sourceUrl: url)).Guide);
                if (!token.IsCancellationRequested && saved is not null) saved.EpgStatus = PlaylistEpgStatus.Connected;
            }
            else if (saved is not null) saved.EpgStatus = PlaylistEpgStatus.Cached;
        }
        catch when (token.IsCancellationRequested) { }
        catch
        {
            if (saved is not null)
                saved.EpgStatus = playlistEpg is null ? PlaylistEpgStatus.Unavailable : PlaylistEpgStatus.Cached;
        }
        finally
        {
            if (playlistEpgUpdate == cancellation)
            {
                playlistEpgUpdate = null;
                if (saved is not null) saved.CheckingEpg = false;
                if (!token.IsCancellationRequested) SaveSettings();
            }
            else if (saved is not null && !ReferenceEquals(saved, settings.Playlists.FirstOrDefault(p => p.Id == settings.ActivePlaylistId)))
                saved.CheckingEpg = false;
        }
    }

    private async Task LoadPlaylistBackup(bool forceRefresh = false)
    {
        playlistBackupUpdate?.Cancel();
        var active = settings.Playlists.FirstOrDefault(p => p.Id == settings.ActivePlaylistId);
        if (closed || active?.BackupEpgSource is not { } url) return;
        if (url == playlistEpgUrl)
        {
            active.BackupEpgState = Ui.Text("совпадает с источником поставщика");
            return;
        }
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        playlistBackupUpdate = cancellation;
        var token = cancellation.Token;
        active.BackupEpgState = Ui.Text("проверяем");
        void Apply(Epg guide)
        {
            if (closed || token.IsCancellationRequested || active.Id != settings.ActivePlaylistId || active.BackupEpgSource != url) return;
            playlistBackupEpg = guide;
            loadedPlaylistBackupSource = url;
            epg ??= new Epg();
            epg.SetPlaylistGuide(guide, channels, backup: true);
            UpdateGuide();
        }
        try
        {
            if (!RemoteSource.IsUrl(url))
            {
                Apply(await Task.Run(() => Epg.Read(url), token));
                return;
            }
            var cache = RemoteSource.CachePath(url, ".xml.gz");
            if (playlistBackupEpg is null && File.Exists(cache))
            {
                try { Apply(await Task.Run(() => Epg.Read(cache), token)); }
                catch (IOException) { }
                catch (System.Xml.XmlException) { }
            }
            token.ThrowIfCancellationRequested();
            if (forceRefresh || playlistBackupEpg is null || EpgUpdater.NeedsUpdate(cache, DateTimeOffset.UtcNow))
                Apply((await EpgUpdater.UpdateAsync(cache, cancellation: token, sourceUrl: url)).Guide);
        }
        catch { /* A previously loaded backup remains available after a failed refresh. */ }
        finally
        {
            if (playlistBackupUpdate == cancellation)
            {
                playlistBackupUpdate = null;
                if (!token.IsCancellationRequested) active.BackupEpgState = playlistBackupEpg is null ? Ui.Text("недоступен") : Ui.Text("подключён");
                else if (active.BackupEpgState == Ui.Text("проверяем")) active.BackupEpgState = null;
            }
        }
    }

    private async Task<bool> LoadPlaylist(string path, PlaylistData? prepared = null, Channel? selectedChannel = null,
        bool keepSearch = false)
    {
        var version = ++playlistLoadVersion;
        try
        {
            var loaded = prepared ?? await RemoteSource.ReadPlaylist(path, lifetime.Token);
            if (closed || version != playlistLoadVersion || loaded.Channels.Count == 0) return false;
            PreservePlaybackSchedule();
            playlistEpgUpdate?.Cancel();
            if (!string.Equals(playlistEpgUrl, loaded.EpgUrl, StringComparison.Ordinal)) playlistEpg = null;
            playlistEpgUrl = loaded.EpgUrl;
            channels = loaded.Channels;
            if (settings.Playlists.FirstOrDefault(p => p.Id == settings.ActivePlaylistId) is { } active)
            {
                PrepareSearchChannels(active, loaded);
                if (loadedPlaylistBackupSource != active.BackupEpgSource || active.BackupEpgSource == playlistEpgUrl)
                {
                    playlistBackupEpg = null;
                    loadedPlaylistBackupSource = null;
                }
                searchPlaylists[active] = Task.FromResult<PlaylistData?>(loaded);
            }
            if (playlistEpgUrl is null && settings.Playlists.FirstOrDefault(p => p.Id == settings.ActivePlaylistId) is { } saved)
            {
                saved.CheckingEpg = false;
                saved.EpgStatus = PlaylistEpgStatus.Missing;
            }
            AttachSupplementalEpg();
            settings.PlaylistPath = path;
            rebuildingFilters = true;
            try
            {
                foreach (var channel in channels)
                    channel.IsFavorite = settings.Favorites.Contains(new FavoriteChannel(channel.Name, channel.Group));
                if (!keepSearch) Search.Clear();
                var groups = new List<GroupChoice> { new(null, Ui.Text("Все группы")) };
                groups.AddRange(channels.Select(c => c.Group).Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(g => new GroupChoice(g, g.Length == 0 ? Ui.Text("Без группы") : g)));
                Groups.ItemsSource = groups;
                Groups.SelectedItem = settings.FavoritesOnly ? groups[0] : groups.FirstOrDefault(g => g.Value == settings.SelectedGroup) ?? groups[0];
                Groups.IsEnabled = !settings.FavoritesOnly;
                FavoritesOnly.IsChecked = settings.FavoritesOnly;
            }
            finally { rebuildingFilters = false; }
            settings.SelectedGroup = (Groups.SelectedItem as GroupChoice)?.Value;
            FilterChannels();
            // Старые настройки хранили пустую группу до добавления поддержки EXTGRP.
            Channels.SelectedItem = selectedChannel ?? Channels.Items.Cast<Channel>().FirstOrDefault(c => channels.Contains(c) && c.Name == settings.ChannelName &&
                (c.Group == settings.ChannelGroup || string.IsNullOrEmpty(settings.ChannelGroup)));
            if (Channels.SelectedItem is not null) Channels.ScrollIntoView(Channels.SelectedItem);
            else ChannelsColumn.Width = new GridLength(250);
            UpdateGuide();
            _ = LoadPlaylistEpg();
            _ = LoadPlaylistBackup();
            return true;
        }
        catch { return false; }
    }

    private async Task<bool> LoadEpg(string path, bool useCacheOnly = false)
    {
        var version = ++epgLoadVersion;
        try
        {
            Epg loaded;
            if (RemoteSource.IsUrl(path))
            {
                var cache = RemoteSource.CachePath(path, ".xml.gz");
                if (useCacheOnly) loaded = await Task.Run(() => Epg.Read(cache), lifetime.Token);
                else
                {
                    try { loaded = (await EpgUpdater.UpdateAsync(cache, cancellation: lifetime.Token, sourceUrl: path)).Guide; }
                    catch when (!lifetime.IsCancellationRequested && File.Exists(cache)) { loaded = await Task.Run(() => Epg.Read(cache)); }
                }
            }
            else loaded = await Task.Run(() => Epg.Read(path));
            if (closed || version != epgLoadVersion) return false;
            epg = loaded;
            primaryEpgLoaded = true;
            settings.EpgPath = path;
            AttachSupplementalEpg();
            UpdateGuide();
            return true;
        }
        catch { return false; }
    }

    private bool SaveSettings(bool explicitChange = false)
    {
        if (closed || (restoring && !explicitChange)) return false;
        try
        {
            settings.Save(SettingsPath);
            return true;
        }
        catch
        {
            Status.Text += Ui.Text(" Не удалось сохранить настройки; выбор может не восстановиться при следующем запуске.");
            return false;
        }
    }

    private void RefreshPlaylistSelector()
    {
        rebuildingPlaylists = true;
        try
        {
            PlaylistSelector.ItemsSource = settings.Playlists.ToArray();
            PlaylistSelector.SelectedItem = settings.Playlists.FirstOrDefault(p => p.Id == settings.ActivePlaylistId);
        }
        finally { rebuildingPlaylists = false; }
    }

    private void PreservePlaybackSchedule()
    {
        if (playingChannel is { } channel)
            detachedPlaybackSchedule ??= epg?.Match(channel) is { } id ? epg.Schedule(id) : [];
    }

    private void ClearPlaylistChannels(bool keepSearch = false)
    {
        PreservePlaybackSchedule();
        ++playlistLoadVersion;
        playlistEpgUpdate?.Cancel();
        playlistBackupUpdate?.Cancel();
        playlistEpgUrl = null;
        playlistEpg = null;
        playlistBackupEpg = null;
        loadedPlaylistBackupSource = null;
        epg?.SetPlaylistGuide(null, channels);
        epg?.SetPlaylistGuide(null, channels, backup: true);
        settings.ChannelName = settings.ChannelGroup = settings.SelectedGroup = null;
        channels = [];
        rebuildingFilters = true;
        try { Groups.ItemsSource = null; if (!keepSearch) Search.Clear(); }
        finally { rebuildingFilters = false; }
        FilterChannels();
        UpdateGuide();
    }

    private async void PlaylistSelector_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (rebuildingPlaylists || PlaylistSelector.SelectedItem is not SavedPlaylist selected) return;
        settings.ActivePlaylistId = selected.Id;
        settings.PlaylistPath = selected.Source;
        ClearPlaylistChannels();
        Status.Text = Ui.Text("Загрузка плейлиста: ") + selected.Name;
        var loaded = await LoadPlaylist(selected.Source);
        if (settings.ActivePlaylistId != selected.Id || closed) return;
        Status.Text = loaded ? Ui.Format($"{selected.Name}: {channels.Count} каналов.") : Ui.Text("Не удалось загрузить выбранный плейлист.");
        SaveSettings();
    }

    private void Playlists_Click(object sender, RoutedEventArgs e)
    {
        if (settings.ParentalControl.Enabled && !RequestParentalPin(this)) return;
        _ = PopulatePlaylistGuideLinks();
        var dialog = PlaylistManager.Create(this, settings.Playlists, ChangePlaylist, ShowPlaylistEpgSources);
        dialog.Owner = this;
        dialog.ShowDialog();
    }

    private async void RefreshPlaylist_Click(object sender, RoutedEventArgs e) => await RefreshActivePlaylist();
    private async void RefreshAllPlaylists_Click(object sender, RoutedEventArgs e) => await RefreshPlaylists(all: true);

    private Task RefreshActivePlaylist() => RefreshPlaylists(all: false);

    private async Task RefreshPlaylists(bool all)
    {
        if (closed || refreshingPlaylists) return;
        var targets = settings.Playlists.Where(p => all || p.Id == settings.ActivePlaylistId).ToArray();
        if (targets.Length == 0)
        {
            if (all) nextPlaylistRefresh = DateTimeOffset.UtcNow.AddHours(6);
            Status.Text = Ui.Text("Выберите плейлист для обновления.");
            return;
        }
        refreshingPlaylists = true;
        RefreshPlaylist.IsEnabled = RefreshAllPlaylists.IsEnabled = false;
        var messages = new List<string>();
        try
        {
            foreach (var playlist in targets)
            {
                if (closed) return;
                if (!settings.Playlists.Contains(playlist)) continue;
                Status.Text = Ui.Format($"Обновление плейлиста «{playlist.Name}»…");
                try
                {
                    var version = playlistLoadVersion;
                    var before = await PreviousPlaylistChannels(playlist);
                    var loaded = await RemoteSource.ReadPlaylist(playlist.Source, lifetime.Token, allowCachedFallback: false);
                    if (closed) return;
                    if (!settings.Playlists.Contains(playlist)) continue;
                    if (settings.ActivePlaylistId == playlist.Id && version == playlistLoadVersion)
                    {
                        var selected = Channels.SelectedItem as Channel;
                        var replacement = selected is null ? null : loaded.Channels.FirstOrDefault(c =>
                            c.Stream == selected.Stream && c.Name == selected.Name && c.Group == selected.Group);
                        if (!await LoadPlaylist(playlist.Source, loaded, replacement, keepSearch: true))
                            throw new InvalidDataException();
                    }
                    else if (settings.ActivePlaylistId != playlist.Id)
                    {
                        PrepareSearchChannels(playlist, loaded);
                        searchPlaylists[playlist] = Task.FromResult<PlaylistData?>(loaded);
                        if (!string.IsNullOrWhiteSpace(Search.Text)) FilterChannels();
                    }
                    var changes = before is null ? "" : PlaylistChanges(before, loaded.Channels);
                    messages.Add(Ui.Format($"{playlist.Name}: {loaded.Channels.Count} каналов{changes}."));
                }
                catch when (!closed)
                {
                    messages.Add(Ui.Format($"{playlist.Name}: обновить не удалось. Сохранённый список оставлен."));
                }
            }
            SaveSettings();
            if (!closed && messages.Count > 0) Status.Text = string.Join(" ", messages);
        }
        catch (OperationCanceledException) when (closed) { }
        finally
        {
            refreshingPlaylists = false;
            if (all) nextPlaylistRefresh = DateTimeOffset.UtcNow.AddHours(6);
            if (!closed) RefreshPlaylist.IsEnabled = RefreshAllPlaylists.IsEnabled = true;
        }
    }

    private async Task<List<Channel>?> PreviousPlaylistChannels(SavedPlaylist playlist)
    {
        if (searchPlaylists.TryGetValue(playlist, out var pending) && pending.IsCompletedSuccessfully &&
            pending.Result is { } loaded) return loaded.Channels;
        if (!RemoteSource.IsUrl(playlist.Source)) return null;
        var cache = RemoteSource.CachePath(playlist.Source, ".m3u8");
        try { return await Task.Run(() => Playlist.Read(cache), lifetime.Token); }
        catch { return null; }
    }

    private static string PlaylistChanges(List<Channel> previous, List<Channel> current)
    {
        static (string, string) Key(Channel c) => (c.Name, c.Group);
        var counts = previous.GroupBy(Key).ToDictionary(group => group.Key, group => group.Count());
        var added = 0;
        foreach (var channel in current)
        {
            var key = Key(channel);
            if (counts.GetValueOrDefault(key) > 0) counts[key]--;
            else added++;
        }
        return Ui.Format($" · добавлено {added}, удалено {counts.Values.Sum()}");
    }

    private async Task<bool> ChangePlaylist(SavedPlaylist? previous, SavedPlaylist? replacement)
    {
        PlaylistData? prepared = null;
        if (replacement is not null)
        {
            try { prepared = await RemoteSource.ReadPlaylist(replacement.Source, lifetime.Token); }
            catch (System.Net.Http.HttpRequestException error)
            {
                throw new InvalidOperationException(error.StatusCode is { } code
                    ? Ui.Format($"Сервер плейлиста вернул HTTP {(int)code}. Проверьте доступ к подписке.")
                    : error.HttpRequestError switch
                    {
                        System.Net.Http.HttpRequestError.NameResolutionError => Ui.Text("Не удалось определить адрес сервера (DNS)."),
                        System.Net.Http.HttpRequestError.SecureConnectionError => Ui.Text("Не удалось установить защищённое соединение с сервером (TLS)."),
                        System.Net.Http.HttpRequestError.ProxyTunnelError => Ui.Text("Ошибка подключения через системный прокси."),
                        _ => Ui.Format($"Ошибка подключения к серверу: {error.HttpRequestError}") +
                            (error.InnerException is System.Net.Sockets.SocketException socket ? $" ({socket.SocketErrorCode})." : ".")
                    });
            }
            catch (OperationCanceledException) { throw new InvalidOperationException(Ui.Text("Сервер плейлиста не ответил вовремя. Попробуйте ещё раз.")); }
            catch (InvalidDataException error) { throw new InvalidOperationException(error.Message); }
            catch { throw new InvalidOperationException(Ui.Text("Не удалось прочитать плейлист. Проверьте файл или ссылку.")); }
            if (prepared.Channels.Count == 0 || closed) return false;
        }
        var wasActive = previous?.Id == settings.ActivePlaylistId;
        if (previous is not null)
        {
            settings.Playlists.Remove(previous);
            searchPlaylists.Remove(previous);
        }
        if (replacement is not null) settings.Playlists.Add(replacement);
        if (replacement is not null || wasActive)
        {
            var selected = replacement ?? settings.Playlists.FirstOrDefault();
            settings.ActivePlaylistId = selected?.Id;
            settings.PlaylistPath = selected?.Source;
            ClearPlaylistChannels();
            RefreshPlaylistSelector();
            if (selected is not null) await LoadPlaylist(selected.Source, prepared);
            ChannelsColumn.Width = new GridLength(250);
        }
        else RefreshPlaylistSelector();
        SaveSettings();
        return true;
    }

    private void AddEpgSource_Click(object sender, RoutedEventArgs e) => CreateAddEpgSourceDialog(this).ShowDialog();

    private Window CreateAddEpgSourceDialog(Window owner)
    {
        var address = new TextBox
        {
            Background = owner.Background, Foreground = owner.Foreground, Padding = new Thickness(8),
            Margin = new Thickness(0, 4, 0, 12)
        };
        System.Windows.Automation.AutomationProperties.SetName(address, Ui.Text("Ссылка на XMLTV"));
        var linkMode = new RadioButton { Content = Ui.Text("По ссылке"), IsChecked = true, Foreground = owner.Foreground };
        var fileMode = new RadioButton { Content = Ui.Text("С диска"), Foreground = owner.Foreground, Margin = new Thickness(16, 0, 0, 0) };
        var modes = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        modes.Children.Add(linkMode);
        modes.Children.Add(fileMode);
        var addressLabel = new TextBlock { Text = Ui.Text("Ссылка на XMLTV") };
        var browse = new Button
        {
            Content = Ui.Text("Выбрать файл…"), HorizontalAlignment = HorizontalAlignment.Left,
            Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 12)
        };
        var playlists = new ComboBox { Foreground = owner.Foreground, Margin = new Thickness(0, 4, 0, 12) };
        playlists.Items.Add(new ComboBoxItem { Content = Ui.Text("Без привязки · общий EPG") });
        foreach (var playlist in settings.Playlists)
            playlists.Items.Add(new ComboBoxItem { Content = playlist.Name, Tag = playlist });
        playlists.SelectedIndex = 0;
        System.Windows.Automation.AutomationProperties.SetName(playlists, Ui.Text("Плейлист (необязательно)"));
        var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var add = new Button { Content = Ui.Text("Добавить"), IsDefault = true, HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 12, 0, 0) };
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(modes);
        panel.Children.Add(addressLabel);
        panel.Children.Add(address);
        panel.Children.Add(browse);
        panel.Children.Add(new TextBlock { Text = Ui.Text("Плейлист (необязательно)") });
        panel.Children.Add(playlists);
        panel.Children.Add(feedback);
        panel.Children.Add(add);
        var dialog = new Window
        {
            Title = Ui.Text("Добавить новый источник EPG"), Owner = owner, Width = 490, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = owner.Background, Foreground = owner.Foreground, Resources = owner.Resources,
            Content = panel, ShowInTaskbar = false
        };
        var lastLink = "";
        var lastFile = "";
        fileMode.Checked += (_, _) =>
        {
            lastLink = address.Text;
            address.Text = lastFile;
            addressLabel.Text = Ui.Text("Путь к файлу XMLTV");
            System.Windows.Automation.AutomationProperties.SetName(address, addressLabel.Text);
            browse.Visibility = Visibility.Visible;
            feedback.Text = "";
        };
        linkMode.Checked += (_, _) =>
        {
            lastFile = address.Text;
            address.Text = lastLink;
            addressLabel.Text = Ui.Text("Ссылка на XMLTV");
            System.Windows.Automation.AutomationProperties.SetName(address, addressLabel.Text);
            browse.Visibility = Visibility.Collapsed;
            feedback.Text = "";
        };
        browse.Click += (_, _) =>
        {
            var picker = new OpenFileDialog { Filter = "XMLTV|*.xml;*.gz", InitialDirectory = AppPaths.ResourcesDirectory };
            if (picker.ShowDialog(dialog) == true) address.Text = picker.FileName;
        };
        dialog.Loaded += (_, _) => address.Focus();
        add.Click += (_, _) =>
        {
            var source = address.Text.Trim();
            var fromFile = fileMode.IsChecked == true;
            if (fromFile ? !File.Exists(source) : !RemoteSource.IsUrl(source))
            {
                feedback.Text = fromFile ? Ui.Text("Выберите существующий файл XMLTV.") : Ui.Text("Укажите ссылку HTTP или HTTPS на XMLTV.");
                return;
            }
            var playlist = (playlists.SelectedItem as ComboBoxItem)?.Tag as SavedPlaylist;
            dialog.Close();
            if (playlist is null) _ = OpenEpgSource(source);
            else SetPlaylistEpgSource(playlist, source);
        };
        return dialog;
    }

    private void PlaylistEpgSources_Click(object sender, RoutedEventArgs e) =>
        ShowPlaylistEpgSources(this, settings.Playlists.FirstOrDefault(p => p.Id == settings.ActivePlaylistId));

    private void ShowPlaylistEpgSources(Window owner, SavedPlaylist? initial)
    {
        _ = PopulatePlaylistGuideLinks();
        CreatePlaylistEpgSourcesDialog(owner, initial).ShowDialog();
    }

    private Window CreatePlaylistEpgSourcesDialog(Window owner, SavedPlaylist? initial)
    {
        var all = new ComboBoxItem { Content = Ui.Text("Общий EPG для всех плейлистов") };
        var playlists = new ComboBox { Foreground = owner.Foreground, Margin = new Thickness(0, 4, 0, 12) };
        playlists.Items.Add(all);
        foreach (var playlist in settings.Playlists)
            playlists.Items.Add(new ComboBoxItem { Content = playlist.Name, Tag = playlist });
        SavedPlaylist? SelectedPlaylist() => (playlists.SelectedItem as ComboBoxItem)?.Tag as SavedPlaylist;
        var choices = new ListBox { Height = 128, Margin = new Thickness(0, 4, 0, 12) };
        System.Windows.Automation.AutomationProperties.SetName(choices, Ui.Text("Доступные резервные источники EPG"));
        var sourceInput = new TextBox { Background = owner.Background, Foreground = owner.Foreground, Padding = new Thickness(8),
            Margin = new Thickness(0, 4, 0, 12) };
        System.Windows.Automation.AutomationProperties.SetName(sourceInput, Ui.Text("Ссылка или путь к XMLTV"));
        var provider = new TextBox { IsReadOnly = true, Background = owner.Background, Foreground = owner.Foreground,
            Padding = new Thickness(8), Margin = new Thickness(0, 4, 0, 12) };
        System.Windows.Automation.AutomationProperties.SetName(provider, Ui.Text("Ссылка на EPG поставщика"));
        provider.SetBinding(TextBox.TextProperty, new System.Windows.Data.Binding($"SelectedItem.Tag.{nameof(SavedPlaylist.ProviderEpgDisplay)}")
        {
            Source = playlists, Mode = System.Windows.Data.BindingMode.OneWay, TargetNullValue = "—", FallbackValue = "—"
        });
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var save = new Button { Content = Ui.Text("Подключить EPG"), IsDefault = true };
        var clear = new Button { Content = Ui.Text("Снять привязку"), Margin = new Thickness(8, 0, 0, 0) };
        var browse = new Button { Content = Ui.Text("Выбрать файл…"), Margin = new Thickness(8, 0, 0, 0) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        actions.Children.Add(save);
        actions.Children.Add(clear);
        actions.Children.Add(browse);
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = Ui.Text("Подключить к") });
        panel.Children.Add(playlists);
        panel.Children.Add(new TextBlock { Text = Ui.Text("Ссылка на EPG поставщика") });
        panel.Children.Add(provider);
        panel.Children.Add(new TextBlock { Text = Ui.Text("Доступные источники") });
        panel.Children.Add(choices);
        panel.Children.Add(new TextBlock { Text = Ui.Text("Ссылка или путь к XMLTV") });
        panel.Children.Add(sourceInput);
        panel.Children.Add(status);
        panel.Children.Add(actions);
        var dialog = new Window
        {
            Title = Ui.Text("Управление EPG"), Owner = owner, Width = 560, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = owner.Background, Foreground = owner.Foreground, Resources = owner.Resources,
            Content = panel, ShowInTaskbar = false
        };
        void Refresh()
        {
            var selected = SelectedPlaylist();
            var available = (selected?.BackupEpgSources ?? []).Concat(settings.SharedEpgSources).Concat(new[]
            {
                settings.EpgPath ?? "", EpgUpdater.DefaultUrl, EpgUpdater.IsraelUrl, EpgUpdater.RegionalUrl,
                EpgUpdater.BcuUrl, EpgUpdater.IptvxUrl, EpgUpdater.TvteamUrl
            }).Where(address => !string.IsNullOrWhiteSpace(address)).Distinct(StringComparer.Ordinal).ToArray();
            choices.ItemsSource = available;
            var configured = selected is null ? settings.EpgPath : selected.BackupEpgSource;
            choices.SelectedItem = configured;
            sourceInput.Text = configured ?? "";
            status.Text = selected?.EpgSourceText ?? Ui.Text("Общий источник заполняет пропуски в расписании плейлистов.");
            clear.IsEnabled = selected?.BackupEpgSource is not null;
        }
        void Apply(string? source)
        {
            if (source is not null && !RemoteSource.IsUrl(source) && !File.Exists(source))
            {
                status.Text = Ui.Text("Укажите ссылку HTTP/HTTPS или выберите существующий файл XMLTV.");
                return;
            }
            if (SelectedPlaylist() is not { } playlist)
            {
                if (source is null) return;
                dialog.Close();
                _ = OpenEpgSource(source);
                return;
            }
            SetPlaylistEpgSource(playlist, source);
            dialog.Close();
        }
        choices.SelectionChanged += (_, _) =>
        {
            if (choices.SelectedItem is string address) sourceInput.Text = address;
        };
        playlists.SelectionChanged += (_, _) => Refresh();
        save.Click += (_, _) => Apply(sourceInput.Text.Trim());
        clear.Click += (_, _) => Apply(null);
        browse.Click += (_, _) =>
        {
            var picker = new OpenFileDialog { Filter = "XMLTV|*.xml;*.gz", InitialDirectory = AppPaths.ResourcesDirectory };
            if (picker.ShowDialog(dialog) == true) sourceInput.Text = picker.FileName;
        };
        playlists.SelectedItem = playlists.Items.OfType<ComboBoxItem>().FirstOrDefault(item => ReferenceEquals(item.Tag, initial)) ?? all;
        return dialog;
    }

    private void SetPlaylistEpgSource(SavedPlaylist playlist, string? source)
    {
        if (source is not null && !playlist.BackupEpgSources.Contains(source)) playlist.BackupEpgSources.Add(source);
        playlist.BackupEpgSource = source;
        if (playlist.Id == settings.ActivePlaylistId)
        {
            playlistBackupUpdate?.Cancel();
            playlistBackupEpg = null;
            loadedPlaylistBackupSource = null;
            epg?.SetPlaylistGuide(null, channels, backup: true);
            UpdateGuide();
            _ = LoadPlaylistBackup();
        }
        SaveSettings();
    }

    private async Task OpenEpgSource(string source)
    {
        if (restoring) epgChosenDuringRestore = true;
        epgUpdateCancellation?.Cancel();
        OpenEpg.IsEnabled = RefreshEpg.IsEnabled = false;
        Status.Text = Ui.Text("Чтение программы передач…");
        var previous = settings.EpgPath;
        try
        {
            if (!await LoadEpg(source)) { Status.Text = Ui.Text("Не удалось загрузить EPG. Проверьте файл или ссылку на XMLTV (XML или GZ)."); return; }
            foreach (var address in new[] { previous, source })
                if (address is not null && address != EpgUpdater.TargetPath && !settings.SharedEpgSources.Contains(address))
                    settings.SharedEpgSources.Add(address);
            await LoadDefaultEpg();
            if (closed) return;
            Status.Text = Ui.Format($"EPG загружен. Сопоставлено каналов: {channels.Count(c => epg?.Match(c) is not null)} из {channels.Count}.");
            SaveSettings();
        }
        catch { Status.Text = Ui.Text("Не удалось прочитать EPG. Проверьте формат XMLTV и целостность архива."); }
        finally { if (!closed) OpenEpg.IsEnabled = RefreshEpg.IsEnabled = true; }
    }

    private async void RefreshEpg_Click(object sender, RoutedEventArgs e) => await UpdateEpg(staleOnly: false);

    private async Task UpdateEpg(bool staleOnly)
    {
        if (closed) return;
        if (updatingEpg)
        {
            Status.Text = Ui.Text("Обновление EPG уже выполняется.");
            return;
        }
        updatingEpg = true;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        epgUpdateCancellation = cancellation;
        var messages = new List<string>();
        IProgress<string> progress = new Progress<string>(message => { if (!closed) Status.Text = message; });
        try
        {
            if (!staleOnly) await Task.WhenAll(LoadPlaylistEpg(forceRefresh: true), LoadPlaylistBackup(forceRefresh: true));
            foreach (var source in new[] { "main", "default", "israel", "regional", "bcu", "iptvx", "tvteam" })
            {
                if (closed || cancellation.IsCancellationRequested) return;
                var remoteMain = RemoteSource.IsUrl(settings.EpgPath ?? "");
                if ((source == "default" && !HasCustomEpg) || (source == "main" && HasCustomEpg && !remoteMain)) continue;
                var mainUrl = remoteMain ? settings.EpgPath! : EpgUpdater.DefaultUrl;
                if (source == "main" && remoteMain && string.Equals(mainUrl, playlistEpgUrl, StringComparison.Ordinal)) continue;
                var mainPath = remoteMain
                    ? RemoteSource.CachePath(mainUrl, ".xml.gz") : EpgUpdater.TargetPath;
                var (path, url, name, cachedPath, loaded) = source switch
                {
                    "default" => (EpgUpdater.TargetPath, EpgUpdater.DefaultUrl, Ui.Text("Резервный EPG.ONE"), EpgUpdater.TargetPath, defaultEpg is not null),
                    "israel" => (EpgUpdater.IsraelPath, EpgUpdater.IsraelUrl, Ui.Text("Израиль"),
                        File.Exists(EpgUpdater.IsraelPath) ? EpgUpdater.IsraelPath : Path.Combine(AppPaths.ResourcesDirectory, "epg-il.xml"), israelEpg is not null),
                    "regional" => (EpgUpdater.RegionalPath, EpgUpdater.RegionalUrl, Ui.Text("Дополнительный EPG"),
                        File.Exists(EpgUpdater.RegionalPath) ? EpgUpdater.RegionalPath : Path.Combine(AppPaths.ResourcesDirectory, "epg-zahaujlugl.xml"), regionalEpg is not null),
                    "bcu" => (EpgUpdater.BcuPath, EpgUpdater.BcuUrl, "BCU Media",
                        File.Exists(EpgUpdater.BcuPath) ? EpgUpdater.BcuPath : Path.Combine(AppPaths.ResourcesDirectory, "epg (1).xml.gz"), bcuEpg is not null),
                    "iptvx" => (EpgUpdater.IptvxPath, EpgUpdater.IptvxUrl, "IPTVX.one",
                        File.Exists(EpgUpdater.IptvxPath) ? EpgUpdater.IptvxPath : Path.Combine(AppPaths.ResourcesDirectory, "epg (2).xml.gz"), iptvxEpg is not null),
                    "tvteam" => (EpgUpdater.TvteamPath, EpgUpdater.TvteamUrl, "TVTeam",
                        File.Exists(EpgUpdater.TvteamPath) ? EpgUpdater.TvteamPath : Path.Combine(AppPaths.ResourcesDirectory, "7.2.xml"), tvteamEpg is not null),
                    _ => (mainPath, mainUrl, Ui.Text("Основной EPG"), mainPath, primaryEpgLoaded)
                };
                if (staleOnly && loaded && !EpgUpdater.NeedsUpdate(cachedPath, DateTimeOffset.UtcNow)) continue;
                try
                {
                    progress.Report(Ui.Format($"Обновление: {name}…"));
                    var result = await EpgUpdater.UpdateAsync(path, progress, cancellation.Token, url);
                    if (closed || cancellation.IsCancellationRequested) return;
                    if (source == "default") defaultEpg = result.Guide;
                    else if (source == "iptvx") iptvxEpg = result.Guide;
                    else if (source == "tvteam") tvteamEpg = result.Guide;
                    else if (source == "bcu") bcuEpg = result.Guide;
                    else if (source == "regional") regionalEpg = result.Guide;
                    else if (source == "israel") israelEpg = result.Guide;
                    else
                    {
                        epg = result.Guide;
                        primaryEpgLoaded = true;
                        if (!remoteMain) settings.EpgPath = path;
                        if (path == EpgUpdater.TargetPath) defaultEpg = null;
                    }
                    AttachSupplementalEpg();
                    UpdateGuide();
                    messages.Add(Ui.Format($"{name}: обновлено ({result.Count:N0} передач)."));
                    SaveSettings();
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return; }
                catch { messages.Add(Ui.Format($"{name}: обновить не удалось; используется сохранённая программа, если она доступна.")); }
            }
        }
        finally
        {
            updatingEpg = false;
            epgUpdateCancellation = null;
            if (!closed)
            {
                OpenPlaylist.IsEnabled = OpenEpg.IsEnabled = RefreshEpg.IsEnabled = true;
                if (!cancellation.IsCancellationRequested && messages.Count > 0) Status.Text = string.Join(" ", messages);
            }
        }
    }

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        if (Channels is null || rebuildingFilters) return;
        if (Search.Text.Trim().Length == 0)
        {
            foreach (var entry in searchPlaylists.Where(p => p.Value.IsCompletedSuccessfully && p.Value.Result is null).ToArray())
                searchPlaylists.Remove(entry.Key);
        }
        else
        {
            foreach (var playlist in settings.Playlists)
                if (!searchPlaylists.ContainsKey(playlist))
                    searchPlaylists[playlist] = ReadSearchPlaylist(playlist);
        }
        FilterChannels();
    }

    private void PrepareSearchChannels(SavedPlaylist playlist, PlaylistData data)
    {
        playlist.ProviderEpgUrl = data.EpgUrl;
        if (data.EpgUrl is null && !playlist.CheckingEpg) playlist.EpgStatus = PlaylistEpgStatus.Missing;
        foreach (var channel in data.Channels)
        {
            channel.PlaylistName = playlist.Name;
            channel.IsFavorite = settings.Favorites.Contains(new FavoriteChannel(channel.Name, channel.Group));
        }
    }

    private async Task PopulatePlaylistGuideLinks()
    {
        var pending = new List<Task<PlaylistData?>>();
        foreach (var playlist in settings.Playlists.Where(p => p.ProviderEpgUrl is null && p.EpgStatus != PlaylistEpgStatus.Missing))
        {
            if (!searchPlaylists.TryGetValue(playlist, out var task) ||
                (task.IsCompletedSuccessfully && task.Result is null))
                searchPlaylists[playlist] = task = ReadSearchPlaylist(playlist);
            pending.Add(task);
        }
        if (pending.Count > 0)
        {
            await Task.WhenAll(pending);
            SaveSettings();
        }
    }

    private async Task<PlaylistData?> ReadSearchPlaylist(SavedPlaylist playlist)
    {
        PlaylistData? data = null;
        try
        {
            data = await RemoteSource.ReadPlaylist(playlist.Source, lifetime.Token);
            PrepareSearchChannels(playlist, data);
        }
        catch { }
        if (!closed)
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (!closed && !string.IsNullOrWhiteSpace(Search.Text)) FilterChannels();
            });
        return data;
    }
    private void Filters_Changed(object sender, RoutedEventArgs e)
    {
        if (Channels is null || rebuildingFilters) return;
        rebuildingFilters = true;
        try
        {
            if (FavoritesOnly.IsChecked == true) Groups.SelectedIndex = 0;
            Groups.IsEnabled = FavoritesOnly.IsChecked != true;
            settings.SelectedGroup = (Groups.SelectedItem as GroupChoice)?.Value;
            settings.FavoritesOnly = FavoritesOnly.IsChecked == true;
        }
        finally { rebuildingFilters = false; }
        FilterChannels();
        SaveSettings();
    }
    private void FilterChannels()
    {
        var selected = Channels.SelectedItem as Channel;
        var query = Search.Text.Trim();
        var searching = query.Length > 0;
        var candidates = searching
            ? settings.Playlists.SelectMany(p => searchPlaylists.TryGetValue(p, out var task) && task.IsCompletedSuccessfully
                ? task.Result?.Channels ?? [] : []).ToList()
            : channels;
        var visible = Playlist.Filter(candidates, query, searching ? null : (Groups.SelectedItem as GroupChoice)?.Value,
            !searching && FavoritesOnly.IsChecked == true);
        Groups.IsEnabled = !searching && FavoritesOnly.IsChecked != true;
        FavoritesOnly.IsEnabled = !searching;
        Channels.ItemsSource = visible;
        if (selected is not null && visible.Contains(selected)) Channels.SelectedItem = selected;
        var pending = searching && searchPlaylists.Values.Any(task => !task.IsCompleted);
        var unavailable = searching ? settings.Playlists.Count(p => searchPlaylists.TryGetValue(p, out var task) &&
            task.IsCompletedSuccessfully && task.Result is null) : 0;
        ChannelCount.Text = searching ? Ui.Format($"Найдено: {visible.Count}") +
            (pending ? Ui.Text(" · Загружаем плейлисты…") : unavailable > 0 ? Ui.Format($" · Недоступно плейлистов: {unavailable}") : "")
            : Ui.Format($"Показано: {visible.Count} из {channels.Count}");
        ChannelsEmpty.Text = searching ? Ui.Text("Каналы не найдены во всех доступных плейлистах.") : Ui.Text("Каналы не найдены. Измените группу или фильтры.");
        ChannelsEmpty.Visibility = visible.Count == 0 && !pending ? Visibility.Visible : Visibility.Collapsed;
    }
    private void Favorite_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not Channel channel) return;
        var key = new FavoriteChannel(channel.Name, channel.Group);
        bool favorite = !channel.IsFavorite;
        if (favorite) settings.Favorites.Add(key); else settings.Favorites.Remove(key);
        var loaded = searchPlaylists.Values.Where(task => task.IsCompletedSuccessfully)
            .SelectMany(task => task.Result?.Channels ?? []);
        foreach (var item in channels.Concat(loaded).Where(c => c.Name == channel.Name && c.Group == channel.Group))
            item.IsFavorite = favorite;
        FilterChannels();
        SaveSettings();
        e.Handled = true;
    }
    private void Channel_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        var source = e.OriginalSource as DependencyObject;
        while (source is Visual)
        {
            if (source is Button) return;
            source = VisualTreeHelper.GetParent(source);
        }
        Play_Click(sender, e);
    }
    private async void Channel_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(Search.Text) && Channels.SelectedItem is Channel selected && !channels.Contains(selected))
        {
            var owner = settings.Playlists.FirstOrDefault(p => searchPlaylists.TryGetValue(p, out var task) &&
                task.IsCompletedSuccessfully && task.Result?.Channels.Contains(selected) == true);
            if (owner is not null && owner.Id != settings.ActivePlaylistId)
            {
                var playlist = searchPlaylists[owner].Result!;
                settings.ActivePlaylistId = owner.Id;
                ClearPlaylistChannels(keepSearch: true);
                RefreshPlaylistSelector();
                await LoadPlaylist(owner.Source, playlist, selected, keepSearch: true);
                SaveSettings();
                return;
            }
        }
        UpdateGuide();
    }
    private void UpdateGuide()
    {
        UpdateNow();
        if (Channels.SelectedItem is not Channel channel)
        {
            ArchiveToggle.IsEnabled = false;
            ArchiveHint.Visibility = Visibility.Collapsed;
            Guide.ItemsSource = null;
            GuideTitle.Text = Ui.Text("Выберите канал");
            GuideEmpty.Text = Ui.Text("Откройте список кнопкой «Каналы».");
            GuideEmpty.Visibility = Visibility.Visible;
            return;
        }
        GuideTitle.Text = channel.Name;
        ArchiveToggle.IsEnabled = channel.HasArchive;
        ArchiveHint.Visibility = channel.HasArchive ? Visibility.Visible : Visibility.Collapsed;
        ArchiveHint.Text = channel.HasArchive ? Ui.Format($"до {channel.ArchiveDays} дн.") : "";
        ArchiveToggle.ToolTip = channel.HasArchive ? Ui.Format($"Архив до {channel.ArchiveDays} дн.") : Ui.Text("У канала нет архива.");
        if (archiveGuideChannel != channel)
        {
            archiveGuideChannel = channel;
            var today = DateTime.Today;
            ArchiveDate.ItemsSource = Enumerable.Range(0, channel.ArchiveDays + 1)
                .Select(day => new ArchiveDay(today.AddDays(-day), today.AddDays(-day).ToString("dd.MM.yyyy"))).ToArray();
            ArchiveDate.SelectedIndex = 0;
        }
        if (archiveMode)
        {
            var archiveId = epg?.Match(channel);
            var entries = archiveId is null || ArchiveDate.SelectedItem is not ArchiveDay day ? []
                : epg!.Archive(archiveId, channel, day.Date, DateTimeOffset.UtcNow).ToList();
            Guide.ItemsSource = entries;
            GuideEmpty.Text = !channel.HasArchive ? Ui.Text("У канала нет архива.") : entries.Count == 0
                ? Ui.Text("В EPG нет доступных передач за этот день. Попробуйте другой день или обновите EPG.") : "";
            GuideEmpty.Visibility = GuideEmpty.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            return;
        }
        var id = epg?.Match(channel);
        var programmes = id is null ? [] : epg!.Upcoming(id).ToList();
        Guide.ItemsSource = programmes;
        GuideEmpty.Text = epg is null ? Ui.Text("Загрузите EPG или нажмите «Обновить EPG».")
            : id is null ? Ui.Text("Для этого канала совпадение EPG не найдено.")
            : programmes.Count == 0 ? Ui.Text("В загруженном EPG нет текущих и будущих передач. Обновите EPG.") : "";
        GuideEmpty.Visibility = GuideEmpty.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateNow()
    {
        var channel = playingChannel ?? Channels.SelectedItem as Channel;
        CurrentChannel.Text = channel?.Name ?? Ui.Text("Выберите канал");
        LiveButton.Visibility = archiveProgramme is null ? Visibility.Collapsed : Visibility.Visible;
        ArchiveSeekControls.Visibility = archiveProgramme is null ? Visibility.Collapsed : Visibility.Visible;
        if (archiveProgramme is { } recording)
        {
            NowTitle.Text = recording.Title;
            NextTitle.Text = Ui.Format($"Архив · {recording.Start.ToLocalTime():dd.MM.yyyy HH:mm}");
            ProgrammeStart.Text = recording.Start.ToLocalTime().ToString("HH:mm");
            ProgrammeEnd.Text = recording.Stop.ToLocalTime().ToString("HH:mm");
            ProgrammeProgress.Value = Math.Clamp((archiveOffsetSeconds + Math.Max(0, player?.Time ?? 0) / 1000d) / (recording.Stop - recording.Start).TotalSeconds * 100, 0, 100);
            return;
        }
        var id = detachedPlaybackSchedule is null && channel is not null ? epg?.Match(channel) : null;
        var programmes = detachedPlaybackSchedule ?? (id is null ? [] : epg!.Schedule(id));
        var current = programmes.FirstOrDefault(p => p.IsCurrent);
        var next = programmes.FirstOrDefault(p => p.Start > DateTimeOffset.UtcNow);
        NowTitle.Text = current?.Title ?? (channel is null ? Ui.Text("Откройте список каналов") : Ui.Text("Нет текущей программы"));
        NextTitle.Text = next is null ? "" : Ui.Format($"Далее: {next.Start.ToLocalTime():HH:mm} · {next.Title}");
        ProgrammeStart.Text = current is null ? "—" : current.Start.ToLocalTime().ToString("HH:mm");
        ProgrammeEnd.Text = current is null ? "—" : current.Stop.ToLocalTime().ToString("HH:mm");
        ProgrammeProgress.Value = current?.Progress ?? 0;
    }

    private void SetPlaybackState(string text) => Dispatcher.BeginInvoke(() => { if (!closed) PlaybackState.Text = archiveProgramme is not null && player?.IsPlaying == true ? Ui.Text("Архив") : text; });
    private void RememberCurrentView()
    {
        if (closed || player?.State != VLCState.Playing || playingChannel is not { } channel ||
            playingPlaylistId is not { } playlistId) return;
        var view = new RecentView(playlistId, ArchiveStreamKey(channel), channel.Name, channel.Group, channel.TvgId,
            archiveProgramme?.Start, archiveProgramme?.Stop, archiveProgramme?.Title);
        if (settings.RecentViews.FirstOrDefault() == view) return;
        settings.RememberView(view);
        SaveSettings();
    }

    private void RecentViews_Click(object sender, RoutedEventArgs e)
    {
        SaveArchivePosition();
        var rows = settings.RecentViews.ToArray();
        var list = new ListBox { MinHeight = 120, MaxHeight = 390 };
        foreach (var view in rows)
        {
            var playlist = settings.Playlists.FirstOrDefault(item => item.Id == view.PlaylistId)?.Name ?? Ui.Text("Плейлист удалён");
            var label = view.Start is { } start
                ? Ui.Format($"{view.Title}  ·  {view.ChannelName}\n{playlist}  ·  Архив {start.ToLocalTime():dd.MM HH:mm}")
                : Ui.Format($"{view.ChannelName}\n{playlist}  ·  Прямой эфир");
            if (RecentBookmark(view) is { } bookmark)
                label += $"  ·  {TimeSpan.FromSeconds(bookmark.Seconds):hh\\:mm\\:ss}";
            list.Items.Add(new ListBoxItem
            {
                Tag = view,
                Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap }
            });
        }
        var status = new TextBlock
        {
            Text = rows.Length == 0 ? Ui.Text("Здесь появятся просмотренные каналы и передачи.") : "",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0)
        };
        var open = new Button { Content = Ui.Text("Смотреть"), IsEnabled = false, IsDefault = true, HorizontalAlignment = HorizontalAlignment.Left };
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(list);
        panel.Children.Add(status);
        panel.Children.Add(open);
        var dialog = new Window
        {
            Title = Ui.Text("Недавно просмотренные"), Owner = this, Width = 550, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Background, Foreground = Foreground, Resources = Resources, Content = panel, ShowInTaskbar = false
        };
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        dialog.Closed += (_, _) => cancellation.Cancel();
        list.SelectionChanged += (_, _) =>
        {
            var view = (list.SelectedItem as ListBoxItem)?.Tag as RecentView;
            open.IsEnabled = view is not null;
            open.Content = view is not null && RecentBookmark(view) is not null ? Ui.Text("Продолжить") : Ui.Text("Смотреть");
            status.Text = "";
        };
        open.Click += async (_, _) =>
        {
            if ((list.SelectedItem as ListBoxItem)?.Tag is not RecentView view) return;
            list.IsEnabled = open.IsEnabled = false;
            status.Text = Ui.Text("Открываем передачу…");
            try
            {
                var error = await OpenRecentView(view, cancellation.Token, dialog);
                if (cancellation.IsCancellationRequested) return;
                if (error is null) dialog.Close();
                else status.Text = error;
            }
            catch when (cancellation.IsCancellationRequested) { }
            catch { status.Text = Ui.Text("Не удалось открыть плейлист."); }
            finally
            {
                if (!cancellation.IsCancellationRequested) list.IsEnabled = open.IsEnabled = true;
            }
        };
        dialog.ShowDialog();
    }

    private ArchiveBookmark? RecentBookmark(RecentView view) =>
        settings.ArchiveBookmarks.FirstOrDefault(item => item.StreamKey == view.StreamKey &&
            item.Start == view.Start && double.IsFinite(item.Seconds) && item.Seconds >= 30);

    private async Task<string?> OpenRecentView(RecentView view, CancellationToken cancellation, Window owner)
    {
        var resolved = await ResolveSavedChannel(view, cancellation);
        if (resolved is not { } item) return Ui.Text("Канал или его плейлист больше не найден.");
        var (playlist, data, channel) = item;
        Programme? programme = null;
        if (view.Start is { } start && view.Stop is { } stop)
        {
            programme = new Programme(start, stop, view.Title ?? Ui.Text("Архив"));
            if (!channel.CanReplay(programme, DateTimeOffset.UtcNow)) return Ui.Text("Эта передача больше недоступна в архиве.");
        }
        if (!await ActivateSavedChannel(playlist, data, channel)) return Ui.Text("Не удалось открыть плейлист.");
        return PlayChannel(channel, programme, RecentBookmark(view)?.Seconds ?? 0, pinOwner: owner) ? null : Ui.Text("Не удалось запустить поток.");
    }

    private async Task<(SavedPlaylist Playlist, PlaylistData Data, Channel Channel)?> ResolveSavedChannel(RecentView view, CancellationToken cancellation)
    {
        var playlist = settings.Playlists.FirstOrDefault(item => item.Id == view.PlaylistId);
        if (playlist is null) return null;
        var data = searchPlaylists.TryGetValue(playlist, out var pending) ? await pending.WaitAsync(cancellation) : null;
        data ??= await RemoteSource.ReadPlaylist(playlist.Source, cancellation);
        cancellation.ThrowIfCancellationRequested();
        if (!settings.Playlists.Contains(playlist)) return null;
        var channel = data.Channels.FirstOrDefault(item => ArchiveStreamKey(item) == view.StreamKey);
        if (channel is null)
        {
            var matches = data.Channels.Where(item => item.Name == view.ChannelName && item.Group == view.Group &&
                item.TvgId == view.TvgId).Take(2).ToArray();
            if (matches.Length != 1) return null;
            channel = matches[0];
        }
        return (playlist, data, channel);
    }

    private async Task<bool> ActivateSavedChannel(SavedPlaylist playlist, PlaylistData data, Channel channel)
    {
        if (playlist.Id != settings.ActivePlaylistId || !channels.Contains(channel))
        {
            settings.ActivePlaylistId = playlist.Id;
            ClearPlaylistChannels();
            RefreshPlaylistSelector();
            return await LoadPlaylist(playlist.Source, data, channel);
        }
        return true;
    }

    private void AboutPlayer_Click(object sender, RoutedEventArgs e)
    {
        var version = typeof(MainWindow).Assembly.GetName().Version?.ToString(3);
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = $"CatLu IPTV {version}", FontSize = 22, FontWeight = FontWeights.Bold });
        var address = new TextBox
        {
            Text = AppUpdater.RepositoryUrl, IsReadOnly = true, Margin = new Thickness(0, 12, 0, 8),
            Background = Background, Foreground = Foreground, Padding = new Thickness(8)
        };
        System.Windows.Automation.AutomationProperties.SetName(address, Ui.Text("Адрес репозитория GitHub"));
        panel.Children.Add(address);
        var open = new Button { Content = Ui.Text("Открыть репозиторий"), HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(open);
        var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(feedback);
        open.Click += (_, _) =>
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(AppUpdater.RepositoryUrl) { UseShellExecute = true });
            }
            catch (System.ComponentModel.Win32Exception)
            {
                feedback.Text = Ui.Text("Не удалось открыть браузер. Скопируйте адрес из поля выше.");
            }
        };
        checkUpdateButton = new Button { Content = Ui.Text("Проверить обновления"), Margin = new Thickness(0, 0, 8, 0) };
        checkUpdateButton.Click += async (_, _) => await CheckAppUpdates(true);
        installUpdateButton = new Button();
        installUpdateButton.Click += InstallAppUpdate_Click;
        updateFeedback = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        var updateButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 16, 0, 0) };
        updateButtons.Children.Add(checkUpdateButton);
        updateButtons.Children.Add(installUpdateButton);
        panel.Children.Add(updateButtons);
        panel.Children.Add(updateFeedback);
        var dialog = new Window
        {
            Title = Ui.Text("О плеере"), Owner = this, Width = 460, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Background, Foreground = Foreground, Resources = Resources, Content = panel, ShowInTaskbar = false
        };
        RefreshUpdateControls();
        try { dialog.ShowDialog(); }
        finally
        {
            checkUpdateButton = null;
            installUpdateButton = null;
            updateFeedback = null;
        }
    }

    private void PlayerSettings_Click(object sender, RoutedEventArgs e)
    {
        var buffer = new Slider
        {
            Maximum = PlayerSettings.MaxLiveBufferSeconds,
            TickFrequency = 1,
            IsSnapToTickEnabled = true,
            Value = settings.LiveBufferSeconds
        };
        System.Windows.Automation.AutomationProperties.SetName(buffer, Ui.Text("Буфер прямого эфира, секунды"));
        var bufferLabel = new TextBlock { Text = Ui.Format($"Буфер прямого эфира: {buffer.Value:0} с") };
        buffer.ValueChanged += (_, _) => bufferLabel.Text = Ui.Format($"Буфер прямого эфира: {buffer.Value:0} с");
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(bufferLabel);
        panel.Children.Add(buffer);
        panel.Children.Add(new TextBlock { Text = Ui.Text("0–60 с. Применяется при следующем открытии канала."), TextWrapping = TextWrapping.Wrap });
        var showClock = new CheckBox
        {
            Content = Ui.Text("Показывать часы поверх видео"), IsChecked = settings.ShowVideoClock,
            Foreground = Foreground, Margin = new Thickness(0, 16, 0, 8)
        };
        var clockCorner = new ComboBox { Foreground = Foreground, IsEnabled = showClock.IsChecked == true };
        foreach (var (corner, label) in new[]
        {
            (VideoClockCorner.TopLeft, Ui.Text("Сверху слева")), (VideoClockCorner.TopRight, Ui.Text("Сверху справа")),
            (VideoClockCorner.BottomLeft, Ui.Text("Снизу слева")), (VideoClockCorner.BottomRight, Ui.Text("Снизу справа"))
        })
            clockCorner.Items.Add(new ComboBoxItem { Tag = corner, Content = label });
        clockCorner.SelectedItem = clockCorner.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => Equals(item.Tag, settings.ClockCorner)) ?? clockCorner.Items[1];
        System.Windows.Automation.AutomationProperties.SetName(clockCorner, Ui.Text("Положение часов на видео"));
        showClock.Checked += (_, _) => clockCorner.IsEnabled = true;
        showClock.Unchecked += (_, _) => clockCorner.IsEnabled = false;
        panel.Children.Add(showClock);
        panel.Children.Add(clockCorner);
        var languages = new ComboBox
        {
            ItemsSource = Ui.Languages(), DisplayMemberPath = nameof(Ui.Language.Name),
            SelectedValuePath = nameof(Ui.Language.Code), SelectedValue = settings.Language, Foreground = Foreground
        };
        if (languages.SelectedIndex < 0) languages.SelectedIndex = 0;
        System.Windows.Automation.AutomationProperties.SetName(languages, Ui.Text("Язык интерфейса"));
        panel.Children.Add(new TextBlock { Text = Ui.Text("Язык интерфейса"), Margin = new Thickness(0, 16, 0, 6) });
        panel.Children.Add(languages);
        var languageHint = new TextBlock
        {
            Text = Ui.Text("Новый язык применяется после перезапуска плеера."), TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 8)
        };
        panel.Children.Add(languageHint);
        var openLanguages = new Button { Content = Ui.Text("Папка переводов"), HorizontalAlignment = HorizontalAlignment.Left };
        openLanguages.Click += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(Ui.LanguagesDirectory);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Ui.LanguagesDirectory) { UseShellExecute = true });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                languageHint.Text = Ui.Text("Не удалось открыть папку переводов.");
            }
        };
        panel.Children.Add(openLanguages);
        var parental = new Button { Content = Ui.Text("Родительский контроль…"),
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 12, 0, 0) };
        panel.Children.Add(parental);
        var save = new Button { Content = Ui.Text("Сохранить"), IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        panel.Children.Add(save);
        var dialog = new Window
        {
            Title = Ui.Text("Настройки плеера"), Owner = this, Width = 460, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Background, Foreground = Foreground, Resources = Resources, Content = panel, ShowInTaskbar = false
        };
        var promptRestart = false;
        parental.Click += (_, _) => ShowParentalControls(dialog);
        save.Click += (_, _) =>
        {
            settings.LiveBufferSeconds = (int)buffer.Value;
            settings.ShowVideoClock = showClock.IsChecked == true;
            var language = languages.SelectedValue as string ?? "ru";
            settings.Language = language;
            if ((clockCorner.SelectedItem as ComboBoxItem)?.Tag is VideoClockCorner corner) settings.ClockCorner = corner;
            ApplyVideoClockSettings();
            promptRestart = SaveSettings(explicitChange: true) && Ui.NeedsRestart(language);
            dialog.Close();
        };
        dialog.ShowDialog();
        if (promptRestart && !closed && CreateLanguageRestartDialog(this).ShowDialog() == true)
            RestartPlayer();
    }

    private Window CreateLanguageRestartDialog(Window owner)
    {
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock
        {
            Text = Ui.Text("Чтобы применить новый язык, перезапустите плеер. Перезапустить сейчас?"),
            TextWrapping = TextWrapping.Wrap
        });
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0)
        };
        var restart = new Button { Content = Ui.Text("Перезапустить"), IsDefault = true };
        var cancel = new Button { Content = Ui.Text("Отмена"), IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
        buttons.Children.Add(restart);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        var dialog = new Window
        {
            Title = Ui.Text("Перезапуск плеера"), Owner = owner, Width = 420, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = owner.Background, Foreground = owner.Foreground, Resources = owner.Resources,
            Content = panel, ShowInTaskbar = false
        };
        restart.Click += (_, _) => dialog.DialogResult = true;
        cancel.Click += (_, _) => dialog.DialogResult = false;
        return dialog;
    }

    private void RestartPlayer()
    {
        try
        {
            SaveArchivePosition();
            var executable = Environment.ProcessPath ?? throw new InvalidOperationException();
            var start = new System.Diagnostics.ProcessStartInfo(executable);
            if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(typeof(MainWindow).Assembly.Location);
            foreach (var argument in Environment.GetCommandLineArgs().Skip(1))
                start.ArgumentList.Add(argument);
            using var process = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException();
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Status.Text = Ui.Text("Не удалось перезапустить плеер. Откройте его заново вручную.");
            return;
        }
        Close();
    }

    private void ApplyVideoClockSettings()
    {
        VideoClock.Visibility = settings.ShowVideoClock ? Visibility.Visible : Visibility.Collapsed;
        UpdateVideoClockPosition();
        UpdateVideoClockText();
    }

    private void UpdateVideoClockPosition()
    {
        var corner = settings.ClockCorner;
        var bottom = corner is VideoClockCorner.BottomLeft or VideoClockCorner.BottomRight;
        VideoClock.HorizontalAlignment = corner is VideoClockCorner.TopLeft or VideoClockCorner.BottomLeft
            ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        VideoClock.VerticalAlignment = bottom ? VerticalAlignment.Bottom : VerticalAlignment.Top;
        var controlsSpace = bottom && FullscreenControlsHost.Visibility == Visibility.Visible
            ? FullscreenControlsHost.ActualHeight + FullscreenControlsHost.Margin.Bottom : 0;
        VideoClock.Margin = new Thickness(16, 16, 16, 16 + controlsSpace);
    }

    private void UpdateVideoClockText()
    {
        if (!settings.ShowVideoClock) return;
        var time = DateTime.Now.ToString("HH:mm");
        if (VideoClockText.Text != time) VideoClockText.Text = time;
    }

    private void RefreshUpdateControls()
    {
        var release = availableAppRelease;
        var canInstall = release is not null && !checkingAppUpdate && !installingAppUpdate;
        var label = release is null ? "" : Ui.Format($"Обновить до {release.Version.ToString(3)}");
        AppUpdateLink.Visibility = release is null ? Visibility.Collapsed : Visibility.Visible;
        AppUpdateLink.IsEnabled = canInstall;
        AppUpdateLabel.Text = label;
        if (checkUpdateButton is null || installUpdateButton is null || updateFeedback is null) return;
        checkUpdateButton.IsEnabled = !checkingAppUpdate && !installingAppUpdate;
        installUpdateButton.IsEnabled = canInstall;
        installUpdateButton.Visibility = AppUpdateLink.Visibility;
        installUpdateButton.Content = label;
        updateFeedback.Text = updateMessage;
    }

    private async Task CheckAppUpdates(bool manual)
    {
        if (closed || checkingAppUpdate || installingAppUpdate) return;
        checkingAppUpdate = true;
        lastAppUpdateCheck = DateTimeOffset.UtcNow;
        updateMessage = Ui.Text("Проверка обновлений…");
        RefreshUpdateControls();
        try
        {
            var current = typeof(MainWindow).Assembly.GetName().Version ?? new Version(0, 0, 0);
            var release = await appUpdater.CheckAsync(current, lifetime.Token);
            if (closed) return;
            availableAppRelease = release;
            updateMessage = release is null ? Ui.Format($"Установлена актуальная версия {current.ToString(3)}.")
                : Ui.Format($"Доступна версия {release.Version.ToString(3)}.");
        }
        catch (OperationCanceledException) when (closed) { }
        catch (InvalidDataException error)
        {
            updateMessage = error.Message;
        }
        catch
        {
            updateMessage = Ui.Text("Не удалось проверить обновления плеера. Проверьте подключение к интернету и доступность релизов GitHub.");
        }
        finally
        {
            checkingAppUpdate = false;
            if (!closed)
            {
                if (manual && updateFeedback is null) Status.Text = updateMessage;
                RefreshUpdateControls();
            }
        }
    }

    private async void InstallAppUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (availableAppRelease is not { } release || checkingAppUpdate || installingAppUpdate || closed) return;
        installingAppUpdate = true;
        updateMessage = Ui.Format($"Скачивание версии {release.Version.ToString(3)}…");
        Status.Text = updateMessage;
        RefreshUpdateControls();
        try
        {
            var directory = Path.Combine(AppPaths.DataDirectory, "updates", release.Version.ToString(3));
            var installer = await appUpdater.DownloadAsync(release, directory, lifetime.Token);
            if (closed) return;
            // Keep a settings snapshot as well as the unchanged user data directory.
            settings.Save(SettingsPath);
            File.Copy(SettingsPath, Path.Combine(directory, "player-settings.backup.json"), overwrite: true);
            var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(installer)
            {
                UseShellExecute = true,
                Arguments = $"/DIR=\"{AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)}\" /CLOSEAPPLICATIONS /UPDATE"
            });
            if (process is null) throw new InvalidOperationException();
            Application.Current.Shutdown();
        }
        catch (OperationCanceledException) when (closed) { }
        catch (InvalidDataException error) { updateMessage = error.Message; }
        catch { updateMessage = Ui.Text("Не удалось установить обновление. Попробуйте ещё раз."); }
        finally
        {
            installingAppUpdate = false;
            if (!closed)
            {
                Status.Text = updateMessage;
                RefreshUpdateControls();
            }
        }
    }

    private void SourceMenu_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is MenuItem { HasItems: true, IsEnabled: true } item) item.IsSubmenuOpen = true;
    }

    private void Sources_Click(object sender, RoutedEventArgs e)
    {
        AutoRefreshPlaylists.IsChecked = settings.AutoRefreshPlaylists;
        SourcesButton.ContextMenu.PlacementTarget = SourcesButton;
        SourcesButton.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        SourcesButton.ContextMenu.IsOpen = true;
    }

    private void AutoRefreshPlaylists_Click(object sender, RoutedEventArgs e)
    {
        settings.AutoRefreshPlaylists = AutoRefreshPlaylists.IsChecked;
        if (settings.AutoRefreshPlaylists) nextPlaylistRefresh = DateTimeOffset.UtcNow.AddHours(6);
        SaveSettings();
    }

    private void ToggleChannels_Click(object sender, RoutedEventArgs e)
    {
        ChannelsColumn.Width = new GridLength(ChannelsColumn.Width.Value == 0 ? 250 : 0);
        if (ChannelsColumn.Width.Value > 0) Search.Focus();
    }
    private void ToggleGuide_Click(object sender, RoutedEventArgs e)
    {
        GuideColumn.Width = new GridLength(GuideColumn.Width.Value == 0 ? 350 : 0);
        GuideGapColumn.Width = new GridLength(GuideColumn.Width.Value == 0 ? 0 : 12);
    }
    private void Fullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();
    private void ToggleFullscreen()
    {
        if (!fullscreen)
        {
            previousWindowState = WindowState;
            previousChannelsWidth = ChannelsColumn.Width;
            previousGuideWidth = GuideColumn.Width;
            fullscreen = true;
            RootDock.Margin = new Thickness(0);
            TopBar.Visibility = Status.Visibility = Visibility.Collapsed;
            ChannelsColumn.Width = GuideColumn.Width = GuideGapColumn.Width = new GridLength(0);
            PlayerBorder.CornerRadius = new CornerRadius(0);
            WindowControlsHost.Content = null;
            FullscreenControlsHost.Content = ControlsPanel;
            FullscreenButton.Content = Ui.Text("⤡  Выйти");
            FullscreenButton.ToolTip = Ui.Text("Выйти из полного экрана (Esc)");
            System.Windows.Automation.AutomationProperties.SetName(FullscreenButton, Ui.Text("Выйти из полного экрана"));
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
            VideoOverlay.Focus();
            lastVideoPointer = Mouse.GetPosition(VideoOverlay);
            ShowFullscreenControls();
        }
        else
        {
            fullscreen = false;
            controlsIdle.Stop();
            FullscreenControlsHost.Content = null;
            FullscreenControlsHost.Visibility = Visibility.Collapsed;
            WindowControlsHost.Content = ControlsPanel;
            VideoOverlay.Cursor = Cursors.Arrow;
            RootDock.Margin = new Thickness(18);
            TopBar.Visibility = Status.Visibility = Visibility.Visible;
            ChannelsColumn.Width = previousChannelsWidth;
            GuideColumn.Width = previousGuideWidth;
            GuideGapColumn.Width = new GridLength(previousGuideWidth.Value == 0 ? 0 : 12);
            PlayerBorder.CornerRadius = new CornerRadius(6);
            FullscreenButton.Content = "⛶";
            FullscreenButton.ToolTip = Ui.Text("Полный экран (F11), выход — Esc");
            System.Windows.Automation.AutomationProperties.SetName(FullscreenButton, Ui.Text("Полный экран"));
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            WindowState = previousWindowState;
            Focus();
        }
    }
    private void ShowFullscreenControls()
    {
        if (!fullscreen) return;
        if (FullscreenControlsHost.Visibility != Visibility.Visible)
        {
            FullscreenControlsHost.Visibility = Visibility.Visible;
            ((TranslateTransform)FullscreenControlsHost.RenderTransform).BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(90, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = new QuadraticEase() });
        }
        VideoOverlay.Cursor = Cursors.Arrow;
        controlsIdle.Stop();
        controlsIdle.Start();
    }
    private void ControlsIdle_Tick(object? sender, EventArgs e)
    {
        if (!fullscreen || ControlsPanel.IsMouseOver || ControlsPanel.IsKeyboardFocusWithin || Mouse.Captured is not null) return;
        controlsIdle.Stop();
        FullscreenControlsHost.Visibility = Visibility.Collapsed;
        VideoOverlay.Cursor = Cursors.None;
    }
    private void Video_MouseMove(object sender, MouseEventArgs e)
    {
        if (!fullscreen) return;
        var position = e.GetPosition(VideoOverlay);
        if (position == lastVideoPointer) return;
        lastVideoPointer = position;
        if (!ControlsPanel.IsMouseOver && ControlsPanel.IsKeyboardFocusWithin) VideoOverlay.Focus();
        ShowFullscreenControls();
    }
    private void Video_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ControlsPanel.IsMouseOver) return;
        VideoOverlay.Focus();
        ShowFullscreenControls();
    }
    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (fullscreen) ShowFullscreenControls();
        if (e.Key == Key.F11 || e.Key == Key.Escape && fullscreen) { ToggleFullscreen(); e.Handled = true; }
    }

    private void Play_Click(object sender, RoutedEventArgs e)
    {
        var selected = Channels.SelectedItem as Channel;
        var channel = fullscreen ? playingChannel ?? selected : selected;
        if (channel is not null) PlayChannel(channel);
    }
    private bool PlayChannel(Channel channel, Programme? recording = null, double offsetSeconds = 0, bool reconnecting = false,
        bool alternative = false, bool allowPinPrompt = true, Window? pinOwner = null)
    {
        var restricted = IsParentalBlocked(channel);
        if (restricted && authorizedProtectedStream != channel.Stream && (!allowPinPrompt || !RequestParentalPin(pinOwner ?? this))) return false;
        if (!reconnecting) ++livePlaybackVersion;
        if (!reconnecting && !alternative)
        {
            usedAutomaticAlternative = false;
            triedLiveStreams.Clear();
        }
        if (recording is null) triedLiveStreams.Add(channel.Stream);
        if (player is null || vlc is null) return false;
        try
        {
            var now = DateTimeOffset.UtcNow;
            offsetSeconds = recording?.SeekPosition(offsetSeconds, 0, now) ?? 0;
            var segment = recording is null ? null : recording with { Start = recording.Start.AddSeconds(offsetSeconds) };
            using var media = new Media(vlc, segment is null ? channel.Stream : channel.ArchiveStream(segment, now));
            if (segment is null) media.AddOption($":network-caching={settings.LiveBufferSeconds * 1000}");
            else media.AddOption($":run-time={Math.Max(1, (int)(segment.Stop - segment.Start).TotalSeconds)}");
            if (!reconnecting) SaveArchivePosition();
            // Close the current input before reopening an archive or reconnecting.
            if (archiveProgramme is not null || reconnecting) player.Stop();
            ResetTrackChoices();
            if (player.Play(media))
            {
                authorizedProtectedStream = restricted ? channel.Stream : null;
                archiveProgramme = recording;
                archiveOffsetSeconds = offsetSeconds;
                archiveProgressActive = recording is not null;
                nextBookmarkSave = now.AddSeconds(15);
                liveReconnectEnabled = recording is null;
                playbackPaused = false;
                if (!reconnecting) reconnectAttempts = 0;
                ResetLiveProgress();
                if (recording is null) archiveProgressTimer.Stop(); else archiveProgressTimer.Start();
                if (recording is null) SetArchiveMode(false);
                if (channels.Contains(channel)) detachedPlaybackSchedule = null;
                if (channels.Contains(channel)) playingPlaylistId = settings.ActivePlaylistId;
                playingChannel = channel;
                if (!reconnecting && detachedPlaybackSchedule is null)
                {
                    settings.ChannelName = channel.Name;
                    settings.ChannelGroup = channel.Group;
                    SaveSettings();
                }
                PlaybackState.Text = Ui.Text("Подключение…");
                Status.Text = reconnecting ? Ui.Format($"Переподключение: {channel.Name} ({reconnectAttempts}/3)…") :
                    Ui.Format($"Воспроизведение: {channel.Name}");
                UpdateGuide();
                return true;
            }
            else Status.Text = Ui.Text("Не удалось начать воспроизведение.");
        }
        catch { Status.Text = Ui.Text("Не удалось открыть канал."); }
        return false;
    }

    private void ResetLiveProgress()
    {
        lastLiveTime = lastLiveOutput = -1;
        lastLiveProgress = Environment.TickCount64;
        liveStableSince = 0;
    }

    private void CheckLivePlayback()
    {
        if (closed || !liveReconnectEnabled || playbackPaused || archiveProgramme is not null ||
            playingChannel is not { } channel || player is null || player.State == VLCState.Paused) return;
        var now = Environment.TickCount64;
        var state = player.State;
        var time = player.Time;
        using var media = player.Media;
        var stats = media?.Statistics;
        var output = stats is { } counters ? (long)counters.DisplayedPictures + counters.PlayedAudioBuffers : -1;
        if (state == VLCState.Playing && ((time >= 0 && time != lastLiveTime) || (output > 0 && output != lastLiveOutput)))
        {
            if (liveStableSince == 0) liveStableSince = now;
            if (now - liveStableSince >= 30_000) reconnectAttempts = 0;
            lastLiveTime = time;
            lastLiveOutput = output;
            lastLiveProgress = now;
            return;
        }
        if (now - lastLiveProgress > 4_000) liveStableSince = 0;
        var timeout = state is VLCState.Error or VLCState.Ended or VLCState.Stopped
            ? 4_000 : Math.Max(20, settings.LiveBufferSeconds + 15) * 1000;
        if (now - lastLiveProgress < timeout) return;
        if (reconnectAttempts >= 3)
        {
            liveReconnectEnabled = false;
            PlaybackState.Text = Ui.Text("Ошибка потока");
            _ = FindLiveAlternative(channel);
            return;
        }
        reconnectAttempts++;
        ResetLiveProgress();
        PlayChannel(channel, reconnecting: true, allowPinPrompt: false);
    }

    private sealed record LiveAlternative(SavedPlaylist Playlist, PlaylistData Data, Channel Channel, int Confidence)
    {
        public string Label => $"{Channel.Name} · {Playlist.Name} · {Channel.GroupDisplay}";
    }

    private async Task FindLiveAlternative(Channel failed)
    {
        var version = livePlaybackVersion;
        Status.Text = Ui.Text("Эфир не восстановился. Ищем другой поток…");
        var playlists = settings.Playlists.ToArray();
        foreach (var playlist in playlists)
        {
            if (!searchPlaylists.TryGetValue(playlist, out var task) ||
                (task.IsCompletedSuccessfully && task.Result is null))
                searchPlaylists[playlist] = ReadSearchPlaylist(playlist);
        }
        await Task.WhenAll(playlists.Select(playlist => searchPlaylists[playlist]));
        if (closed || version != livePlaybackVersion) return;

        var alternatives = new List<LiveAlternative>();
        foreach (var playlist in playlists.Where(settings.Playlists.Contains))
        {
            if (!searchPlaylists.TryGetValue(playlist, out var task) || !task.IsCompletedSuccessfully ||
                task.Result is not { } data) continue;
            foreach (var channel in data.Channels)
            {
                if (triedLiveStreams.Contains(channel.Stream) || IsParentalBlocked(channel)) continue;
                var confidence = Playlist.MatchAlternative(failed, channel);
                if (confidence > 0) alternatives.Add(new LiveAlternative(playlist, data, channel, confidence));
            }
        }
        var options = alternatives.OrderByDescending(option => option.Confidence)
            .ThenByDescending(option => option.Playlist.Name == failed.PlaylistName)
            .DistinctBy(option => option.Channel.Stream).ToArray();
        if (options.Length == 0)
        {
            Status.Text = Ui.Text("Эфир не восстановился. Резервный поток не найден.");
            return;
        }
        var confirmed = options.Where(option => option.Confidence == 2).ToArray();
        var automatic = !usedAutomaticAlternative && confirmed.Length == 1;
        var choice = automatic ? confirmed[0] : ChooseLiveAlternative(options);
        if (choice is null || closed || version != livePlaybackVersion || !settings.Playlists.Contains(choice.Playlist)) return;

        if (choice.Playlist.Id != settings.ActivePlaylistId || !channels.Contains(choice.Channel))
        {
            settings.ActivePlaylistId = choice.Playlist.Id;
            ClearPlaylistChannels(keepSearch: true);
            RefreshPlaylistSelector();
            if (!await LoadPlaylist(choice.Playlist.Source, choice.Data, choice.Channel, keepSearch: true)) return;
        }
        usedAutomaticAlternative |= automatic;
        if (PlayChannel(choice.Channel, alternative: true, allowPinPrompt: false))
            Status.Text = Ui.Format($"Резервный поток: {choice.Channel.Name} · {choice.Playlist.Name}");
    }

    private LiveAlternative? ChooseLiveAlternative(LiveAlternative[] options)
    {
        Status.Text = Ui.Text("Эфир не восстановился. Есть другие варианты канала.");
        var list = new ListBox { ItemsSource = options, DisplayMemberPath = nameof(LiveAlternative.Label), MaxHeight = 260 };
        var play = new Button { Content = Ui.Text("Открыть поток"), IsDefault = true, IsEnabled = false, Margin = new Thickness(0, 12, 0, 0) };
        var cancel = new Button { Content = Ui.Text("Отмена"), IsCancel = true, Margin = new Thickness(8, 12, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(play);
        buttons.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = Ui.Text("Выберите другой поток"), Margin = new Thickness(0, 0, 0, 8) });
        panel.Children.Add(list);
        panel.Children.Add(buttons);
        var dialog = new Window
        {
            Title = Ui.Text("Резервный поток"), Owner = this, Width = 500, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Background, Foreground = Foreground, Resources = Resources, Content = panel, ShowInTaskbar = false
        };
        list.SelectionChanged += (_, _) => play.IsEnabled = list.SelectedItem is LiveAlternative;
        play.Click += (_, _) => dialog.DialogResult = true;
        return dialog.ShowDialog() == true ? list.SelectedItem as LiveAlternative : null;
    }
    private void ArchiveToggle_Click(object sender, RoutedEventArgs e)
    {
        SetArchiveMode(!archiveMode);
        UpdateGuide();
    }
    private void SetArchiveMode(bool enabled)
    {
        archiveMode = enabled;
        ArchiveToggle.Content = archiveMode ? Ui.Text("Программа") : Ui.Text("Архив");
        ArchiveDate.Visibility = ReplayButton.Visibility = archiveMode ? Visibility.Visible : Visibility.Collapsed;
    }
    private void ArchiveDate_Changed(object sender, SelectionChangedEventArgs e) { if (archiveMode) UpdateGuide(); }
    private void Replay_Click(object sender, RoutedEventArgs e)
    {
        if (Channels.SelectedItem is not Channel channel || Guide.SelectedItem is not Programme programme)
        { Status.Text = Ui.Text("Выберите передачу в архиве."); return; }
        if (!channel.CanReplay(programme, DateTimeOffset.UtcNow))
        { Status.Text = Ui.Text("Передача недоступна в архиве."); return; }
        var key = ArchiveStreamKey(channel);
        var bookmark = settings.ArchiveBookmarks.FirstOrDefault(item => item.StreamKey == key && item.Start == programme.Start);
        var offset = bookmark is null ? 0 : programme.SeekPosition(bookmark.Seconds, 0, DateTimeOffset.UtcNow);
        if (offset >= 30)
        {
            var resume = MessageBox.Show(this, Ui.Format($"Продолжить «{programme.Title}» с {TimeSpan.FromSeconds(offset):hh\\:mm\\:ss}?\n\n") +
                Ui.Text("«Нет» — смотреть с начала."), Ui.Text("Продолжить просмотр"), MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (resume == MessageBoxResult.Cancel) return;
            if (resume != MessageBoxResult.Yes) offset = 0;
        }
        PlayChannel(channel, programme, offset);
    }
    private void Archive_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (archiveMode && ItemsControl.ContainerFromElement(Guide, e.OriginalSource as DependencyObject) is ListBoxItem)
            Replay_Click(sender, e);
    }
    private void Archive_KeyDown(object sender, KeyEventArgs e)
    { if (archiveMode && e.Key == Key.Enter) { Replay_Click(sender, e); e.Handled = true; } }
    private void Live_Click(object sender, RoutedEventArgs e)
    {
        SetArchiveMode(false);
        if (playingChannel is { } channel) PlayChannel(channel);
        UpdateGuide();
    }
    private void ArchiveBack_Click(object sender, RoutedEventArgs e) => SeekArchive(-30);
    private void ArchiveForward_Click(object sender, RoutedEventArgs e) => SeekArchive(30);
    private void SeekArchive(double seconds)
    {
        if (archiveProgramme is not { } programme || playingChannel is not { } channel || player is null) return;
        var position = archiveOffsetSeconds + Math.Max(0, player.Time) / 1000d;
        var target = programme.SeekPosition(position, seconds, DateTimeOffset.UtcNow);
        // Reopen at the provider timestamp: archive HLS streams may not support VLC seeking.
        PlayChannel(channel, programme, target);
    }
    private static string ArchiveStreamKey(Channel channel) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(channel.Stream.AbsoluteUri)));

    private void SaveArchivePosition()
    {
        nextBookmarkSave = DateTimeOffset.UtcNow.AddSeconds(15);
        if (!archiveProgressActive || archiveProgramme is not { } programme ||
            playingChannel is not { } channel || player is null || player.Time <= 0) return;
        var position = archiveOffsetSeconds + player.Time / 1000d;
        if (position < 30) return;
        var key = ArchiveStreamKey(channel);
        var removed = settings.ArchiveBookmarks.RemoveAll(item => item.StreamKey == key && item.Start == programme.Start);
        if ((programme.Stop - programme.Start).TotalSeconds - position > 20)
        {
            settings.ArchiveBookmarks.Insert(0, new ArchiveBookmark(key, programme.Start, position));
            if (settings.ArchiveBookmarks.Count > 100) settings.ArchiveBookmarks.RemoveRange(100, settings.ArchiveBookmarks.Count - 100);
        }
        else if (removed == 0) return;
        SaveSettings();
    }

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        if (player is null) return;
        ++livePlaybackVersion;
        playbackPaused = !(playbackPaused || player.State == VLCState.Paused);
        player.SetPause(playbackPaused);
        ResetLiveProgress();
    }
    private void Record_Click(object sender, RoutedEventArgs e)
    {
        if (streamRecording is not null) { StopRecording(); return; }
        if (vlc is null || player?.IsPlaying != true || playingChannel is null || archiveProgramme is not null)
        { Status.Text = Ui.Text("Для записи включите прямой эфир канала."); return; }
        var safeName = string.Concat(playingChannel.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var dialog = new SaveFileDialog { Title = Ui.Text("Сохранить запись эфира"), Filter = Ui.Text("Видео MPEG-TS (*.ts)|*.ts"), DefaultExt = ".ts",
            AddExtension = true, FileName = $"{safeName} {DateTime.Now:yyyy-MM-dd HH-mm-ss}.ts", OverwritePrompt = true };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            streamRecording = new StreamRecording(vlc, playingChannel.Stream, dialog.FileName);
            manualRecordingChannel = playingChannel;
            streamRecording.Finished += (recording, failed) => Dispatcher.BeginInvoke(() =>
            {
                if (!closed && ReferenceEquals(streamRecording, recording)) StopRecording(failed ? Ui.Text("Поток записи прерван.") : Ui.Text("Поток завершён."));
            });
            recordingChannelName = playingChannel.Name;
            lastRecordingBytes = 0;
            recordingLastGrowth = DateTimeOffset.UtcNow;
            RecordButton.Content = Ui.Text("■ Стоп запись");
            RecordButton.Foreground = new SolidColorBrush(Color.FromRgb(239, 133, 133));
            RecordButton.ToolTip = Ui.Text("Остановить запись и сохранить файл");
            RecordingInfo.Visibility = Visibility.Visible;
            recordingTimer.Start();
            UpdateRecording();
            Status.Text = Ui.Text("Запись начата. Переключение каналов и пауза просмотра не останавливают запись.");
        }
        catch { Status.Text = Ui.Text("Не удалось начать запись. Выберите новое имя файла и доступную папку."); }
    }
    private void UpdateRecording()
    {
        if (streamRecording is not { } recording) return;
        try
        {
            var bytes = recording.Bytes;
            if (bytes > lastRecordingBytes) { lastRecordingBytes = bytes; recordingLastGrowth = DateTimeOffset.UtcNow; }
            if (DateTimeOffset.UtcNow - recordingLastGrowth > TimeSpan.FromSeconds(60))
            { StopRecording(Ui.Text("Нет данных для записи в течение минуты.")); return; }
            var elapsed = DateTimeOffset.UtcNow - recording.Started;
            RecordingInfo.Text = Ui.Format($"● {recordingChannelName} · {(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00} · {bytes / 1048576d:F1} МБ");
            RecordingInfo.ToolTip = recording.Destination;
        }
        catch { StopRecording(Ui.Text("Ошибка записи файла.")); }
    }
    private void StopRecording(string reason = "")
    {
        var recording = streamRecording;
        if (recording is null) return;
        streamRecording = null;
        manualRecordingChannel = null;
        recordingTimer.Stop();
        RecordButton.Content = Ui.Text("● Запись");
        RecordButton.ClearValue(Control.ForegroundProperty);
        RecordButton.ToolTip = Ui.Text("Записать текущий эфир в TS");
        RecordingInfo.Visibility = Visibility.Collapsed;
        try
        {
            var bytes = recording.Stop();
            Status.Text = reason + (bytes > 0 ? Ui.Format($" Запись сохранена: {recording.Destination}") : Ui.Text(" Запись не получена: поток не передал данные."));
        }
        catch { Status.Text = Ui.Format($"Не удалось завершить сохранение. Полученная часть записи: {recording.PartialPath}"); }
    }
    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        authorizedProtectedStream = null;
        ResetTrackChoices();
        ++livePlaybackVersion;
        SaveArchivePosition();
        liveReconnectEnabled = archiveProgressActive = playbackPaused = false;
        archiveProgressTimer.Stop();
        player?.Stop();
        Status.Text = Ui.Text("Воспроизведение остановлено.");
    }
    private void Volume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e) { if (player is not null) player.Volume = (int)e.NewValue; }
    protected override void OnClosed(EventArgs e)
    {
        SaveArchivePosition();
        ClosePlaybackTimers();
        closed = true;
        liveTimer.Stop();
        archiveProgressTimer.Stop();
        StopRecording();
        lifetime.Cancel();
        timer.Stop();
        controlsIdle.Stop();
        Video.MediaPlayer = null;
        player?.Stop();
        Video.Dispose();
        player?.Dispose();
        vlc?.Dispose();
        base.OnClosed(e);
    }
}
