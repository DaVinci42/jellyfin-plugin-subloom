using System.Text;
using Jellyfin.Plugin.SubLoom.Configuration;
using Jellyfin.Plugin.SubLoom.Context;
using Jellyfin.Plugin.SubLoom.Pipeline;
using Jellyfin.Plugin.SubLoom.Storage;
using Jellyfin.Plugin.SubLoom.Subtitles;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Subtitles;
using MediaBrowser.Model.Entities;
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

        var activeProgress = _jobCoordinator.GetProgress(item.Id, targetLang.CanonicalCode);
        var cachedJob = await _store.GetJobAsync(item.Id, targetLang.CanonicalCode, cancellationToken).ConfigureAwait(false);

        var statusText = activeProgress is not null
            ? $"{activeProgress.Stage} ({activeProgress.Percentage:F0}%)"
            : cachedJob?.Status == TranslationJobStatus.Completed
                ? "Ready (Cached)"
                : "On-demand via LLM";

        var srtId = EncodeSubtitleId(item.Id, targetLang.CanonicalCode, SubtitleOutputFormat.Srt);
        var assId = EncodeSubtitleId(item.Id, targetLang.CanonicalCode, SubtitleOutputFormat.Ass);

        return
        [
            new RemoteSubtitleInfo
            {
                Id = srtId,
                Name = $"SubLoom Bilingual ({targetLang.DisplayName}) - SRT",
                ProviderName = Name,
                Format = "srt",
                ThreeLetterISOLanguageName = request.Language,
                Comment = $"Clean bilingual SRT (follows client style) | {statusText}",
                IsHashMatch = true
            },
            new RemoteSubtitleInfo
            {
                Id = assId,
                Name = $"SubLoom Bilingual ({targetLang.DisplayName}) - ASS",
                ProviderName = Name,
                Format = "ass",
                ThreeLetterISOLanguageName = request.Language,
                Comment = $"Styled 1080p bilingual ASS (shared cache) | {statusText}",
                IsHashMatch = true
            }
        ];
    }

    public async Task<SubtitleResponse> GetSubtitles(string id, CancellationToken cancellationToken)
    {
        if (!TryDecodeSubtitleId(id, out var itemId, out var targetLanguage, out var format))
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
            targetLanguage);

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

    public static string EncodeSubtitleId(Guid itemId, string targetLanguage, SubtitleOutputFormat format)
    {
        var ext = format == SubtitleOutputFormat.Ass ? "ass" : "srt";
        return $"{IdPrefix}:{itemId:N}:{targetLanguage}:{ext}";
    }

    public static bool TryDecodeSubtitleId(
        string id,
        out Guid itemId,
        out string targetLanguage,
        out SubtitleOutputFormat format)
    {
        itemId = Guid.Empty;
        targetLanguage = string.Empty;
        format = SubtitleOutputFormat.Srt;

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
        if (string.Equals(parts[3], "ass", StringComparison.OrdinalIgnoreCase))
        {
            format = SubtitleOutputFormat.Ass;
            return true;
        }

        if (string.Equals(parts[3], "srt", StringComparison.OrdinalIgnoreCase))
        {
            format = SubtitleOutputFormat.Srt;
            return true;
        }

        return false;
    }
}
