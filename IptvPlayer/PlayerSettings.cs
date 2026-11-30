using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace IptvPlayer;

// shortcut: одинаковые название и группа имеют общую отметку; при появлении дублей добавить идентификатор провайдера.
public sealed record FavoriteChannel(string Name, string Group);

public enum PlaylistEpgStatus { Unknown, Missing, Connected, Cached, Unavailable }
public enum VideoClockCorner { TopRight, TopLeft, BottomRight, BottomLeft }
public sealed record ArchiveBookmark(string StreamKey, DateTimeOffset Start, double Seconds);
public sealed record TrackPreference(int Id, string Name);
public sealed record ChannelTrackPreferences(TrackPreference? Audio, TrackPreference? Subtitles);
public sealed record RecentView(string PlaylistId, string StreamKey, string ChannelName, string Group,
    string TvgId, DateTimeOffset? Start, DateTimeOffset? Stop, string? Title);
public sealed record ProgrammeTimer(Guid Id, RecentView Programme, string? RecordingPath)
{
    [JsonIgnore]
    public bool IsRecording => RecordingPath is not null;
}

public sealed class SavedPlaylist : INotifyPropertyChanged
{
    private PlaylistEpgStatus epgStatus;
    private bool checkingEpg;
    private string? providerEpgUrl;
    private string? backupEpgSource;
    private string? backupEpgState;
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Source { get; set; } = "";
    public List<string> BackupEpgSources { get; set; } = [];
    public string? ProviderEpgUrl
    {
        get => providerEpgUrl;
        set
        {
            if (providerEpgUrl == value) return;
            providerEpgUrl = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProviderEpgUrl)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProviderEpgDisplay)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(EpgSourceText)));
        }
    }
    [JsonIgnore]
    public string ProviderEpgDisplay => ProviderEpgUrl ??
        (EpgStatus == PlaylistEpgStatus.Missing ? Ui.Text("В плейлисте нет ссылки на EPG") : Ui.Text("Ссылка ещё не определена"));
    public string? BackupEpgSource
    {
        get => backupEpgSource;
        set
        {
            if (backupEpgSource == value) return;
            backupEpgSource = value;
            backupEpgState = null;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BackupEpgSource)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(EpgSourceText)));
        }
    }
    [JsonIgnore]
    public string? BackupEpgState
    {
        get => backupEpgState;
        set
        {
            if (backupEpgState == value) return;
            backupEpgState = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(EpgSourceText)));
        }
    }
    [JsonIgnore]
    public string EpgSourceText => Ui.Format($"Поставщик: {(Uri.TryCreate(ProviderEpgUrl, UriKind.Absolute, out var provider) ? provider.Host : "—")} · Резерв: ") +
        (BackupEpgSource is { Length: > 0 } address
            ? (Uri.TryCreate(address, UriKind.Absolute, out var source) && !source.IsFile ? source.Host : Path.GetFileName(address)) +
                (backupEpgState is null ? "" : $" ({backupEpgState})") : "—");
    public PlaylistEpgStatus EpgStatus
    {
        get => epgStatus;
        set
        {
            if (epgStatus == value) return;
            epgStatus = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(EpgStatusText)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProviderEpgDisplay)));
        }
    }
    [JsonIgnore]
    public bool CheckingEpg
    {
        get => checkingEpg;
        set
        {
            if (checkingEpg == value) return;
            checkingEpg = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(EpgStatusText)));
        }
    }
    [JsonIgnore]
    public string EpgStatusText => CheckingEpg ? Ui.Text("Проверяем EPG поставщика…") : EpgStatus switch
    {
        PlaylistEpgStatus.Missing => Ui.Text("Ссылка на EPG поставщика не найдена"),
        PlaylistEpgStatus.Connected => Ui.Text("EPG поставщика подключён"),
        PlaylistEpgStatus.Cached => Ui.Text("EPG поставщика подключён из сохранённой копии"),
        PlaylistEpgStatus.Unavailable => Ui.Text("Ссылка на EPG найдена, источник недоступен"),
        _ => Ui.Text("EPG поставщика будет проверен при открытии")
    };
    public event PropertyChangedEventHandler? PropertyChanged;
    public override string ToString() => Name;
}

public sealed class PlayerSettings
{
    internal PlayerSettings CopyForImport() => (PlayerSettings)MemberwiseClone();
    public const int MaxLiveBufferSeconds = 60;
    private int liveBufferSeconds = 5;
    public int LiveBufferSeconds
    {
        get => liveBufferSeconds;
        set => liveBufferSeconds = Math.Clamp(value, 0, MaxLiveBufferSeconds);
    }

    public string? PlaylistPath { get; set; } = AppPaths.PlaylistPath;
    public List<SavedPlaylist> Playlists { get; set; } = [];
    public string? ActivePlaylistId { get; set; }
    public string? EpgPath { get; set; } = AppPaths.EpgPath;
    public List<string> SharedEpgSources { get; set; } = [];
    public string? ChannelName { get; set; }
    public string? ChannelGroup { get; set; }
    public HashSet<FavoriteChannel> Favorites { get; set; } = [];
    public string? SelectedGroup { get; set; }
    public bool FavoritesOnly { get; set; }
    public string Language { get; set; } = "ru";
    public bool ShowVideoClock { get; set; }
    public VideoClockCorner ClockCorner { get; set; }
    public bool AutoRefreshPlaylists { get; set; } = true;
    public List<ArchiveBookmark> ArchiveBookmarks { get; set; } = [];
    public List<RecentView> RecentViews { get; set; } = [];
    public List<ProgrammeTimer> ProgrammeTimers { get; set; } = [];
    public Dictionary<string, ChannelTrackPreferences> TrackPreferences { get; set; } = [];
    public ParentalControlSettings ParentalControl { get; set; } = new();

    public void RememberView(RecentView view)
    {
        RecentViews.RemoveAll(item => item.PlaylistId == view.PlaylistId && item.StreamKey == view.StreamKey && item.Start == view.Start);
        RecentViews.Insert(0, view);
        if (RecentViews.Count > 50) RecentViews.RemoveRange(50, RecentViews.Count - 50);
    }

    public static PlayerSettings Read(string path)
    {
        var settings = File.Exists(path)
            ? JsonSerializer.Deserialize<PlayerSettings>(File.ReadAllText(path)) ?? throw new JsonException()
            : new PlayerSettings();
        settings.Favorites ??= [];
        settings.Playlists ??= [];
        settings.SharedEpgSources ??= [];
        foreach (var playlist in settings.Playlists) playlist.BackupEpgSources ??= [];
        settings.ArchiveBookmarks ??= [];
        settings.RecentViews ??= [];
        settings.ProgrammeTimers ??= [];
        settings.TrackPreferences ??= [];
        settings.ParentalControl ??= new();
        settings.ParentalControl.Groups ??= [];
        settings.ParentalControl.Channels ??= [];
        // Migrate the previously configured playlist without exposing tokens in its name.
        if (settings.Playlists.Count == 0 && !string.IsNullOrWhiteSpace(settings.PlaylistPath))
            settings.Playlists.Add(new SavedPlaylist { Name = Ui.Text("Мой плейлист"), Source = settings.PlaylistPath });
        var active = settings.Playlists.FirstOrDefault(p => p.Id == settings.ActivePlaylistId) ?? settings.Playlists.FirstOrDefault();
        settings.ActivePlaylistId = active?.Id;
        settings.PlaylistPath = active?.Source;
        return settings;
    }

    public void Save(string path)
    {
        // Сначала записываем целый файл, чтобы сбой записи не испортил предыдущие настройки.
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
