using System.Globalization;
using System.Text;
using Jellyfin.Plugin.SubLoom.Configuration;

namespace Jellyfin.Plugin.SubLoom.Subtitles;

public sealed record AssStyleOptions(
    string FontName = "Sans-Serif",
    int PrimaryFontSize = 66,
    int SecondaryFontSize = 42,
    string PrimaryColor = "&H00FFFFFF",
    string SecondaryColor = "&H20DCDCDC",
    BilingualOrder Order = BilingualOrder.TargetTop)
{
    public static AssStyleOptions FromConfiguration(PluginConfiguration config)
    {
        return new AssStyleOptions(
            FontName: string.IsNullOrWhiteSpace(config.AssFontName) ? "Sans-Serif" : config.AssFontName.Trim(),
            PrimaryFontSize: Math.Clamp(config.AssPrimaryFontSize, 24, 120),
            SecondaryFontSize: Math.Clamp(config.AssSecondaryFontSize, 18, 96),
            PrimaryColor: "&H00FFFFFF",
            SecondaryColor: string.IsNullOrWhiteSpace(config.AssSecondaryColor) ? "&H20DCDCDC" : config.AssSecondaryColor.Trim(),
            Order: config.BilingualOrder);
    }
}

public static class AssRenderer
{
    public static string RenderBilingual(
        IReadOnlyList<BilingualCue> cues,
        AssStyleOptions? options = null,
        string title = "SubLoom Bilingual")
    {
        var style = options ?? new AssStyleOptions();
        var primaryMarginV = style.SecondaryFontSize + 34;
        const int secondaryMarginV = 24;

        var sb = new StringBuilder(cues.Count * 160 + 512);
        sb.AppendLine("[Script Info]");
        sb.Append("Title: ").AppendLine(SanitizeHeader(title));
        sb.AppendLine("ScriptType: v4.00+");
        sb.AppendLine("WrapStyle: 2");
        sb.AppendLine("ScaledBorderAndShadow: yes");
        sb.AppendLine("PlayResX: 1920");
        sb.AppendLine("PlayResY: 1080");
        sb.AppendLine();

        sb.AppendLine("[V4+ Styles]");
        sb.AppendLine("Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding");
        sb.AppendLine(string.Format(
            CultureInfo.InvariantCulture,
            "Style: Primary,{0},{1},{2},&H000000FF,&H00000000,&H64000000,0,0,0,0,100,100,0,0,1,2.4,1.2,2,40,40,{3},1",
            style.FontName,
            style.PrimaryFontSize,
            style.PrimaryColor,
            primaryMarginV));
        sb.AppendLine(string.Format(
            CultureInfo.InvariantCulture,
            "Style: Secondary,{0},{1},{2},&H000000FF,&H00000000,&H64000000,0,0,0,0,100,100,0,0,1,1.8,1.0,2,40,40,{3},1",
            style.FontName,
            style.SecondaryFontSize,
            style.SecondaryColor,
            secondaryMarginV));
        sb.AppendLine();

        sb.AppendLine("[Events]");
        sb.AppendLine("Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text");

        foreach (var cue in cues)
        {
            var start = FormatTimestamp(cue.Start);
            var end = FormatTimestamp(cue.End);

            var topText = EscapeDialogue(style.Order == BilingualOrder.TargetTop ? cue.TranslatedText : cue.SourceText);
            var bottomText = EscapeDialogue(style.Order == BilingualOrder.TargetTop ? cue.SourceText : cue.TranslatedText);

            if (!string.IsNullOrWhiteSpace(bottomText) &&
                !string.Equals(topText, bottomText, StringComparison.Ordinal))
            {
                sb.Append("Dialogue: 0,").Append(start).Append(',').Append(end)
                    .Append(",Secondary,,0,0,0,,").AppendLine(bottomText);
            }

            if (!string.IsNullOrWhiteSpace(topText))
            {
                sb.Append("Dialogue: 1,").Append(start).Append(',').Append(end)
                    .Append(",Primary,,0,0,0,,").AppendLine(topText);
            }
        }

        return sb.ToString();
    }

    private static string SanitizeHeader(string value) =>
        value.Replace('\r', ' ').Replace('\n', ' ').Trim();

    private static string EscapeDialogue(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var escaped = text
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("{", "｛", StringComparison.Ordinal)
            .Replace("}", "｝", StringComparison.Ordinal)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');

        var lines = escaped.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join("\\N", lines);
    }

    private static string FormatTimestamp(TimeSpan value)
    {
        var totalHours = (int)value.TotalHours;
        var centiseconds = value.Milliseconds / 10;
        return string.Format(
            CultureInfo.InvariantCulture,
            "{0}:{1:D2}:{2:D2}.{3:D2}",
            totalHours,
            value.Minutes,
            value.Seconds,
            centiseconds);
    }
}
