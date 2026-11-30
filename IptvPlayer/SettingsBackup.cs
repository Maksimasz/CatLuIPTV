using System.IO;
using System.Text.Json;

namespace IptvPlayer;

internal sealed class SettingsBackup
{
    private const string FormatName = "CatLuIPTV.Settings";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public string? Format { get; init; }
    public int Version { get; init; }
    public List<SavedPlaylist> Playlists { get; init; } = [];
    public string? ActivePlaylistId { get; init; }
    public string? EpgPath { get; init; }
    public List<string> SharedEpgSources { get; init; } = [];
    public HashSet<FavoriteChannel> Favorites { get; init; } = [];
    public Dictionary<string, ChannelTrackPreferences> TrackPreferences { get; init; } = [];
    public int LiveBufferSeconds { get; init; }
    public bool ShowVideoClock { get; init; }
    public VideoClockCorner ClockCorner { get; init; }
    public string Language { get; init; } = "ru";
    public bool AutoRefreshPlaylists { get; init; } = true;
    public string? SelectedGroup { get; init; }
    public bool FavoritesOnly { get; init; }

    public static SettingsBackup Create(PlayerSettings settings, bool includeUrls)
    {
        string? Keep(string? source) => string.IsNullOrWhiteSpace(source) || (!includeUrls &&
            Uri.TryCreate(source.Trim(), UriKind.Absolute, out var uri) && !uri.IsFile) ? null : source;
        List<string> Sources(IEnumerable<string> sources) => sources.Select(Keep).OfType<string>().Distinct().ToList();
        return new SettingsBackup
        {
            Format = FormatName, Version = 1,
            Playlists = settings.Playlists.Select(playlist => new SavedPlaylist
            {
                Id = playlist.Id, Name = playlist.Name, Source = Keep(playlist.Source) ?? "",
                BackupEpgSource = Keep(playlist.BackupEpgSource), BackupEpgSources = Sources(playlist.BackupEpgSources)
            }).ToList(),
            ActivePlaylistId = settings.ActivePlaylistId, EpgPath = Keep(settings.EpgPath),
            SharedEpgSources = Sources(settings.SharedEpgSources), Favorites = [.. settings.Favorites],
            TrackPreferences = new(settings.TrackPreferences), LiveBufferSeconds = settings.LiveBufferSeconds,
            ShowVideoClock = settings.ShowVideoClock, ClockCorner = settings.ClockCorner, Language = settings.Language,
            AutoRefreshPlaylists = settings.AutoRefreshPlaylists, SelectedGroup = settings.SelectedGroup, FavoritesOnly = settings.FavoritesOnly
        };
    }

    public static SettingsBackup Read(string path)
    {
        using var file = File.OpenRead(path);
        var backup = JsonSerializer.Deserialize<SettingsBackup>(file, JsonOptions);
        if (backup?.Format != FormatName || backup.Version != 1 || backup.Playlists is null ||
            backup.SharedEpgSources is null || backup.Favorites is null || backup.TrackPreferences is null)
            throw new InvalidDataException();
        return backup;
    }

    public void Save(string path)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public PlayerSettings Merge(PlayerSettings current)
    {
        var result = current.CopyForImport();
        result.Playlists = [.. current.Playlists];
        foreach (var incoming in Playlists)
        {
            if (incoming is null || string.IsNullOrWhiteSpace(incoming.Id) || string.IsNullOrWhiteSpace(incoming.Name)) continue;
            var index = result.Playlists.FindIndex(playlist => playlist.Id == incoming.Id);
            var existing = index < 0 ? null : result.Playlists[index];
            var source = string.IsNullOrWhiteSpace(incoming.Source) ? existing?.Source : incoming.Source;
            if (string.IsNullOrWhiteSpace(source)) continue;
            var merged = new SavedPlaylist
            {
                Id = incoming.Id, Name = incoming.Name, Source = source,
                BackupEpgSource = incoming.BackupEpgSource ?? existing?.BackupEpgSource,
                BackupEpgSources = (existing?.BackupEpgSources ?? []).Concat(incoming.BackupEpgSources ?? [])
                    .Where(address => !string.IsNullOrWhiteSpace(address)).Distinct().ToList()
            };
            if (index < 0) result.Playlists.Add(merged);
            else result.Playlists[index] = merged;
        }
        var active = result.Playlists.FirstOrDefault(playlist => playlist.Id == current.ActivePlaylistId);
        if (active is null || (!File.Exists(active.Source) &&
            !(Uri.TryCreate(active.Source, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")))
            active = result.Playlists.FirstOrDefault(playlist => playlist.Id == ActivePlaylistId) ?? active ?? result.Playlists.FirstOrDefault();
        result.ActivePlaylistId = active?.Id;
        result.PlaylistPath = active?.Source;
        result.EpgPath = EpgPath ?? current.EpgPath;
        result.SharedEpgSources = current.SharedEpgSources.Concat(SharedEpgSources)
            .Where(source => !string.IsNullOrWhiteSpace(source)).Distinct().ToList();
        result.Favorites = [.. current.Favorites, .. Favorites.Where(item => item is not null)];
        result.TrackPreferences = new(current.TrackPreferences);
        foreach (var (key, preference) in TrackPreferences)
            if (preference is not null) result.TrackPreferences[key] = preference;
        result.LiveBufferSeconds = LiveBufferSeconds;
        result.ShowVideoClock = ShowVideoClock;
        result.ClockCorner = Enum.IsDefined(ClockCorner) ? ClockCorner : VideoClockCorner.TopRight;
        result.Language = Ui.Languages().Any(language => language.Code == Language) ? Language : current.Language;
        result.AutoRefreshPlaylists = AutoRefreshPlaylists;
        result.SelectedGroup = SelectedGroup;
        result.FavoritesOnly = FavoritesOnly;
        return result;
    }
}
