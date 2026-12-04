using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubLoom.Storage;

public sealed class OrphanCleanupTask : IScheduledTask
{
    private readonly ILibraryManager _libraryManager;
    private readonly ISubLoomStore _store;
    private readonly ILogger<OrphanCleanupTask> _logger;

    public OrphanCleanupTask(
        ILibraryManager libraryManager,
        ISubLoomStore store,
        ILogger<OrphanCleanupTask> logger)
    {
        _libraryManager = libraryManager;
        _store = store;
        _logger = logger;
    }

    public string Name => "SubLoom Orphan Cache & Glossary Cleanup";

    public string Key => "SubLoomOrphanCleanup";

    public string Description =>
        "Removes cached subtitle translations and glossaries whose media items no longer exist in Jellyfin.";

    public string Category => "SubLoom";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        progress.Report(10);
        var result = await _store.SweepOrphansAsync(
            id => _libraryManager.GetItemById(id) is not null,
            cancellationToken).ConfigureAwait(false);

        progress.Report(100);
        _logger.LogInformation(
            "SubLoom orphan sweep finished: removed {Jobs} job(s) and {Glossaries} glossary(ies)",
            result.RemovedJobs,
            result.RemovedGlossaries);
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.WeeklyTrigger,
            DayOfWeek = DayOfWeek.Sunday,
            TimeOfDayTicks = TimeSpan.FromHours(4).Ticks
        };
    }
}
