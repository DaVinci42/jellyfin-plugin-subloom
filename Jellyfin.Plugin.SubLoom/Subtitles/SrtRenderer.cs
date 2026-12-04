using System.Globalization;
using System.Text;
using Jellyfin.Plugin.SubLoom.Configuration;

namespace Jellyfin.Plugin.SubLoom.Subtitles;

public static class SrtRenderer
{
    public static string RenderBilingual(
        IReadOnlyList<BilingualCue> cues,
        BilingualOrder order = BilingualOrder.TargetTop)
    {
        var sb = new StringBuilder(cues.Count * 96);

        for (var i = 0; i < cues.Count; i++)
        {
            var cue = cues[i];
            sb.Append(i + 1).Append('\n');
            sb.Append(FormatTimestamp(cue.Start))
                .Append(" --> ")
                .Append(FormatTimestamp(cue.End))
                .Append('\n');

            var primary = CollapseLines(order == BilingualOrder.TargetTop ? cue.TranslatedText : cue.SourceText);
            var secondary = CollapseLines(order == BilingualOrder.TargetTop ? cue.SourceText : cue.TranslatedText);

            if (!string.IsNullOrWhiteSpace(primary))
            {
                sb.Append(primary).Append('\n');
            }

            if (!string.IsNullOrWhiteSpace(secondary) &&
                !string.Equals(primary, secondary, StringComparison.Ordinal))
            {
                sb.Append(secondary).Append('\n');
            }

            sb.Append('\n');
        }

        return sb.ToString();
    }

    private static string CollapseLines(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var parts = text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return string.Join(" ", parts);
    }

    private static string FormatTimestamp(TimeSpan value)
    {
        var totalHours = (int)value.TotalHours;
        return string.Format(
            CultureInfo.InvariantCulture,
            "{0:D2}:{1:D2}:{2:D2},{3:D3}",
            totalHours,
            value.Minutes,
            value.Seconds,
            value.Milliseconds);
    }
}
