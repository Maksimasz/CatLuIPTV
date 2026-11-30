using System.IO;
using System.ComponentModel;
using System.Text.RegularExpressions;

namespace IptvPlayer;

public sealed class Channel : INotifyPropertyChanged
{
    public required string Name { get; init; }
    public required Uri Stream { get; init; }
    public int ArchiveDays { get; init; }
    public bool FlussonicArchive { get; init; }
    public bool HasArchive => ArchiveDays > 0 && Stream.Scheme is "http" or "https";

    public bool CanReplay(Programme programme, DateTimeOffset now) => HasArchive &&
        programme.Start >= now.AddDays(-ArchiveDays) && programme.Start < now && programme.Stop > programme.Start;

    public Uri ArchiveStream(Programme programme, DateTimeOffset now)
    {
        if (!CanReplay(programme, now)) throw new InvalidOperationException(Ui.Text("Передача недоступна в архиве."));
        var builder = new UriBuilder(Stream);
        if (FlussonicArchive)
        {
            var slash = Stream.AbsolutePath.LastIndexOf('/');
            var file = Stream.AbsolutePath[(slash + 1)..];
            var start = programme.Start.ToUnixTimeSeconds();
            var archiveFile = $"timeshift_abs-{start}.ts";
            if (file.Equals("index.m3u8", StringComparison.OrdinalIgnoreCase))
            {
                // A bounded HLS playlist starts at the selected programme instead of playing near the timeshift live edge.
                var duration = Math.Max(1, programme.Stop.ToUnixTimeSeconds() - start);
                archiveFile = $"archive-{start}-{duration}.m3u8";
            }
            else if (file.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
            {
                var offset = Math.Max(1, now.ToUnixTimeSeconds() - start);
                archiveFile = $"{file[..^5]}-timeshift_rel-{offset}.m3u8";
            }
            builder.Path = Stream.AbsolutePath[..(slash + 1)] + archiveFile;
            return builder.Uri;
        }
        // tvg-rec playlists use the OTT utc/lutc archive protocol.
        var query = builder.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(part => !new[] { "utc", "lutc" }.Contains(part.Split('=')[0], StringComparer.OrdinalIgnoreCase));
        builder.Query = string.Join("&", query.Append($"utc={programme.Start.ToUnixTimeSeconds()}&lutc={now.ToUnixTimeSeconds()}"));
        return builder.Uri;
    }
    public string TvgId { get; init; } = "";
    public string TvgName { get; init; } = "";
    public string TvgCountry { get; init; } = "";
    public string TvgLanguage { get; init; } = "";
    public string Group { get; init; } = "";
    public string PlaylistName { get; set; } = "";
    private bool favorite;
    public bool IsFavorite
    {
        get => favorite;
        set
        {
            if (favorite == value) return;
            favorite = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FavoriteGlyph)));
        }
    }
    public string FavoriteGlyph => IsFavorite ? "★" : "☆";
    public string GroupDisplay => Group.Length == 0 ? Ui.Text("Без группы") : Group;
    public event PropertyChangedEventHandler? PropertyChanged;
    // Не включаем адрес с возможными токенами в диагностическое представление.
    public override string ToString() => Name;
}

public sealed record PlaylistData(List<Channel> Channels, string? EpgUrl);

public static class Playlist
{
    public static int MatchAlternative(Channel current, Channel candidate)
    {
        if (current.Stream == candidate.Stream) return 0;
        static string Normalize(string value) => Regex.Replace(value.Trim(), @"\s+", " ").ToUpperInvariant();
        static string Name(string value) => Regex.Replace(Normalize(value), @"\b(?:FHD|UHD|HD|SD|4K|1080P|720P)\b", " ").Trim();
        static string Region(Channel channel) => Normalize(channel.TvgCountry.Length > 0 ? channel.TvgCountry :
            Regex.Match(channel.Name, @"\[([A-Za-z]{2})\]\s*$").Groups[1].Value);
        static bool Conflict(string left, string right) => left.Length > 0 && right.Length > 0 && left != right;
        var currentRegion = Region(current);
        var candidateRegion = Region(candidate);
        var currentLanguage = Normalize(current.TvgLanguage);
        var candidateLanguage = Normalize(candidate.TvgLanguage);
        if (Conflict(currentRegion, candidateRegion) || Conflict(currentLanguage, candidateLanguage)) return 0;

        var currentName = Normalize(Name(current.Name));
        var candidateName = Normalize(Name(candidate.Name));
        var nameMatches = currentName.Length > 0 && currentName == candidateName;
        var epgName = Normalize(Name(current.TvgName));
        if (!nameMatches && (epgName.Length == 0 || epgName != Normalize(Name(candidate.TvgName)))) return 0;
        var samePlaylistGroup = current.PlaylistName.Length > 0 && current.PlaylistName == candidate.PlaylistName &&
            string.Equals(current.Group, candidate.Group, StringComparison.OrdinalIgnoreCase);
        return nameMatches && current.TvgId.Trim().Length > 0 &&
            string.Equals(current.TvgId.Trim(), candidate.TvgId.Trim(), StringComparison.OrdinalIgnoreCase) &&
            currentRegion == candidateRegion && currentLanguage == candidateLanguage &&
            (samePlaylistGroup || (currentRegion.Length > 0 && currentLanguage.Length > 0)) ? 2 : 1;
    }

