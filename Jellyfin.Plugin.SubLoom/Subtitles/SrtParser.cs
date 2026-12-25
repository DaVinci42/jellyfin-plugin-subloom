using System.Globalization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.SubLoom.Subtitles;

public static partial class SrtParser
{
    [GeneratedRegex(@"^(?<start>\d{1,2}:\d{2}:\d{2}[,\.]\d{1,3})\s*-->\s*(?<end>\d{1,2}:\d{2}:\d{2}[,\.]\d{1,3})")]
    private static partial Regex TimestampLineRegex();

    [GeneratedRegex(@"<[^>]+>|\{\\[^}]+\}")]
    private static partial Regex InlineMarkupRegex();

    [GeneratedRegex(@"\n{2,}")]
    private static partial Regex BlockSplitRegex();

    public static IReadOnlyList<SubtitleCue> Parse(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return Array.Empty<SubtitleCue>();
        }

        var normalized = content.TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var blocks = BlockSplitRegex().Split(normalized);
        var cues = new List<SubtitleCue>();

        foreach (var rawBlock in blocks)
        {
            var lines = rawBlock
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            if (lines.Length < 2)
            {
                continue;
            }

            var timeLineIndex = -1;
            Match? timeMatch = null;
            for (var i = 0; i < Math.Min(lines.Length, 2); i++)
            {
                var candidate = TimestampLineRegex().Match(lines[i]);
                if (candidate.Success)
                {
                    timeLineIndex = i;
                    timeMatch = candidate;
                    break;
                }
            }

            if (timeMatch is null || timeLineIndex + 1 >= lines.Length)
            {
                continue;
            }

            if (!TimeSpan.TryParse(timeMatch.Groups["start"].Value.Replace(',', '.'), CultureInfo.InvariantCulture, out var start) ||
                !TimeSpan.TryParse(timeMatch.Groups["end"].Value.Replace(',', '.'), CultureInfo.InvariantCulture, out var end))
            {
                continue;
            }

            var textLines = lines
                .Skip(timeLineIndex + 1)
                .Select(CleanTextLine)
                .Where(static line => !string.IsNullOrWhiteSpace(line))
                .ToArray();

            if (textLines.Length == 0)
            {
                continue;
            }

            cues.Add(new SubtitleCue(
                cues.Count + 1,
                start,
                end >= start ? end : start,
                string.Join("\n", textLines)));
        }

        return cues;
    }

    private static string CleanTextLine(string line) =>
        InlineMarkupRegex().Replace(line, string.Empty).Trim();
}
