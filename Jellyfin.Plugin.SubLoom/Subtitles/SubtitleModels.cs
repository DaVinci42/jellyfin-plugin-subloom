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

public enum SourceAvailabilityKind
{
    Available = 0,
    BitmapOnly = 1,
    TargetLanguageOnly = 2,
    NoSubtitles = 3
}

public sealed record SubtitleTrackDescriptor(
    string? Codec,
    string? Language,
    bool IsExternal,
    string? Path = null,
    bool? IsTextSubtitleStream = null);

public sealed record SourceAvailability(
    SourceAvailabilityKind Kind,
    string? Detail = null)
{
    public bool IsSupported => Kind == SourceAvailabilityKind.Available;

    public string? ReasonCode => Kind switch
    {
        SourceAvailabilityKind.BitmapOnly => "bitmap_only",
        SourceAvailabilityKind.TargetLanguageOnly => "target_only",
        SourceAvailabilityKind.NoSubtitles => "no_subtitles",
        _ => null
    };
}
