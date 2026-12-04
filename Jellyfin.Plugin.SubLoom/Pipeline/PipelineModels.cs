using Jellyfin.Plugin.SubLoom.Context;
using Jellyfin.Plugin.SubLoom.Subtitles;

namespace Jellyfin.Plugin.SubLoom.Pipeline;

public enum JobStage
{
    Queued = 0,
    ExtractingSource = 1,
    BuildingGlossary = 2,
    Translating = 3,
    Refining = 4,
    Completed = 5,
    Failed = 6,
    Cancelled = 7
}

public sealed record JobProgress(
    Guid ItemId,
    string TargetLanguage,
    string ModelName,
    JobStage Stage,
    int CompletedCues,
    int TotalCues,
    string? Message = null)
{
    public double Percentage => TotalCues <= 0 ? 0 : Math.Clamp((double)CompletedCues / TotalCues * 100.0, 0, 100);
}

public sealed record TranslationRequest(
    MediaContext MediaContext,
    string MediaPath,
    string TargetLanguage,
    string? PreferredSourceLanguage = null,
    string? ModelOverride = null,
    bool ForceRestart = false);

public sealed record SubtitleChunk(
    int ChunkIndex,
    IReadOnlyList<SubtitleCue> Cues,
    IReadOnlyList<SubtitleCue> PreviousContext,
    IReadOnlyList<SubtitleCue> NextPreview);

public sealed record JobKey(Guid ItemId, string TargetLanguage, string ModelName);
