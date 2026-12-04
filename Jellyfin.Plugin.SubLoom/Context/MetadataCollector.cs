using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.SubLoom.Context;

public sealed class MetadataCollector
{
    private readonly ILibraryManager _libraryManager;

    public MetadataCollector(ILibraryManager libraryManager)
    {
        _libraryManager = libraryManager;
    }

    public MediaContext Collect(BaseItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        Guid seriesId = item.Id;
        string? seriesName = null;
        string? seriesOverview = null;
        int? seasonNumber = null;
        int? episodeNumber = null;
        var genres = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (item.Genres is not null)
        {
            foreach (var genre in item.Genres)
            {
                if (!string.IsNullOrWhiteSpace(genre))
                {
                    genres.Add(genre);
                }
            }
        }

        var roleNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectRoles(item, roleNames);

        if (item is Episode episode)
        {
            seasonNumber = episode.ParentIndexNumber;
            episodeNumber = episode.IndexNumber;

            if (episode.SeriesId != Guid.Empty)
            {
                seriesId = episode.SeriesId;
                var series = _libraryManager.GetItemById(episode.SeriesId);
                if (series is not null)
                {
                    seriesName = series.Name;
                    seriesOverview = series.Overview;
                    if (series.Genres is not null)
                    {
                        foreach (var genre in series.Genres)
                        {
                            if (!string.IsNullOrWhiteSpace(genre))
                            {
                                genres.Add(genre);
                            }
                        }
                    }

                    CollectRoles(series, roleNames);
                }
            }
            else if (!string.IsNullOrWhiteSpace(episode.SeriesName))
            {
                seriesName = episode.SeriesName;
            }
        }

        return new MediaContext(
            ItemId: item.Id,
            SeriesId: seriesId,
            Title: item.Name ?? Path.GetFileNameWithoutExtension(item.Path ?? string.Empty),
            OriginalTitle: item.OriginalTitle,
            SeriesName: seriesName,
            SeasonNumber: seasonNumber,
            EpisodeNumber: episodeNumber,
            Overview: item.Overview,
            SeriesOverview: seriesOverview,
            Genres: genres.Count > 0 ? genres.ToArray() : null,
            CharacterRoles: roleNames.Count > 0 ? roleNames.ToArray() : null);
    }

    private void CollectRoles(BaseItem item, HashSet<string> target)
    {
        var people = _libraryManager.GetPeople(item);
        foreach (var person in people)
        {
            if (!string.IsNullOrWhiteSpace(person.Role))
            {
                target.Add(person.Role.Trim());
            }
        }
    }
}
