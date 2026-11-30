using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

namespace IptvPlayer;

public enum GuideSource { Main, Provider, PlaylistBackup, Israel, Regional, Bcu, Iptvx, Tvteam, Default }
public sealed record Programme(DateTimeOffset Start, DateTimeOffset Stop, string Title)
{
    public double SeekPosition(double positionSeconds, double deltaSeconds, DateTimeOffset now) =>
        Math.Clamp(positionSeconds + deltaSeconds, 0, Math.Max(0, ((Stop < now ? Stop : now) - Start).TotalSeconds - 1));
    public bool IsCurrent => Start <= DateTimeOffset.UtcNow && Stop > DateTimeOffset.UtcNow;
    public string TimeRange => $"{Start.ToLocalTime():dd.MM} / {Start.ToLocalTime():HH:mm} — {Stop.ToLocalTime():HH:mm}";
    public string Duration
    {
        get
        {
            var minutes = (int)(Stop - Start).TotalMinutes;
            return minutes < 60 ? Ui.Format($"{minutes} мин") : minutes % 60 == 0 ? Ui.Format($"{minutes / 60} ч") : Ui.Format($"{minutes / 60} ч {minutes % 60} мин");
        }
    }
    public double Progress => Stop <= Start ? 0 : Math.Clamp((DateTimeOffset.UtcNow - Start).TotalSeconds / (Stop - Start).TotalSeconds * 100, 0, 100);
    public string Display => $"{Start.ToLocalTime():dd.MM HH:mm}–{Stop.ToLocalTime():HH:mm}  {Title}";
}

public sealed class Epg
{
    private readonly Dictionary<string, List<Programme>> programmes = new(StringComparer.Ordinal);
    private readonly HashSet<string> ids = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> names = new(StringComparer.OrdinalIgnoreCase);

    public static Epg Read(string path)
    {
        using var file = File.OpenRead(path);
        using Stream stream = path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
            ? new GZipStream(file, CompressionMode.Decompress) : file;
        return Parse(stream);
    }

