using System.Reactive.Linq;
using System.Text;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.SubLoom.Configuration;
using Jellyfin.Plugin.SubLoom.Context;
using Jellyfin.Plugin.SubLoom.Storage;
using Jellyfin.Plugin.SubLoom.Subtitles;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubLoom.Pipeline;

public sealed record ItemActionStatus(
    Guid ItemId,
    string ItemKind,
    string TargetLanguage,
    string ModelName,
    int TotalItems,
    int CompletedItems,
    int ActiveItems,
    int SidecarFiles,
    string Stage,
    double Percentage,
    string? Message);

public sealed record ItemDeleteResult(
    int CancelledJobs,
    int DeletedCacheJobs,
    int DeletedFiles);

public sealed class SubtitleDeliveryService
{
    private const string SidecarTag = "subloom";

    private readonly ILibraryManager _libraryManager;
    private readonly IProviderManager _providerManager;
    private readonly IFileSystem _fileSystem;
    private readonly ISubLoomStore _store;
    private readonly MetadataCollector _metadataCollector;
    private readonly JobCoordinator _jobCoordinator;
    private readonly ILogger<SubtitleDeliveryService> _logger;

    public SubtitleDeliveryService(
        ILibraryManager libraryManager,
        IProviderManager providerManager,
        IFileSystem fileSystem,
        ISubLoomStore store,
        MetadataCollector metadataCollector,
        JobCoordinator jobCoordinator,
        ILogger<SubtitleDeliveryService> logger)
    {
        _libraryManager = libraryManager;
        _providerManager = providerManager;
        _fileSystem = fileSystem;
        _store = store;
        _metadataCollector = metadataCollector;
        _jobCoordinator = jobCoordinator;
        _logger = logger;
    }

    public async Task<ItemActionStatus?> GetStatusAsync(
        Guid itemId,
        string? targetLanguage = null,
        CancellationToken cancellationToken = default)
    {
        var root = _libraryManager.GetItemById(itemId);
        if (root is null)
        {
            return null;
        }

        var targets = ResolveTargetVideos(root);
        if (targets.Count == 0)
        {
            return null;
        }

        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var lang = ResolveTargetLanguage(targetLanguage, config);
        var model = config.MainModel.Trim();

        var completedCount = 0;
        var activeCount = 0;
        var sidecarCount = 0;
        double progressSum = 0;
        string? activeMessage = null;
        string? activeStage = null;

        foreach (var video in targets)
        {
            var sidecarPath = BuildSidecarPath(video.Path, lang);
            if (!string.IsNullOrWhiteSpace(sidecarPath) && File.Exists(sidecarPath))
            {
                sidecarCount++;
            }

            var active = _jobCoordinator.GetProgress(video.Id, lang, model);
            if (active is not null)
            {
                activeCount++;
                progressSum += active.Percentage;
                activeStage ??= active.Stage.ToString();
                activeMessage ??= active.Message;
                continue;
            }

            var job = await _store.GetJobAsync(video.Id, lang, model, cancellationToken).ConfigureAwait(false);
            if (job is { Status: TranslationJobStatus.Completed })
            {
                completedCount++;
                progressSum += 100.0;
            }
        }

        var stage = activeCount > 0
            ? activeStage ?? "Running"
            : completedCount == targets.Count && sidecarCount == targets.Count
                ? "Ready"
                : completedCount > 0
                    ? "Partial"
                    : "Idle";

        var pct = targets.Count == 0 ? 0 : Math.Clamp(progressSum / targets.Count, 0, 100);
        return new ItemActionStatus(
            ItemId: root.Id,
            ItemKind: root switch
            {
                Season => "Season",
                Movie => "Movie",
                Episode => "Episode",
                _ => root.GetType().Name
            },
            TargetLanguage: lang,
            ModelName: model,
            TotalItems: targets.Count,
            CompletedItems: completedCount,
            ActiveItems: activeCount,
            SidecarFiles: sidecarCount,
            Stage: stage,
            Percentage: Math.Round(pct, 1),
            Message: activeMessage);
    }

    public int TriggerBackgroundGeneration(
        Guid itemId,
        string? targetLanguage,
        bool forceRestart)
    {
        var root = _libraryManager.GetItemById(itemId);
        if (root is null)
        {
            return 0;
        }

        var targets = ResolveTargetVideos(root);
        if (targets.Count == 0)
        {
            return 0;
        }

        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var lang = ResolveTargetLanguage(targetLanguage, config);
        var model = config.MainModel.Trim();

        // Process episodes sequentially per season so episode 1 locks the series glossary
        // before episode 2 starts incremental extraction.
        _ = targets
            .ToObservable()
            .Select(video => Observable.FromAsync(ct => GenerateAndSaveSingleAsync(video, lang, model, forceRestart, config, ct)))
            .Concat()
            .Subscribe(
                _ => { },
                ex => _logger.LogError(ex, "SubLoom background generation failed for item {ItemId}", itemId));

        return targets.Count;
    }

