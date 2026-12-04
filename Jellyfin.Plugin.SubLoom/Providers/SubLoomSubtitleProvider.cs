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
            BuildSubtitleInfo(item.Id, targetLang, request.Language, currentModel, SubtitleOutputFormat.Srt, statusText),
            BuildSubtitleInfo(item.Id, targetLang, request.Language, currentModel, SubtitleOutputFormat.Ass, statusText)
        };

        foreach (var other in existingJobs.Where(j =>
                     j.Status == TranslationJobStatus.Completed &&
                     !string.Equals(j.ModelName, currentModel, StringComparison.Ordinal)))
        {
            var cachedStatus = $"Ready (Cached: {other.ModelName})";
            results.Add(BuildSubtitleInfo(item.Id, targetLang, request.Language, other.ModelName, SubtitleOutputFormat.Srt, cachedStatus));
            results.Add(BuildSubtitleInfo(item.Id, targetLang, request.Language, other.ModelName, SubtitleOutputFormat.Ass, cachedStatus));
        }

        return results;
    }

    public async Task<SubtitleResponse> GetSubtitles(string id, CancellationToken cancellationToken)
    {
        if (!TryDecodeSubtitleId(id, out var itemId, out var targetLanguage, out var format, out var modelName))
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

        string rendered;
        string formatExt;
        if (format == SubtitleOutputFormat.Ass)
        {
            rendered = AssRenderer.RenderBilingual(
                bilingualCues,
                AssStyleOptions.FromConfiguration(config),
                mediaContext.Title);
            formatExt = "ass";
        }
        else
        {
            rendered = SrtRenderer.RenderBilingual(bilingualCues, config.BilingualOrder);
            formatExt = "srt";
        }

        var bytes = Encoding.UTF8.GetBytes(rendered);
        return new SubtitleResponse
        {
            Format = formatExt,
            Language = targetLanguage,
            Stream = new MemoryStream(bytes, writable: false)
        };
    }

    public static string EncodeSubtitleId(
        Guid itemId,
        string targetLanguage,
        SubtitleOutputFormat format,
        string modelName)
    {
        var ext = format == SubtitleOutputFormat.Ass ? "ass" : "srt";
        var encodedModel = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(modelName.Trim()));
        return $"{IdPrefix}:{itemId:N}:{targetLanguage}:{ext}:{encodedModel}";
    }

    public static bool TryDecodeSubtitleId(
        string id,
        out Guid itemId,
        out string targetLanguage,
        out SubtitleOutputFormat format,
        out string modelName)
    {
        itemId = Guid.Empty;
        targetLanguage = string.Empty;
        format = SubtitleOutputFormat.Srt;
        modelName = string.Empty;

        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        var parts = id.Split(':', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 5 ||
            !string.Equals(parts[0], IdPrefix, StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParseExact(parts[1], "N", out itemId))
        {
            return false;
        }

        targetLanguage = parts[2];
        if (string.Equals(parts[3], "ass", StringComparison.OrdinalIgnoreCase))
        {
            format = SubtitleOutputFormat.Ass;
        }
        else if (string.Equals(parts[3], "srt", StringComparison.OrdinalIgnoreCase))
        {
            format = SubtitleOutputFormat.Srt;
        }
        else
        {
            return false;
        }

        try
        {
            var decodedBytes = Base64Url.DecodeFromChars(parts[4]);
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
        SubtitleOutputFormat format,
        string statusText)
    {
        var formatUpper = format == SubtitleOutputFormat.Ass ? "ASS" : "SRT";
        var formatLower = format == SubtitleOutputFormat.Ass ? "ass" : "srt";
        var styleNote = format == SubtitleOutputFormat.Ass
            ? "Styled 1080p bilingual ASS (shared cache)"
            : "Clean bilingual SRT (follows client style)";

        return new RemoteSubtitleInfo
        {
            Id = EncodeSubtitleId(itemId, targetLang.CanonicalCode, format, modelName),
            Name = $"SubLoom Bilingual ({targetLang.DisplayName}) [{modelName}] - {formatUpper}",
            ProviderName = Name,
            Format = formatLower,
            ThreeLetterISOLanguageName = requestLanguage,
            Comment = $"{styleNote} | {statusText}",
            IsHashMatch = true
        };
    }
}
