using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace IptvPlayer;

// shortcut: одинаковые название и группа имеют общую отметку; при появлении дублей добавить идентификатор провайдера.
public sealed record FavoriteChannel(string Name, string Group);

public enum PlaylistEpgStatus { Unknown, Missing, Connected, Cached, Unavailable }
public sealed record ArchiveBookmark(string StreamKey, DateTimeOffset Start, double Seconds);

public sealed class SavedPlaylist : INotifyPropertyChanged
{
    private PlaylistEpgStatus epgStatus;
    private bool checkingEpg;
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Source { get; set; } = "";
    public PlaylistEpgStatus EpgStatus
    {
        get => epgStatus;
        set
        {
            if (epgStatus == value) return;
            epgStatus = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(EpgStatusText)));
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
    public string EpgStatusText => CheckingEpg ? "Проверяем EPG поставщика…" : EpgStatus switch
    {
        PlaylistEpgStatus.Missing => "Ссылка на EPG поставщика не найдена",
        PlaylistEpgStatus.Connected => "EPG поставщика подключён",
        PlaylistEpgStatus.Cached => "EPG поставщика подключён из сохранённой копии",
        PlaylistEpgStatus.Unavailable => "Ссылка на EPG найдена, источник недоступен",
        _ => "EPG поставщика будет проверен при открытии"
    };
    public event PropertyChangedEventHandler? PropertyChanged;
    public override string ToString() => Name;
}

public sealed class PlayerSettings
{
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
    public string? ChannelName { get; set; }
    public string? ChannelGroup { get; set; }
    public HashSet<FavoriteChannel> Favorites { get; set; } = [];
    public string? SelectedGroup { get; set; }
    public bool FavoritesOnly { get; set; }
    public bool AutoRefreshPlaylists { get; set; } = true;
    public List<ArchiveBookmark> ArchiveBookmarks { get; set; } = [];

    public static PlayerSettings Read(string path)
    {
        var settings = File.Exists(path)
            ? JsonSerializer.Deserialize<PlayerSettings>(File.ReadAllText(path)) ?? throw new JsonException()
            : new PlayerSettings();
        settings.Favorites ??= [];
        settings.Playlists ??= [];
        settings.ArchiveBookmarks ??= [];
        // Migrate the previously configured playlist without exposing tokens in its name.
        if (settings.Playlists.Count == 0 && !string.IsNullOrWhiteSpace(settings.PlaylistPath))
            settings.Playlists.Add(new SavedPlaylist { Name = "Мой плейлист", Source = settings.PlaylistPath });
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
