using System.Globalization;
using System.IO;
using System.Text.Json;

namespace IptvPlayer;

internal static class Ui
{
    internal sealed record Language(string Code, string Name);
    private sealed record Catalog(string Name, Dictionary<string, string> Strings);
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static IReadOnlyDictionary<string, string> strings = new Dictionary<string, string>();
    public static string ActiveLanguageCode { get; private set; } = "ru";

    public static string LanguagesDirectory => Path.Combine(AppPaths.DataDirectory, "Languages");

    public static IReadOnlyList<Language> Languages() => Languages(LanguagesDirectory);

    internal static IReadOnlyList<Language> Languages(string directory)
    {
        var result = new List<Language> { new("ru", "Русский"), new("en", "English") };
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*.json").OrderBy(path => path))
            {
                var code = Path.GetFileNameWithoutExtension(path);
                if (result.Any(item => string.Equals(item.Code, code, StringComparison.OrdinalIgnoreCase))) continue;
                if (ReadFile(path) is { } catalog && !string.IsNullOrWhiteSpace(catalog.Name) && catalog.Strings is not null)
                    result.Add(new Language(code, catalog.Name));
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return result;
    }

    public static void SetLanguage(string? code) => SetLanguage(code, LanguagesDirectory);

    internal static void SetLanguage(string? code, string directory)
    {
        Catalog? catalog = null;
        var resolvedCode = "ru";
        if (string.Equals(code, "en", StringComparison.OrdinalIgnoreCase))
        {
            using var embedded = typeof(Ui).Assembly.GetManifestResourceStream("IptvPlayer.Localization.en.json");
            if (embedded is not null) catalog = JsonSerializer.Deserialize<Catalog>(embedded, JsonOptions);
            if (catalog?.Strings is not null) resolvedCode = "en";
        }
        else if (!string.Equals(code, "ru", StringComparison.OrdinalIgnoreCase) &&
            Languages(directory).FirstOrDefault(item => string.Equals(item.Code, code, StringComparison.OrdinalIgnoreCase)) is { } language)
        {
            catalog = ReadFile(Path.Combine(directory, language.Code + ".json"));
            if (catalog?.Strings is not null) resolvedCode = language.Code;
        }
        strings = catalog?.Strings ?? new Dictionary<string, string>();
        ActiveLanguageCode = resolvedCode;
    }

    public static bool NeedsRestart(string code) =>
        !string.Equals(code, ActiveLanguageCode, StringComparison.OrdinalIgnoreCase);

    public static string Text(string source) =>
        strings.TryGetValue(source, out var translation) && !string.IsNullOrWhiteSpace(translation) ? translation : source;

    public static string Format(FormattableString source)
    {
        try { return string.Format(CultureInfo.CurrentCulture, Text(source.Format), source.GetArguments()); }
        catch (FormatException) { return source.ToString(CultureInfo.CurrentCulture); }
    }

    private static Catalog? ReadFile(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize<Catalog>(stream, JsonOptions);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (JsonException) { return null; }
    }
}
