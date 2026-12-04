namespace Jellyfin.Plugin.SubLoom.Subtitles;

public sealed record NormalizedLanguage(
    string CanonicalCode,
    string DisplayName,
    string FamilyCode,
    bool IsCjk);

public static class LanguageNormalizer
{
    private static readonly Dictionary<string, NormalizedLanguage> KnownLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zh"] = new("zh-Hans", "Simplified Chinese", "zh", true),
        ["chi"] = new("zh-Hans", "Simplified Chinese", "zh", true),
        ["zho"] = new("zh-Hans", "Simplified Chinese", "zh", true),
        ["chs"] = new("zh-Hans", "Simplified Chinese", "zh", true),
        ["zh-cn"] = new("zh-Hans", "Simplified Chinese", "zh", true),
        ["zh-sg"] = new("zh-Hans", "Simplified Chinese", "zh", true),
        ["zh-hans"] = new("zh-Hans", "Simplified Chinese", "zh", true),

        ["cht"] = new("zh-Hant", "Traditional Chinese", "zh", true),
        ["zh-tw"] = new("zh-Hant", "Traditional Chinese", "zh", true),
        ["zh-hk"] = new("zh-Hant", "Traditional Chinese", "zh", true),
        ["zh-mo"] = new("zh-Hant", "Traditional Chinese", "zh", true),
        ["zh-hant"] = new("zh-Hant", "Traditional Chinese", "zh", true),

        ["en"] = new("en", "English", "en", false),
        ["eng"] = new("en", "English", "en", false),
        ["en-us"] = new("en", "English", "en", false),
        ["en-gb"] = new("en", "English", "en", false),

        ["ja"] = new("ja", "Japanese", "ja", true),
        ["jpn"] = new("ja", "Japanese", "ja", true),

        ["ko"] = new("ko", "Korean", "ko", true),
        ["kor"] = new("ko", "Korean", "ko", true),

        ["fr"] = new("fr", "French", "fr", false),
        ["fra"] = new("fr", "French", "fr", false),
        ["fre"] = new("fr", "French", "fr", false),

        ["de"] = new("de", "German", "de", false),
        ["deu"] = new("de", "German", "de", false),
        ["ger"] = new("de", "German", "de", false),

        ["es"] = new("es", "Spanish", "es", false),
        ["spa"] = new("es", "Spanish", "es", false),

        ["ru"] = new("ru", "Russian", "ru", false),
        ["rus"] = new("ru", "Russian", "ru", false),

        ["it"] = new("it", "Italian", "it", false),
        ["ita"] = new("it", "Italian", "it", false),

        ["pt"] = new("pt", "Portuguese", "pt", false),
        ["por"] = new("pt", "Portuguese", "pt", false),
        ["pt-br"] = new("pt-BR", "Brazilian Portuguese", "pt", false),

        ["ar"] = new("ar", "Arabic", "ar", false),
        ["ara"] = new("ar", "Arabic", "ar", false),

        ["th"] = new("th", "Thai", "th", false),
        ["tha"] = new("th", "Thai", "th", false),

        ["vi"] = new("vi", "Vietnamese", "vi", false),
        ["vie"] = new("vi", "Vietnamese", "vi", false)
    };

    public static NormalizedLanguage Normalize(string? rawCode)
    {
        if (string.IsNullOrWhiteSpace(rawCode))
        {
            return new NormalizedLanguage("und", "Unknown", "und", false);
        }

        var cleaned = rawCode.Trim().Replace('_', '-');
        if (KnownLanguages.TryGetValue(cleaned, out var exact))
        {
            return exact;
        }

        var dashIndex = cleaned.IndexOf('-', StringComparison.Ordinal);
        if (dashIndex > 0)
        {
            var prefix = cleaned[..dashIndex];
            if (KnownLanguages.TryGetValue(prefix, out var fallback))
            {
                return fallback;
            }
        }

        var lower = cleaned.ToLowerInvariant();
        return new NormalizedLanguage(lower, lower, lower, false);
    }

    public static bool AreSameFamily(string? first, string? second)
    {
        var left = Normalize(first);
        var right = Normalize(second);
        if (left.FamilyCode == "und" || right.FamilyCode == "und")
        {
            return false;
        }

        return string.Equals(left.FamilyCode, right.FamilyCode, StringComparison.OrdinalIgnoreCase);
    }
}
