namespace Jellyfin.Plugin.SubLoom.Subtitles;

public static class SubtitlePostProcessor
{
    public static string CleanTranslatedText(string text, NormalizedLanguage targetLanguage)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var lines = text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (lines.Length == 0)
        {
            return string.Empty;
        }

        for (var i = 0; i < lines.Length; i++)
        {
            lines[i] = targetLanguage.IsCjk
                ? StripTrailingCjkPeriod(lines[i])
                : lines[i].Trim();
        }

        return string.Join("\n", lines);
    }

    public static IReadOnlyList<int> FindUntranslatedCueIndices(
        IReadOnlyList<BilingualCue> cues,
        NormalizedLanguage sourceLanguage,
        NormalizedLanguage targetLanguage)
    {
        if (LanguageNormalizer.AreSameFamily(sourceLanguage.CanonicalCode, targetLanguage.CanonicalCode))
        {
            return Array.Empty<int>();
        }

        var suspect = new List<int>();
        foreach (var cue in cues)
        {
            var src = cue.SourceText.Trim();
            var dst = cue.TranslatedText.Trim();

            if (string.IsNullOrWhiteSpace(dst))
            {
                suspect.Add(cue.Index);
                continue;
            }

            if (string.Equals(src, dst, StringComparison.OrdinalIgnoreCase) &&
                src.Length >= 8 &&
                src.Any(char.IsLetter) &&
                src.Contains(' ', StringComparison.Ordinal))
            {
                suspect.Add(cue.Index);
            }
        }

        return suspect;
    }

    private static string StripTrailingCjkPeriod(string line)
    {
        var trimmed = line.Trim();
        while (trimmed.EndsWith('。') && !trimmed.EndsWith("。。", StringComparison.Ordinal))
        {
            trimmed = trimmed[..^1].TrimEnd();
        }

        return trimmed;
    }
}