    public static Epg Parse(Stream stream)
    {
        var epg = new Epg();
        // XMLTV может объявлять DTD; внешние ресурсы никогда не загружаем.
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element || reader.Name is not ("channel" or "programme")) continue;
            using var subtree = reader.ReadSubtree();
            var element = XElement.Load(subtree);
            if (element.Name == "channel")
            {
                var id = (string?)element.Attribute("id");
                if (string.IsNullOrWhiteSpace(id)) continue;
                epg.ids.Add(id);
                foreach (var name in element.Elements("display-name"))
                {
                    var key = name.Value.Trim();
                    if (key.Length == 0) continue;
                    if (!epg.names.TryGetValue(key, out var matches)) epg.names[key] = matches = [];
                    matches.Add(id);
                }
            }
            else
            {
                var id = (string?)element.Attribute("channel");
                if (string.IsNullOrWhiteSpace(id) || !TryTime((string?)element.Attribute("start"), out var start) ||
                    !TryTime((string?)element.Attribute("stop"), out var stop) || stop <= start) continue;
                epg.ids.Add(id);
                if (IsPlaceholderTitle((string?)element.Element("title"))) continue;
                if (!epg.programmes.TryGetValue(id, out var list)) epg.programmes[id] = list = [];
                list.Add(new Programme(start, stop, (string?)element.Element("title") ?? Ui.Text("Без названия")));
            }
        }
        foreach (var list in epg.programmes.Values)
        {
            var seen = new HashSet<Programme>();
            list.RemoveAll(programme => !seen.Add(programme));
            list.Sort((a, b) => a.Start.CompareTo(b.Start));
        }
        return epg;
    }

    private readonly Dictionary<(string Name, string Group), string> israelMatches = [];

    public void AddIsrael(Epg guide, IEnumerable<Channel> channels)
    {
        israelMatches.Clear();
        foreach (var channel in channels)
        {
            var id = IsraelChannelId(channel);
            if (id is null || !guide.programmes.TryGetValue(id, out var schedule)) continue;
            var key = "israel:" + id;
            programmes[key] = schedule;
            ids.Add(key);
            israelMatches[(channel.Name, channel.Group)] = key;
        }
    }

    public static string? IsraelChannelId(Channel channel)
    {
        if (channel.Group != "ישראלי" && !channel.Name.EndsWith(" IL", StringComparison.OrdinalIgnoreCase)) return null;
        var name = System.Text.RegularExpressions.Regex.Replace(channel.Name,
            @"\s+(?:(?:FHD|UHD|HD|SD|4K)\s+)?IL$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (israelAliases.TryGetValue(name, out var id)) return id;
        return name.Replace(" ", "") + ".il";
    }

    private static readonly Dictionary<string, string> israelAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Keshet 12"] = "קשת.il", ["Reshet 13"] = "רשת.il",
        ["Channel 9"] = "ישראלפלוס.il", ["Channel 11"] = "כאן11.il",
        ["Channel 14"] = "ערוץ14.il", ["Channel 24"] = "ערוץ24החדש.il",
        ["Channel 98"] = "ערוץ98.il", ["Kan Educational"] = "ערוץ23חינוכית.il",
        ["Makan 33"] = "מכאן.il", ["Knesset Channel"] = "ערוץהכנסת.il",
        ["Hop!"] = "הופ!.il", ["Baby TV"] = "בייבי.il", ["Luli"] = "HOTLuli.il",
        ["Disney Channel"] = "דיסניHD.il", ["WIZ"] = "ערוץWiZ.il",
        ["Hidabrut"] = "ערוץהידברות.il", ["Home Plus"] = "בית+.il",
        ["Good Life"] = "החייםהטובים.il", ["Health"] = "ערוץבריאות.il",
        ["Food Network"] = "ערוץהאוכל.il", ["Yam Tichoni"] = "יםתיכוני.il",
        ["Yam Tichoni+"] = "הערוץהיםתיכוני+.il", ["Viva Telenovelas"] = "ויוה.il",
        ["Turkish Dramas Plus"] = "ערוץהדרמותהטורקיות+.il",
        ["Turkish Dramas 2"] = "ערוץהדרמותהטורקיות2.il",
        ["Turkish Dramas 3"] = "ערוץהדרמותהטורקיות3.il",
        ["History"] = "היסטוריהHD.il", ["Discovery Channel"] = "דיסקבריHD.il",
        ["National Geographic Wild"] = "NGWILD.il", ["One"] = "ONE.il", ["One 2"] = "ONE2.il",
        ["5Sport"] = "5sportHD.il", ["5Sport Live"] = "5LIVEHD.il",
        ["5Sport Gold"] = "5GOLD.il", ["5Sport Stars"] = "5STARS.il",
        ["5Sport Plus"] = "5PLUSHD.il", ["Sport 1"] = "ספורט1HD.il",
        ["Sport 2"] = "ספורט2HD.il", ["Sport 3"] = "ספורט3HD.il", ["Sport 4"] = "ספורט4HD.il",
        ["Yes Israeli"] = "yesקולנועישראלי.il", ["Yes Docu"] = "yesדוקו.il",
        ["Yes TV Drama"] = "yesTVDRAMA.il", ["Yes TV Comedy"] = "yesTVCOMEDY.il",
        ["Yes TV Action"] = "yesTVACTION.il", ["Yes Movies Drama"] = "yesMOVIESDRAMA.il",
        ["Yes Movies Comedy"] = "yesMOVIESCOMEDY.il", ["Yes Movies Action"] = "yesMOVIESACTION.il",
        ["Yes Movies Kids"] = "yesMOVIESKIDS.il", ["HOT Comedy"] = "HOTComedyCentral.il",
        ["HOT Bidur"] = "HOTEntertainment.il", ["Style Channel"] = "ערוץהסטייל.il",
        ["Design Channel"] = "ערוץהעיצוב.il", ["Humor Channel"] = "ערוץההומור.il",
        ["Reality Channel"] = "ערוץהריאליטי.il", ["Game Show Channel"] = "ערוץהשעשועונים.il",
        ["Vacation Channel"] = "ערוץהנופש.il", ["Ego Channel"] = "ערוץאגו.il",
        ["TeenNick"] = "Teennick.il", ["Zee TV"] = "ZEETV.il"
    };

    private readonly Dictionary<(string Name, string Group), string> regionalMatches = [];
    private readonly Dictionary<(string Name, string Group), string> iptvxMatches = [];
    private readonly Dictionary<(string Name, string Group), string> tvteamMatches = [];

    public void AddRegional(Epg guide, IEnumerable<Channel> channels, string source = "regional")
    {
        var target = source switch { "iptvx" => iptvxMatches, "tvteam" => tvteamMatches, _ => regionalMatches };
        target.Clear();
        var exact = new Dictionary<(string Region, string Name), HashSet<string>>();
        var relaxed = new Dictionary<(string Region, string Name), HashSet<string>>();
        var russian = new Dictionary<(string Region, string Name), HashSet<string>>();
        var regions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, matches) in guide.names)
        {
            var prefix = System.Text.RegularExpressions.Regex.Match(name, @"^([A-Z]{2})\s*[-:]\s*(.+)$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            string region, label;
            if (prefix.Success)
            {
                region = prefix.Groups[1].Value.ToUpperInvariant();
                label = prefix.Groups[2].Value;
            }
            else
            {
                var suffix = System.Text.RegularExpressions.Regex.Match(name, @"^(.*?)\s*\[([A-Z]{2})\]\s*$",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (!suffix.Success) continue;
                label = suffix.Groups[1].Value;
                region = suffix.Groups[2].Value.ToUpperInvariant();
            }
            if (region is "HD" or "SD") continue;
            regions.Add(region);
            void Add(Dictionary<(string, string), HashSet<string>> index, string key)
            {
                if (!index.TryGetValue((region, key), out var values)) index[(region, key)] = values = [];
                values.UnionWith(matches);
            }
            Add(exact, RegionalName(label, false));
            Add(relaxed, RegionalName(label, true));
            if (region == "IL" && label.EndsWith(" (ru)", StringComparison.OrdinalIgnoreCase))
                Add(russian, RegionalName(label[..^5], true));
        }
        foreach (var channel in channels)
        {
            var name = channel.Name;
            regionalGroups.TryGetValue(channel.Group, out var region);
            var suffix = System.Text.RegularExpressions.Regex.Match(name, @"(?:\s+(?<country>[A-Z]{2})|\s*\[(?<country>[A-Z]{2})\])$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (suffix.Success && regions.Contains(suffix.Groups["country"].Value))
            {
                region = suffix.Groups["country"].Value.ToUpperInvariant();
                name = name[..suffix.Index];
            }
            if (region is null && System.Text.RegularExpressions.Regex.IsMatch(name, @"[А-Яа-яЁё]")) region = "RU";
            string? id = source == "regional" ? null : guide.Match(channel);
            if (region == "IL")
            {
                var baseName = System.Text.RegularExpressions.Regex.Replace(name, @"\s+(?:FHD|UHD|HD|SD|4K)$", "",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                var number = baseName.ToLowerInvariant() switch
                {
                    "channel 9" => "9", "channel 11" => "11", "keshet 12" => "12", "reshet 13" => "13", _ => null
                };
                if (number is not null)
                {
                    var alias = source == "iptvx" && number == "9" ? "9 канал" : "Channel " + number;
                    exact.TryGetValue((region, RegionalName(alias, false)), out var aliases);
                    if (aliases?.Count != 1) relaxed.TryGetValue((region, RegionalName(alias, true)), out aliases);
                    if (aliases?.Count == 1) id = aliases.Single();
                }
            }
            if (id is null && region is not null)
            {
                exact.TryGetValue((region, RegionalName(name, false)), out var matches);
                if (matches?.Count != 1) relaxed.TryGetValue((region, RegionalName(name, true)), out matches);
                if (matches?.Count == 1) id = matches.Single();
            }
            if (region == "IL" && russian.TryGetValue((region, RegionalName(name, true)), out var variants) &&
                variants.Count == 1 && guide.HasRussianSchedule(variants.Single())) id = variants.Single();
            if (id is null || !guide.programmes.TryGetValue(id, out var schedule)) continue;
            var key = source + ":" + id;
            programmes[key] = schedule;
            ids.Add(key);
            target[(channel.Name, channel.Group)] = key;
        }
    }

    private static string RegionalName(string name, bool removeQuality)
    {
        if (removeQuality) name = System.Text.RegularExpressions.Regex.Replace(name, @"\b(?:FHD|UHD|HD|SD|4K|HEVC)\b", "",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return System.Text.RegularExpressions.Regex.Replace(name.ToLowerInvariant().Replace('ё', 'е'), @"[^\p{L}\p{Nd}+]+", "");
    }

    private static readonly Dictionary<string, string> regionalGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        ["USA"] = "US", ["türk"] = "TR", ["moldovenească"] = "MD", ["українські"] = "UA",
        ["ישראלי"] = "IL", ["o'zbek"] = "UZ", ["azərbaycan"] = "AZ", ["Հայկական"] = "AM",
        ["ქართული"] = "GE", ["қазақстан"] = "KZ", ["точик"] = "TJ"
    };

    private readonly Dictionary<(string Name, string Group), string> bcuMatches = [];
    private readonly Dictionary<(string Name, string Group), string> defaultMatches = [];
    private readonly Dictionary<Channel, string> playlistMatches = [];
    private readonly Dictionary<Channel, string> playlistBackupMatches = [];

    public void SetPlaylistGuide(Epg? guide, IEnumerable<Channel> channels, bool backup = false)
    {
        var matches = backup ? playlistBackupMatches : playlistMatches;
        foreach (var key in matches.Values) programmes.Remove(key);
        matches.Clear();
        if (guide is null) return;
        foreach (var channel in channels)
        {
            var id = guide.Match(channel);
            if (id is null || !guide.programmes.TryGetValue(id, out var schedule)) continue;
            var key = (backup ? "playlist-backup:" : "playlist:") + id;
            programmes[key] = schedule;
            matches[channel] = key;
        }
    }

    public void AddBcu(Epg guide, IEnumerable<Channel> channels) =>
        AddMatchedGuide(guide, channels, bcuMatches, "bcu:");

    public void AddDefault(Epg guide, IEnumerable<Channel> channels) =>
        AddMatchedGuide(guide, channels, defaultMatches, "default:");

    private void AddMatchedGuide(Epg guide, IEnumerable<Channel> channels,
        Dictionary<(string Name, string Group), string> matches, string prefix)
    {
        matches.Clear();
        foreach (var channel in channels)
        {
            var id = guide.Match(channel);
            if (id is null || !guide.programmes.TryGetValue(id, out var schedule)) continue;
            var key = prefix + id;
            programmes[key] = schedule;
            ids.Add(key);
            matches[(channel.Name, channel.Group)] = key;
        }
    }

    public string? Match(Channel channel) => MatchDetails(channel)?.Id;

    public (string Id, GuideSource Source)? MatchDetails(Channel channel)
    {
        if (playlistMatches.TryGetValue(channel, out var playlistId) && Upcoming(playlistId).Any()) return (playlistId, GuideSource.Provider);
        if (playlistBackupMatches.TryGetValue(channel, out var backupId) && Upcoming(backupId).Any()) return (backupId, GuideSource.PlaylistBackup);
        if (IsraelChannelId(channel) is not null)
            foreach (var (matches, source) in new[] { (iptvxMatches, GuideSource.Iptvx), (tvteamMatches, GuideSource.Tvteam) })
                if (matches.TryGetValue((channel.Name, channel.Group), out var russianId) && HasRussianSchedule(russianId)) return (russianId, source);
        if (israelMatches.TryGetValue((channel.Name, channel.Group), out var israelId) && Upcoming(israelId).Any()) return (israelId, GuideSource.Israel);
        string? primary = null;
        if (channel.TvgId.Length > 0 && ids.Contains(channel.TvgId)) primary = channel.TvgId;
        else
            foreach (var name in new[] { channel.TvgName, channel.Name })
                if (names.TryGetValue(name.Trim(), out var matches) && matches.Count == 1) { primary = matches.First(); break; }
        if (primary is not null && Upcoming(primary).Any()) return (primary, GuideSource.Main);
        if (regionalMatches.TryGetValue((channel.Name, channel.Group), out var regionalId) && Upcoming(regionalId).Any()) return (regionalId, GuideSource.Regional);
        if (bcuMatches.TryGetValue((channel.Name, channel.Group), out var bcuId) && Upcoming(bcuId).Any()) return (bcuId, GuideSource.Bcu);
        if (iptvxMatches.TryGetValue((channel.Name, channel.Group), out var iptvxId) && Upcoming(iptvxId).Any()) return (iptvxId, GuideSource.Iptvx);
        if (tvteamMatches.TryGetValue((channel.Name, channel.Group), out var tvteamId) && Upcoming(tvteamId).Any()) return (tvteamId, GuideSource.Tvteam);
        if (defaultMatches.TryGetValue((channel.Name, channel.Group), out var defaultId) && Upcoming(defaultId).Any()) return (defaultId, GuideSource.Default);
        return primary is null ? null : (primary, GuideSource.Main);
    }

    public bool HasRussianSchedule(string id)
    {
        var upcoming = Upcoming(id).ToList();
        return upcoming.Any(p => System.Text.RegularExpressions.Regex.IsMatch(p.Title, @"[А-Яа-яЁё]") && p.Title != Ui.Text("Без названия")) &&
            upcoming.All(p => !System.Text.RegularExpressions.Regex.IsMatch(p.Title, @"[֐-׿ієїґІЄЇҐ]"));
    }

    public IEnumerable<Programme> Archive(string id, Channel channel, DateTime date, DateTimeOffset now) =>
        programmes.TryGetValue(id, out var list)
            ? list.Where(p => p.Start.ToLocalTime().Date == date.Date && channel.CanReplay(p, now)) : [];

    public IReadOnlyList<Programme> Schedule(string id) => programmes.TryGetValue(id, out var list) ? list : [];

    public IReadOnlyList<Programme>? PlaylistSchedule(Channel channel, bool backup)
    {
        var matches = backup ? playlistBackupMatches : playlistMatches;
        return matches.TryGetValue(channel, out var id) ? Schedule(id) : null;
    }

    public IEnumerable<Programme> Upcoming(string id) =>
        Schedule(id).Where(p => p.Stop > DateTimeOffset.UtcNow).Take(30);

    public static bool IsPlaceholderTitle(string? title) =>
        string.Equals(title?.Trim(), "No Data", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(title?.Trim(), "Программа не найдена", StringComparison.OrdinalIgnoreCase);

    public static bool TryTime(string? value, out DateTimeOffset time)
    {
        time = default;
        if (value is null) return false;
        var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 1 or > 2 || parts[0].Length != 14) return false;
        var offset = parts.Length == 1 ? "+0000" : parts[1];
        if (offset.Length != 5 || offset[0] is not ('+' or '-')) return false;
        return DateTimeOffset.TryParseExact(parts[0] + " " + offset.Insert(3, ":"),
            "yyyyMMddHHmmss zzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
    }
}
