using System.Buffers.Text;
using System.Text;
using Jellyfin.Plugin.SubLoom.Configuration;
using Jellyfin.Plugin.SubLoom.Context;
using Jellyfin.Plugin.SubLoom.Pipeline;
using Jellyfin.Plugin.SubLoom.Storage;
using Jellyfin.Plugin.SubLoom.Subtitles;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Subtitles;
using MediaBrowser.Model.Providers;

namespace Jellyfin.Plugin.SubLoom.Providers;

public sealed class SubLoomSubtitleProvider : ISubtitleProvider
{
    private const string IdPrefix = "subloom";

    private readonly ILibraryManager _libraryManager;
    private readonly ISourceExtractor _sourceExtractor;
    private readonly ISubLoomStore _store;
    private readonly MetadataCollector _metadataCollector;
    private readonly JobCoordinator _jobCoordinator;

    public SubLoomSubtitleProvider(
        ILibraryManager libraryManager,
        ISourceExtractor sourceExtractor,
        ISubLoomStore store,
        MetadataCollector metadataCollector,
        JobCoordinator jobCoordinator)
    {
        _libraryManager = libraryManager;
        _sourceExtractor = sourceExtractor;
        _store = store;
        _metadataCollector = metadataCollector;
        _jobCoordinator = jobCoordinator;
    }

    public string Name => "SubLoom";

    public IEnumerable<VideoContentType> SupportedMediaTypes =>
    [
        VideoContentType.Episode,
        VideoContentType.Movie
    ];

    public async Task<IEnumerable<RemoteSubtitleInfo>> Search(
        SubtitleSearchRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.MediaPath))
        {
            return Array.Empty<RemoteSubtitleInfo>();
        }

        var item = _libraryManager.FindByPath(request.MediaPath, isFolder: false);
        if (item is null)
        {
            return Array.Empty<RemoteSubtitleInfo>();
        }

        var targetLang = LanguageNormalizer.Normalize(request.Language);
        var hasSource = await _sourceExtractor.HasAvailableSourceAsync(
            request.MediaPath,
            targetLang.CanonicalCode,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!hasSource)
        {
            return Array.Empty<RemoteSubtitleInfo>();
        }

        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var currentModel = config.MainModel.Trim();

        var existingJobs = await _store.ListJobsByItemAsync(item.Id, targetLang.CanonicalCode, cancellationToken)
            .ConfigureAwait(false);
        var currentCached = existingJobs.FirstOrDefault(j =>
            string.Equals(j.ModelName, currentModel, StringComparison.Ordinal));
        var activeProgress = _jobCoordinator.GetProgress(item.Id, targetLang.CanonicalCode, currentModel);

        var statusText = activeProgress is not null
            ? $"{activeProgress.Stage} ({activeProgress.Percentage:F0}%)"
            : currentCached?.Status == TranslationJobStatus.Completed
                ? $"Ready (Cached: {currentModel})"
                : $"On-demand via {currentModel}";

        var results = new List<RemoteSubtitleInfo>
        {
            BuildSubtitleInfo(item.Id, targetLang, request.Language, currentModel, statusText)
        };

        foreach (var other in existingJobs.Where(j =>
                     j.Status == TranslationJobStatus.Completed &&
                     !string.Equals(j.ModelName, currentModel, StringComparison.Ordinal)))
        {
            results.Add(BuildSubtitleInfo(
                item.Id,
                targetLang,
                request.Language,
                other.ModelName,
                $"Ready (Cached: {other.ModelName})"));
        }

        return results;
    }

    public async Task<SubtitleResponse> GetSubtitles(string id, CancellationToken cancellationToken)
    {
        if (!TryDecodeSubtitleId(id, out var itemId, out var targetLanguage, out var modelName))
        {
            throw new ArgumentException($"Invalid SubLoom subtitle id: '{id}'.", nameof(id));
        }

        var item = _libraryManager.GetItemById(itemId)
            ?? throw new FileNotFoundException($"Media item '{itemId}' was not found in Jellyfin library.");

        if (string.IsNullOrWhiteSpace(item.Path))
        {
            throw new InvalidOperationException($"Media item '{itemId}' has no file path.");
        }

        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var mediaContext = _metadataCollector.Collect(item);
        var request = new TranslationRequest(
            mediaContext,
            item.Path,
            targetLanguage,
            ModelOverride: modelName);

        var bilingualCues = await _jobCoordinator.RunAndWaitForCuesAsync(
            request,
            config,
            cancellationToken).ConfigureAwait(false);

        var rendered = SrtRenderer.RenderBilingual(bilingualCues, config.BilingualOrder);
        var bytes = Encoding.UTF8.GetBytes(rendered);

        return new SubtitleResponse
        {
            Format = "srt",
            Language = targetLanguage,
            Stream = new MemoryStream(bytes, writable: false)
        };
    }

    public static string EncodeSubtitleId(
        Guid itemId,
        string targetLanguage,
        string modelName)
    {
        var encodedModel = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(modelName.Trim()));
        return $"{IdPrefix}:{itemId:N}:{targetLanguage}:{encodedModel}";
    }

    public static bool TryDecodeSubtitleId(
        string id,
        out Guid itemId,
        out string targetLanguage,
        out string modelName)
    {
        itemId = Guid.Empty;
        targetLanguage = string.Empty;
        modelName = string.Empty;

        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        var parts = id.Split(':', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 4 ||
            !string.Equals(parts[0], IdPrefix, StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParseExact(parts[1], "N", out itemId))
        {
            return false;
        }

        targetLanguage = parts[2];
        try
        {
            var decodedBytes = Base64Url.DecodeFromChars(parts[3]);
            modelName = Encoding.UTF8.GetString(decodedBytes);
            return !string.IsNullOrWhiteSpace(modelName);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private RemoteSubtitleInfo BuildSubtitleInfo(
        Guid itemId,
        NormalizedLanguage targetLang,
        string? requestLanguage,
        string modelName,
        string statusText)
    {
        return new RemoteSubtitleInfo
        {
            Id = EncodeSubtitleId(itemId, targetLang.CanonicalCode, modelName),
            Name = $"SubLoom Bilingual ({targetLang.DisplayName}) [{modelName}]",
            ProviderName = Name,
            Format = "srt",
            ThreeLetterISOLanguageName = requestLanguage,
            Comment = $"Clean bilingual SRT (follows client style) | {statusText}",
            IsHashMatch = true
        };
    }
}