    public async Task<ItemDeleteResult?> DeleteAsync(
        Guid itemId,
        string? targetLanguage = null,
        string? modelName = null,
        CancellationToken cancellationToken = default)
    {
        var root = _libraryManager.GetItemById(itemId);
        if (root is null)
        {
            return null;
        }

        var targets = ResolveTargetVideos(root);
        if (targets.Count == 0)
        {
            return null;
        }

        var normalizedLang = string.IsNullOrWhiteSpace(targetLanguage)
            ? null
            : LanguageNormalizer.Normalize(targetLanguage).CanonicalCode;

        var cancelled = 0;
        var deletedJobs = 0;
        var deletedFiles = 0;

        foreach (var video in targets)
        {
            cancelled += _jobCoordinator.CancelMatching(video.Id, normalizedLang, modelName);
            deletedJobs += await _store.DeleteJobsAsync(video.Id, normalizedLang, modelName, cancellationToken)
                .ConfigureAwait(false);

            var removedForVideo = DeleteSubLoomSidecars(video.Path, normalizedLang);
            deletedFiles += removedForVideo;

            if (removedForVideo > 0)
            {
                await RefreshItemAsync(video, cancellationToken).ConfigureAwait(false);
            }
        }

        return new ItemDeleteResult(cancelled, deletedJobs, deletedFiles);
    }

    public static string? BuildSidecarPath(string? mediaPath, string canonicalLang)
    {
        if (string.IsNullOrWhiteSpace(mediaPath))
        {
            return null;
        }

        var dir = Path.GetDirectoryName(mediaPath);
        var stem = Path.GetFileNameWithoutExtension(mediaPath);
        if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(stem))
        {
            return null;
        }

        return Path.Combine(dir, $"{stem}.{canonicalLang.ToLowerInvariant()}.{SidecarTag}.srt");
    }

    private async Task GenerateAndSaveSingleAsync(
        BaseItem video,
        string canonicalLang,
        string modelName,
        bool forceRestart,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(video.Path))
        {
            return;
        }

        if (forceRestart)
        {
            _jobCoordinator.CancelMatching(video.Id, canonicalLang, modelName);
            await _store.DeleteJobsAsync(video.Id, canonicalLang, modelName, cancellationToken).ConfigureAwait(false);
        }

        var mediaContext = _metadataCollector.Collect(video);
        var request = new TranslationRequest(
            mediaContext,
            video.Path,
            canonicalLang,
            ModelOverride: modelName,
            ForceRestart: forceRestart);

        var cues = await _jobCoordinator.RunAndWaitForCuesAsync(request, config, cancellationToken)
            .ConfigureAwait(false);

        var srtContent = SrtRenderer.RenderBilingual(cues, config.BilingualOrder);
        var targetPath = BuildSidecarPath(video.Path, canonicalLang);
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return;
        }

        await File.WriteAllTextAsync(targetPath, srtContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken)
            .ConfigureAwait(false);

        _logger.LogInformation("SubLoom saved bilingual SRT to {Path}", targetPath);
        await RefreshItemAsync(video, cancellationToken).ConfigureAwait(false);
    }

    private async Task RefreshItemAsync(BaseItem item, CancellationToken cancellationToken)
    {
        try
        {
            var options = new MetadataRefreshOptions(new DirectoryService(_fileSystem))
            {
                MetadataRefreshMode = MetadataRefreshMode.Default,
                ReplaceAllMetadata = false
            };
            await _providerManager.RefreshSingleItem(item, options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SubLoom failed to refresh metadata for item {ItemId}", item.Id);
        }
    }

    private int DeleteSubLoomSidecars(string? mediaPath, string? canonicalLang)
    {
        if (string.IsNullOrWhiteSpace(mediaPath))
        {
            return 0;
        }

        var dir = Path.GetDirectoryName(mediaPath);
        var stem = Path.GetFileNameWithoutExtension(mediaPath);
        if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(stem) || !Directory.Exists(dir))
        {
            return 0;
        }

        var pattern = string.IsNullOrWhiteSpace(canonicalLang)
            ? $"{stem}.*.{SidecarTag}.srt"
            : $"{stem}.{canonicalLang.ToLowerInvariant()}.{SidecarTag}.srt";

        var deleted = 0;
        foreach (var file in Directory.EnumerateFiles(dir, pattern))
        {
            try
            {
                File.Delete(file);
                deleted++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "SubLoom failed to delete sidecar subtitle {Path}", file);
            }
        }

        return deleted;
    }

    private IReadOnlyList<BaseItem> ResolveTargetVideos(BaseItem root)
    {
        if (root is Movie or Episode)
        {
            return [root];
        }

        if (root is Season season)
        {
            var episodes = _libraryManager.GetItemList(new InternalItemsQuery
            {
                ParentId = season.Id,
                IncludeItemTypes = [BaseItemKind.Episode],
                Recursive = true
            });

            return episodes
                .OfType<Episode>()
                .OrderBy(static ep => ep.IndexNumber ?? int.MaxValue)
                .ThenBy(static ep => ep.Name, StringComparer.OrdinalIgnoreCase)
                .Cast<BaseItem>()
                .ToArray();
        }

        return Array.Empty<BaseItem>();
    }

    private static string ResolveTargetLanguage(string? requested, PluginConfiguration config)
    {
        var raw = string.IsNullOrWhiteSpace(requested) ? config.DefaultTargetLanguage : requested;
        return LanguageNormalizer.Normalize(string.IsNullOrWhiteSpace(raw) ? "zh-Hans" : raw).CanonicalCode;
    }
}
