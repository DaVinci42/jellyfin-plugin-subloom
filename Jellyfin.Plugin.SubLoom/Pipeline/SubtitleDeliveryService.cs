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
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubLoom.Pipeline;

public sealed record ItemActionStatus(
    Guid ItemId,
    string ItemKind,
    string TargetLanguage,
    string ModelName,
    int TotalItems,
    int SupportedItems,
    int CompletedItems,
    int ActiveItems,
    int FailedItems,
    int SidecarFiles,
    string Stage,
    double Percentage,
    string? Message,
    string? UnsupportedReason = null,
    string? UnsupportedDetail = null);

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
        if (targets.Length == 0)
        {
            return null;
        }

        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var lang = ResolveTargetLanguage(targetLanguage, config);
        var model = config.MainModel.Trim();

        var supportedCount = 0;
        var completedCount = 0;
        var activeCount = 0;
        var failedCount = 0;
        var sidecarCount = 0;
        double progressSum = 0;
        string? activeMessage = null;
        string? activeStage = null;
        string? lastError = null;
        var unavailable = new List<SourceAvailability>();

        foreach (var video in targets)
        {
            var availability = EvaluateVideoAvailability(video, lang);
            if (availability.IsSupported)
            {
                supportedCount++;
            }
            else
            {
                unavailable.Add(availability);
            }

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

            var recentFailure = _jobCoordinator.GetRecentFailure(video.Id, lang, model);
            var job = await _store.GetJobAsync(video.Id, lang, model, cancellationToken).ConfigureAwait(false);
            if (job is { Status: TranslationJobStatus.Completed })
            {
                completedCount++;
                progressSum += 100.0;
            }
            else if (recentFailure is not null)
            {
                failedCount++;
                lastError ??= recentFailure.Message;
            }
            else if (job is { Status: TranslationJobStatus.Failed })
            {
                failedCount++;
                lastError ??= job.ErrorMessage;
            }
        }

        var effectiveTotal = supportedCount > 0 ? supportedCount : targets.Length;
        var (unsupportedReason, unsupportedDetail) = AggregateUnsupported(unavailable);

        var stage = activeCount > 0
            ? activeStage ?? "Running"
            : completedCount > 0 && completedCount >= effectiveTotal && sidecarCount >= effectiveTotal
                ? "Ready"
                : completedCount > 0
                    ? "Partial"
                    : failedCount > 0
                        ? "Failed"
                        : supportedCount == 0
                            ? "Unsupported"
                            : "Idle";

        var pct = effectiveTotal == 0 ? 0 : Math.Clamp(progressSum / effectiveTotal, 0, 100);
        return new ItemActionStatus(
            ItemId: root.Id,
            ItemKind: root switch
            {
                Series => "Series",
                Season => "Season",
                Movie => "Movie",
                Episode => "Episode",
                _ => root.GetType().Name,
            },
            TargetLanguage: lang,
            ModelName: model,
            TotalItems: targets.Length,
            SupportedItems: supportedCount,
            CompletedItems: completedCount,
            ActiveItems: activeCount,
            FailedItems: failedCount,
            SidecarFiles: sidecarCount,
            Stage: stage,
            Percentage: Math.Round(pct, 1),
            Message: activeCount > 0 ? activeMessage : lastError,
            UnsupportedReason: unsupportedReason,
            UnsupportedDetail: unsupportedDetail
        );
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
        if (targets.Length == 0)
        {
            return 0;
        }

        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var lang = ResolveTargetLanguage(targetLanguage, config);
        var model = config.MainModel.Trim();

        var requests = targets
            .Where(video => !string.IsNullOrWhiteSpace(video.Path) && EvaluateVideoAvailability(video, lang).IsSupported)
            .Select(video =>
            {
                if (forceRestart)
                {
                    _jobCoordinator.CancelMatching(video.Id, lang, model);
                }
                else
                {
                    _jobCoordinator.ClearFailures(video.Id, lang, model);
                }

                return new TranslationRequest(
                    MediaContext: _metadataCollector.Collect(video),
                    MediaPath: video.Path!,
                    TargetLanguage: lang,
                    ModelOverride: model,
                    ForceRestart: forceRestart,
                    OnDeliverAsync: (cues, ct) => SaveSidecarAndRefreshAsync(video, cues, lang, config.BilingualOrder, ct));
            })
            .ToArray();

        return _jobCoordinator.EnqueueSequentialBatch(
            requests,
            config,
            ex => _logger.LogError(ex, "SubLoom batch generation failed for item {ItemId}", itemId));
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
        if (targets.Length == 0)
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

            if (removedForVideo > 0 || deletedJobs > 0)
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

    private async Task SaveSidecarAndRefreshAsync(
        BaseItem video,
        IReadOnlyList<BilingualCue> cues,
        string canonicalLang,
        BilingualOrder order,
        CancellationToken cancellationToken)
    {
        var targetPath = BuildSidecarPath(video.Path, canonicalLang);
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return;
        }

        var srtContent = SrtRenderer.RenderBilingual(cues, order);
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
                MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
                ImageRefreshMode = MetadataRefreshMode.None,
                ReplaceAllMetadata = false,
                ReplaceAllImages = false,
                ForceSave = true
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

    private BaseItem[] ResolveTargetVideos(BaseItem root)
    {
        if (root is Movie or Episode)
        {
            return [root];
        }

        if (root is Series or Season)
        {
            var episodes = _libraryManager.GetItemList(new InternalItemsQuery
            {
                AncestorIds = [root.Id],
                IncludeItemTypes = [BaseItemKind.Episode],
                Recursive = true
            });

            return episodes
                .OfType<Episode>()
                .OrderBy(static ep => ep.ParentIndexNumber ?? int.MaxValue)
                .ThenBy(static ep => ep.IndexNumber ?? int.MaxValue)
                .ThenBy(static ep => ep.Name, StringComparer.OrdinalIgnoreCase)
                .Cast<BaseItem>()
                .ToArray();
        }

        return Array.Empty<BaseItem>();
    }

    private static SourceAvailability EvaluateVideoAvailability(BaseItem video, string targetLanguage)
    {
        var mediaStreams = video.GetMediaStreams() ?? Array.Empty<MediaStream>();
        var subtitleTracks = mediaStreams
            .Where(static s => s.Type == MediaStreamType.Subtitle)
            .Select(static s => new SubtitleTrackDescriptor(
                Codec: s.Codec,
                Language: s.Language,
                IsExternal: s.IsExternal,
                Path: s.Path,
                IsTextSubtitleStream: s.IsTextSubtitleStream));

        return SourceExtractor.EvaluateAvailability(video.Path, subtitleTracks, targetLanguage);
    }

    public static (string? Reason, string? Detail) AggregateUnsupported(IReadOnlyList<SourceAvailability> unavailable)
    {
        if (unavailable.Count == 0)
        {
            return (null, null);
        }

        var bitmapEntries = unavailable
            .Where(static a => a.Kind == SourceAvailabilityKind.BitmapOnly)
            .ToArray();
        if (bitmapEntries.Length > 0)
        {
            var codecs = bitmapEntries
                .SelectMany(static a => (a.Detail ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return ("bitmap_only", codecs.Length > 0 ? string.Join("/", codecs) : null);
        }

        if (unavailable.Any(static a => a.Kind == SourceAvailabilityKind.TargetLanguageOnly))
        {
            return ("target_only", null);
        }

        return ("no_subtitles", null);
    }

    private static string ResolveTargetLanguage(string? requested, PluginConfiguration config)
    {
        var raw = string.IsNullOrWhiteSpace(requested) ? config.DefaultTargetLanguage : requested;
        return LanguageNormalizer.Normalize(string.IsNullOrWhiteSpace(raw) ? "zh-Hans" : raw).CanonicalCode;
    }
}
