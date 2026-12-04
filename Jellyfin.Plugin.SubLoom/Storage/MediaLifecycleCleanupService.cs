using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubLoom.Storage;

public sealed class MediaLifecycleCleanupService : IHostedService
{
    private readonly ILibraryManager _libraryManager;
    private readonly ISubLoomStore _store;
    private readonly ILogger<MediaLifecycleCleanupService> _logger;

    public MediaLifecycleCleanupService(
        ILibraryManager libraryManager,
        ISubLoomStore store,
        ILogger<MediaLifecycleCleanupService> logger)
    {
        _libraryManager = libraryManager;
        _store = store;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemRemoved += OnItemRemoved;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemRemoved -= OnItemRemoved;
        return Task.CompletedTask;
    }

    private void OnItemRemoved(object? sender, ItemChangeEventArgs e)
    {
        var item = e.Item;
        if (item is null)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                if (item is Series or Movie)
                {
                    var result = await _store.DeleteBySeriesIdAsync(item.Id).ConfigureAwait(false);
                    if (result.RemovedJobs > 0 || result.RemovedGlossaries > 0)
                    {
                        _logger.LogInformation(
                            "SubLoom cleaned up {Jobs} job(s) and {Glossaries} glossary(ies) for removed item {ItemId}",
                            result.RemovedJobs,
                            result.RemovedGlossaries,
                            item.Id);
                    }
                }
                else if (item is Episode)
                {
                    var removed = await _store.DeleteByItemIdAsync(item.Id).ConfigureAwait(false);
                    if (removed > 0)
                    {
                        _logger.LogInformation(
                            "SubLoom cleaned up {Jobs} job(s) for removed episode {ItemId}",
                            removed,
                            item.Id);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "SubLoom failed to clean up storage for removed item {ItemId}", item.Id);
            }
        });
    }
}