    public static List<Channel> Filter(IEnumerable<Channel> channels, string query, string? group, bool favoritesOnly) =>
        channels.Where(c => (favoritesOnly || group is null || string.Equals(c.Group, group, StringComparison.OrdinalIgnoreCase)) &&
            (!favoritesOnly || c.IsFavorite) &&
            (c.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || c.Group.Contains(query, StringComparison.OrdinalIgnoreCase))).ToList();

    public static List<Channel> Read(string path) => ReadDocument(path).Channels;
    public static PlaylistData ReadDocument(string path) => ParseDocument(File.ReadLines(path));

    public static List<Channel> Parse(IEnumerable<string> lines) => ParseDocument(lines).Channels;

    public static PlaylistData ParseDocument(IEnumerable<string> lines)
    {
        var result = new List<Channel>();
        string? epgUrl = null;
        string? info = null;
        string group = "";
        foreach (var raw in lines)
        {
            var line = raw.Trim().TrimStart('\uFEFF');
            if (epgUrl is null && line.Length > 7 && char.IsWhiteSpace(line[7]) &&
                line.StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase))
            {
                epgUrl = Regex.Matches(line, "(?:^|\\s)(?:x-tvg-url|url-tvg|tvg-url)\\s*=\\s*([\"'])(.*?)\\1", RegexOptions.IgnoreCase)
                    .SelectMany(attribute => attribute.Groups[2].Value.Split(',', StringSplitOptions.TrimEntries))
                    .FirstOrDefault(value => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https");
            }
            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase)) { info = line; group = ""; continue; }
            if (info is not null && line.StartsWith("#EXTGRP:", StringComparison.OrdinalIgnoreCase))
            {
                group = line[8..].Trim();
                continue;
            }
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (info is null) continue;
            if (Uri.TryCreate(line, UriKind.Absolute, out var uri) &&
                uri.Scheme is "http" or "https" or "udp" or "rtp" or "rtsp")
            {
                // Запятая внутри кавычек атрибута не отделяет название.
                bool quoted = false;
                int comma = -1;
                for (int i = 0; i < info.Length; i++)
                {
                    if (info[i] == '"') quoted = !quoted;
                    if (info[i] == ',' && !quoted) { comma = i; break; }
                }
                string Attr(string name) => Regex.Match(info[..(comma < 0 ? info.Length : comma)],
                    "(?:^|\\s)" + name + "=\"([^\"]*)\"", RegexOptions.IgnoreCase).Groups[1].Value;
                var name = comma >= 0 ? info[(comma + 1)..].Trim() : Attr("tvg-name");
                var flussonic = Attr("catchup").Trim().ToLowerInvariant() is "fs" or "flussonic" or "flussonic-hls" or "flussonic-ts";
                var archiveDays = int.TryParse(Attr(flussonic ? "catchup-days" : "tvg-rec"), out var days) ? Math.Clamp(days, 0, 365) : 0;
                result.Add(new Channel { Name = string.IsNullOrWhiteSpace(name) ? Ui.Text("Канал без названия") : name,
                    Stream = uri, ArchiveDays = archiveDays, FlussonicArchive = flussonic, TvgId = Attr("tvg-id"), TvgName = Attr("tvg-name"),
                    TvgCountry = Attr("tvg-country"), TvgLanguage = Attr("tvg-language"),
                    Group = string.IsNullOrWhiteSpace(Attr("group-title")) ? group : Attr("group-title").Trim() });
            }
            info = null;
        }
        return new PlaylistData(result, epgUrl);
    }
}
