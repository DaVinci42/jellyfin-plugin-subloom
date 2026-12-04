namespace Jellyfin.Plugin.SubLoom.Storage;

public enum TranslationJobStatus
{
    Queued = 0,
    Running = 1,
    Completed = 2,
    Failed = 3,
    Cancelled = 4
}

public sealed record GlossaryTerm(
    string Source,
    string Target,
    string Category = "other",
    string? Gender = null);

public sealed record SeriesGlossary(
    Guid SeriesId,
    string SourceLanguage,
    string TargetLanguage,
    string? SeriesName,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<GlossaryTerm> Terms);

public sealed record TranslationJobRecord(
    long JobId,
    Guid ItemId,
    Guid SeriesId,
    string SourceLanguage,
    string TargetLanguage,
    string ModelName,
    string SourceHash,
    TranslationJobStatus Status,
    string? ErrorMessage,
    DateTimeOffset UpdatedAt);

public sealed record OrphanCleanupResult(
    int RemovedJobs,
    int RemovedGlossaries);
