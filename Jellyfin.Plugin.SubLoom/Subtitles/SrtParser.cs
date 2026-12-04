using System.Globalization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.SubLoom.Subtitles;

public static partial class SrtParser
{
    [GeneratedRegex(
        @"^(?<start>\d{1,2}:\d{2}:\d{2}[,\.]\d{1,3})\s*-->\s*(?<end>\d{1,2}:\d{2}:\d{2}[,\.]\d{1,3})",
        RegexOptions.Compiled)]
    private static partial Regex TimestampLineRegex();

    [GeneratedRegex(@"<[^>]+>|\{\\[^}]+\}", RegexOptions.Compiled)]
    private static partial Regex InlineMarkupRegex();

    public static IReadOnlyList<SubtitleCue> Parse(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return Array.Empty<SubtitleCue>();
        }

        var normalized = content.TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var blocks = Regex.Split(normalized, @"\n{2,}");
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

            if (timeMatch is null || timeLineIndex < 0 || timeLineIndex + 1 >= lines.Length)
            {
                continue;
            }

            if (!TryParseTimestamp(timeMatch.Groups["start"].Value, out var start) ||
                !TryParseTimestamp(timeMatch.Groups["end"].Value, out var end))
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

    private static string CleanTextLine(string line)
    {
        var stripped = InlineMarkupRegex().Replace(line, string.Empty);
        return stripped.Trim();
    }

    private static bool TryParseTimestamp(string value, out TimeSpan result)
    {
        var normalized = value.Replace(',', '.');
        var parts = normalized.Split(':');
        if (parts.Length != 3)
        {
            result = TimeSpan.Zero;
            return false;
        }

        var secParts = parts[2].Split('.');
        if (secParts.Length != 2)
        {
            result = TimeSpan.Zero;
            return false;
        }

        var msText = secParts[1].PadRight(3, '0')[..3];
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var hours) ||
            !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes) ||
            !int.TryParse(secParts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) ||
            !int.TryParse(msText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var milliseconds))
        {
            result = TimeSpan.Zero;
            return false;
        }

        result = new TimeSpan(0, hours, minutes, seconds, milliseconds);
        return true;
    }
}
