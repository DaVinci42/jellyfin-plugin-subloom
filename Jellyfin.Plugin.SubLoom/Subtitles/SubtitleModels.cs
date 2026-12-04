namespace Jellyfin.Plugin.SubLoom.Subtitles;

public sealed record SubtitleCue(
    int Index,
    TimeSpan Start,
    TimeSpan End,
    string Text);

public sealed record BilingualCue(
    int Index,
    TimeSpan Start,
    TimeSpan End,
    string SourceText,
    string TranslatedText);

public sealed record ExtractedSourceSubtitle(
    string LanguageCode,
    IReadOnlyList<SubtitleCue> Cues,
    string ContentHash,
    string Origin);
