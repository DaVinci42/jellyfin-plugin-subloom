namespace Jellyfin.Plugin.SubLoom.Context;

public sealed record MediaContext(
    Guid ItemId,
    Guid SeriesId,
    string Title,
    string? OriginalTitle = null,
    string? SeriesName = null,
    int? SeasonNumber = null,
    int? EpisodeNumber = null,
    string? Overview = null,
    string? SeriesOverview = null,
    IReadOnlyList<string>? Genres = null,
    IReadOnlyList<string>? CharacterRoles = null);

public enum TermFixMode
{
    Literal = 0,
    Smart = 1
}

public sealed record TermFixRule(
    IReadOnlyList<string> WrongForms,
    string CorrectTerm);

public sealed record TermFixEntryReport(
    int CueIndex,
    string Before,
    string After,
    string Status);

public sealed record TermFixResult(
    int MatchedCount,
    int FixedCount,
    int NeedsReviewCount,
    IReadOnlyList<TermFixEntryReport> Entries);
