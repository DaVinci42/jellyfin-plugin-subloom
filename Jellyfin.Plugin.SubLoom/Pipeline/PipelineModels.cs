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
    Saving = 5,
    Completed = 6,
    Failed = 7,
    Cancelled = 8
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
    bool ForceRestart = false,
    Func<IReadOnlyList<BilingualCue>, CancellationToken, Task>? OnDeliverAsync = null);

public sealed record SubtitleChunk(
    int ChunkIndex,
    IReadOnlyList<SubtitleCue> Cues,
    IReadOnlyList<SubtitleCue> PreviousContext,
    IReadOnlyList<SubtitleCue> NextPreview);

public sealed record JobKey(Guid ItemId, string TargetLanguage, string ModelName);
