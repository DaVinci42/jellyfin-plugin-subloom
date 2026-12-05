using System.Globalization;
using System.Reactive.Linq;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.SubLoom.Configuration;
using Jellyfin.Plugin.SubLoom.Context;
using Jellyfin.Plugin.SubLoom.Llm;
using Jellyfin.Plugin.SubLoom.Storage;
using Jellyfin.Plugin.SubLoom.Subtitles;
using Microsoft.Extensions.AI;

namespace Jellyfin.Plugin.SubLoom.Pipeline;

public sealed class TranslationPipeline
{
    private readonly ISourceExtractor _sourceExtractor;
    private readonly ISubLoomStore _store;
    private readonly ISubLoomChatClientFactory _chatClientFactory;
    private readonly IGlossaryExtractor _glossaryExtractor;

    public TranslationPipeline(
        ISourceExtractor sourceExtractor,
        ISubLoomStore store,
        ISubLoomChatClientFactory chatClientFactory,
        IGlossaryExtractor glossaryExtractor)
    {
        _sourceExtractor = sourceExtractor;
        _store = store;
        _chatClientFactory = chatClientFactory;
        _glossaryExtractor = glossaryExtractor;
    }

    public IObservable<JobProgress> Run(
        TranslationRequest request,
        PluginConfiguration configuration)
    {
        var targetLang = LanguageNormalizer.Normalize(request.TargetLanguage);
        var modelName = string.IsNullOrWhiteSpace(request.ModelOverride)
            ? configuration.MainModel.Trim()
            : request.ModelOverride.Trim();

        return Observable.Defer(() =>
        {
            long? activeJobId = null;

            return Observable.Return(MakeProgress(request.MediaContext.ItemId, targetLang.CanonicalCode, modelName, JobStage.ExtractingSource, 0, 0, "Extracting source subtitles"))
                .Concat(
                    Observable.FromAsync(ct => ExtractSourceAsync(request, targetLang, ct))
                        .SelectMany(extracted => PrepareContextStream(request, configuration, targetLang, modelName, extracted, id => activeJobId = id))
                        .SelectMany(ctx => ExecutePipeline(ctx).Finally(ctx.Dispose)))
                .Catch<JobProgress, OperationCanceledException>(_ =>
                    Observable.FromAsync(() => MarkTerminalStatusAsync(activeJobId, TranslationJobStatus.Cancelled, "Cancelled"))
                        .Select(_ => MakeProgress(request.MediaContext.ItemId, targetLang.CanonicalCode, modelName, JobStage.Cancelled, 0, 0, "Cancelled")))
                .Catch<JobProgress, Exception>(ex =>
                    Observable.FromAsync(() => MarkTerminalStatusAsync(activeJobId, TranslationJobStatus.Failed, ex.Message))
                        .SelectMany(_ => Observable.Concat(
                            Observable.Return(MakeProgress(request.MediaContext.ItemId, targetLang.CanonicalCode, modelName, JobStage.Failed, 0, 0, ex.Message)),
                            Observable.Throw<JobProgress>(ex))));
        });
    }

    private IObservable<PipelineContext> PrepareContextStream(
        TranslationRequest request,
        PluginConfiguration configuration,
        NormalizedLanguage targetLang,
        string modelName,
        ExtractedSourceSubtitle extracted,
        Action<long> onJobAllocated)
    {
        return Observable.FromAsync(async ct =>
        {
            var sourceLang = LanguageNormalizer.Normalize(extracted.LanguageCode);
            var totalCues = extracted.Cues.Count;

            var existingJob = await _store.GetJobAsync(
                request.MediaContext.ItemId,
                targetLang.CanonicalCode,
                modelName,
                ct).ConfigureAwait(false);

            if (!request.ForceRestart &&
                existingJob is { Status: TranslationJobStatus.Completed } &&
                string.Equals(existingJob.SourceHash, extracted.ContentHash, StringComparison.Ordinal))
            {
                var cachedCues = await _store.GetTranslatedCuesAsync(existingJob.JobId, ct).ConfigureAwait(false);
                if (cachedCues.Count == totalCues)
                {
                    onJobAllocated(existingJob.JobId);
                    return PipelineContext.CreateCacheHit(
                        request,
                        configuration,
                        existingJob.JobId,
                        sourceLang,
                        targetLang,
                        modelName,
                        extracted.Cues);
                }
            }

            var job = await _store.CreateOrResetJobAsync(
                request.MediaContext.ItemId,
                request.MediaContext.SeriesId,
                sourceLang.CanonicalCode,
                targetLang.CanonicalCode,
                modelName,
                extracted.ContentHash,
                request.ForceRestart,
                ct).ConfigureAwait(false);
            onJobAllocated(job.JobId);

            var checkpointCues = await _store.GetTranslatedCuesAsync(job.JobId, ct).ConfigureAwait(false);
            var completedIndices = checkpointCues.Select(static c => c.Index).ToHashSet();

            var effectiveConfig = CreateEffectiveConfiguration(configuration, modelName);
            var mainClient = _chatClientFactory.CreateClient(effectiveConfig, LlmModelSlot.Main);
            var fastClient = _chatClientFactory.CreateClient(effectiveConfig, LlmModelSlot.Fast);

            return PipelineContext.CreateActive(
                request,
                effectiveConfig,
                job.JobId,
                sourceLang,
                targetLang,
                modelName,
                extracted.Cues,
                completedIndices,
                mainClient,
                fastClient);
        });
    }

    private IObservable<JobProgress> ExecutePipeline(PipelineContext ctx)
    {
        if (ctx.IsCacheHit)
        {
            return DeliverStep(ctx)
                .Concat(Observable.Return(ctx.Progress(JobStage.Completed, ctx.TotalCues, "Loaded from cache")));
        }

        return GlossaryStep(ctx)
            .Concat(TranslateChunksStep(ctx))
            .Concat(RetryUntranslatedStep(ctx))
            .Concat(RefineStep(ctx))
            .Concat(MarkCompletedStep(ctx))
            .Concat(DeliverStep(ctx))
            .Concat(Observable.Return(ctx.Progress(JobStage.Completed, ctx.TotalCues, "Completed")));
    }

    private IObservable<JobProgress> GlossaryStep(PipelineContext ctx)
    {
        return Observable.Return(ctx.Progress(JobStage.BuildingGlossary, ctx.InitialCompleted, "Preparing series glossary and cast context"))
            .Concat(Observable.FromAsync(ct => LoadAndExtractGlossaryAsync(ctx, ct)).IgnoreElements().Select(_ => default(JobProgress)!));
    }

    private IObservable<JobProgress> TranslateChunksStep(PipelineContext ctx)
    {
        return Observable.Defer(() =>
        {
            var pendingChunks = SceneChunker
                .BuildChunks(ctx.SourceCues, ctx.Configuration.ChunkTargetLines, ctx.Configuration.SilenceGapSeconds)
                .Where(chunk => chunk.Cues.Any(cue => !ctx.CompletedIndices.Contains(cue.Index)))
                .ToArray();

            if (pendingChunks.Length == 0)
            {
                return Observable.Empty<JobProgress>();
            }

            return Observable.Return(ctx.Progress(JobStage.Translating, ctx.InitialCompleted, $"Translating {pendingChunks.Length} chunk(s)"))
                .Concat(
                    pendingChunks
                        .ToObservable()
                        .Select(chunk => Observable.FromAsync(ct => TranslateAndPersistChunkAsync(ctx, chunk, ct)))
                        .Merge(ctx.MaxConcurrency)
                        .Scan(ctx.InitialCompleted, static (acc, count) => acc + count)
                        .Select(done => ctx.Progress(JobStage.Translating, Math.Min(done, ctx.TotalCues), "Translating chunks")));
        });
    }

    private IObservable<JobProgress> RetryUntranslatedStep(PipelineContext ctx)
    {
        return Observable.FromAsync(async ct =>
        {
            var allTranslated = await _store.GetTranslatedCuesAsync(ctx.JobId, ct).ConfigureAwait(false);
            var suspectIndices = SubtitlePostProcessor.FindUntranslatedCueIndices(allTranslated, ctx.SourceLanguage, ctx.TargetLanguage);
            if (suspectIndices.Count == 0)
            {
                return;
            }

            var suspectSet = suspectIndices.ToHashSet();
            var retryCues = ctx.SourceCues.Where(c => suspectSet.Contains(c.Index)).ToArray();
            var retryChunk = new SubtitleChunk(0, retryCues, Array.Empty<SubtitleCue>(), Array.Empty<SubtitleCue>());
            await TranslateAndPersistChunkAsync(ctx, retryChunk, ct).ConfigureAwait(false);
        }).IgnoreElements().Select(_ => default(JobProgress)!);
    }

    private IObservable<JobProgress> RefineStep(PipelineContext ctx)
    {
        if (!ctx.Configuration.EnableRefinePass)
        {
            return Observable.Empty<JobProgress>();
        }

        return Observable.Return(ctx.Progress(JobStage.Refining, 0, "Running literary refinement pass"))
            .Concat(
                Observable.FromAsync(ct => _store.GetTranslatedCuesAsync(ctx.JobId, ct))
                    .SelectMany(cues =>
                    {
                        var safeBatch = Math.Clamp(ctx.Configuration.ChunkTargetLines, 10, 80);
                        return cues
                            .Chunk(safeBatch)
                            .ToObservable()
                            .Select(batch => Observable.FromAsync(ct => RefineBatchAsync(ctx, batch, ct)))
                            .Merge(ctx.MaxConcurrency)
                            .Scan(0, static (acc, count) => acc + count)
                            .Select(done => ctx.Progress(JobStage.Refining, Math.Min(done, ctx.TotalCues), "Refining subtitles"));
                    }));
    }

    private IObservable<JobProgress> MarkCompletedStep(PipelineContext ctx)
    {
        return Observable.FromAsync(ct => _store.UpdateJobStatusAsync(ctx.JobId, TranslationJobStatus.Completed, null, ct))
            .IgnoreElements()
            .Select(_ => default(JobProgress)!);
    }

    private IObservable<JobProgress> DeliverStep(PipelineContext ctx)
    {
        if (ctx.Request.OnDeliverAsync is null)
        {
            return Observable.Empty<JobProgress>();
        }

        return Observable.Return(ctx.Progress(JobStage.Saving, ctx.TotalCues, "Saving subtitle and refreshing library"))
            .Concat(
                Observable.FromAsync(async ct =>
                {
                    var cues = await _store.GetTranslatedCuesAsync(ctx.JobId, ct).ConfigureAwait(false);
                    await ctx.Request.OnDeliverAsync(cues, ct).ConfigureAwait(false);
                }).IgnoreElements().Select(_ => default(JobProgress)!));
    }

    private async Task<ExtractedSourceSubtitle> ExtractSourceAsync(
        TranslationRequest request,
        NormalizedLanguage targetLang,
        CancellationToken cancellationToken)
    {
        var extracted = await _sourceExtractor.ExtractAsync(
            request.MediaPath,
            targetLang.CanonicalCode,
            request.PreferredSourceLanguage,
            cancellationToken).ConfigureAwait(false);

        if (extracted is null || extracted.Cues.Count == 0)
        {
            throw new InvalidOperationException("No sidecar or embedded text subtitles found for this media item.");
        }

        return extracted;
    }

    private async Task LoadAndExtractGlossaryAsync(PipelineContext ctx, CancellationToken cancellationToken)
    {
        var seriesGlossary = await _store.GetGlossaryAsync(
            ctx.Request.MediaContext.SeriesId,
            ctx.SourceLanguage.CanonicalCode,
            ctx.TargetLanguage.CanonicalCode,
            cancellationToken).ConfigureAwait(false);

        var existingTerms = seriesGlossary?.Terms ?? Array.Empty<GlossaryTerm>();

        try
        {
            var extractedTerms = await _glossaryExtractor.ExtractIncrementalAsync(
                ctx.FastClient!,
                ctx.Request.MediaContext,
                ctx.SourceCues,
                ctx.SourceLanguage,
                ctx.TargetLanguage,
                existingTerms,
                cancellationToken).ConfigureAwait(false);

            if (extractedTerms.Count > 0)
            {
                await _store.UpsertGlossaryTermsAsync(
                    ctx.Request.MediaContext.SeriesId,
                    ctx.SourceLanguage.CanonicalCode,
                    ctx.TargetLanguage.CanonicalCode,
                    ctx.Request.MediaContext.SeriesName ?? ctx.Request.MediaContext.Title,
                    extractedTerms,
                    preserveExistingTargets: true,
                    cancellationToken).ConfigureAwait(false);

                seriesGlossary = await _store.GetGlossaryAsync(
                    ctx.Request.MediaContext.SeriesId,
                    ctx.SourceLanguage.CanonicalCode,
                    ctx.TargetLanguage.CanonicalCode,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Glossary pre-pass is best-effort; continue with any existing terms.
        }

        ctx.AllTerms = seriesGlossary?.Terms ?? existingTerms;
        ctx.StableSystemPrefix = BuildStableSystemPrefix(
            ctx.Request.MediaContext,
            ctx.SourceLanguage,
            ctx.TargetLanguage,
            ctx.AllTerms);
    }

    private async Task<int> TranslateAndPersistChunkAsync(
        PipelineContext ctx,
        SubtitleChunk chunk,
        CancellationToken cancellationToken)
    {
        var chunkText = string.Join("\n", chunk.Cues.Select(static c => c.Text));
        var matchedTerms = GlossaryFilter.MatchChunkTerms(ctx.AllTerms, chunkText);
        var glossaryBlock = GlossaryFilter.BuildChunkGlossaryBlock(matchedTerms);

        var translatedMap = await TranslateCuesWithHalvingAsync(
            ctx.MainClient!,
            chunk.Cues,
            chunk.PreviousContext,
            chunk.NextPreview,
            ctx.StableSystemPrefix,
            glossaryBlock,
            cancellationToken).ConfigureAwait(false);

        var bilingualCues = chunk.Cues
            .Select(cue =>
            {
                var translated = translatedMap.TryGetValue(cue.Index, out var text) ? text : cue.Text;
                var cleaned = SubtitlePostProcessor.CleanTranslatedText(translated, ctx.TargetLanguage);
                return new BilingualCue(cue.Index, cue.Start, cue.End, cue.Text, cleaned);
            })
            .ToArray();

        await _store.SaveTranslatedCuesAsync(ctx.JobId, bilingualCues, cancellationToken).ConfigureAwait(false);
        return bilingualCues.Length;
    }

    private async Task<int> RefineBatchAsync(
        PipelineContext ctx,
        BilingualCue[] batch,
        CancellationToken cancellationToken)
    {
        var input = batch.ToDictionary(
            static c => c.Index.ToString(CultureInfo.InvariantCulture),
            static c => new { source = c.SourceText, draft = c.TranslatedText }
        );

        var response = await ctx.MainClient!.GetResponseAsync(
            [
                new ChatMessage(
                    ChatRole.System,
                    ctx.StableSystemPrefix + "\n\nYou are refining draft subtitles to sound natural, concise, and idiomatic while staying faithful to the source and glossary. Return ONLY a JSON object mapping each cue id string to its polished subtitle line."),
                new ChatMessage(ChatRole.User, JsonSerializer.Serialize(input))
            ],
            new ChatOptions
            {
                Temperature = 0.2f,
                ResponseFormat = ChatResponseFormat.Json
            },
            cancellationToken).ConfigureAwait(false);

        var json = LlmJsonParser.ExtractJsonPayload(response.Text ?? string.Empty);
        Dictionary<string, string>? refined = null;
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                refined = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            }
            catch (JsonException)
            {
                refined = null;
            }
        }

        if (refined is not null)
        {
            var updated = batch
                .Select(c => refined.TryGetValue(c.Index.ToString(CultureInfo.InvariantCulture), out var text) && !string.IsNullOrWhiteSpace(text)
                    ? c with { TranslatedText = SubtitlePostProcessor.CleanTranslatedText(text, ctx.TargetLanguage) }
                    : c)
                .ToArray();

            await _store.SaveTranslatedCuesAsync(ctx.JobId, updated, cancellationToken).ConfigureAwait(false);
        }

        return batch.Length;
    }

    private async Task MarkTerminalStatusAsync(long? jobId, TranslationJobStatus status, string? error)
    {
        if (jobId.HasValue)
        {
            await _store.UpdateJobStatusAsync(jobId.Value, status, error, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static async Task<Dictionary<int, string>> TranslateCuesWithHalvingAsync(
        IChatClient chatClient,
        IReadOnlyList<SubtitleCue> cues,
        IReadOnlyList<SubtitleCue> prevContext,
        IReadOnlyList<SubtitleCue> nextPreview,
        string stableSystemPrefix,
        string glossaryBlock,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await RequestBatchTranslationAsync(
                chatClient,
                cues,
                prevContext,
                nextPreview,
                stableSystemPrefix,
                glossaryBlock,
                cancellationToken).ConfigureAwait(false);

            if (cues.All(c => result.TryGetValue(c.Index, out var value) && !string.IsNullOrWhiteSpace(value)))
            {
                return result;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            if (cues.Count <= 1)
            {
                throw;
            }
        }

        if (cues.Count == 1)
        {
            var single = await RequestBatchTranslationAsync(
                chatClient,
                cues,
                Array.Empty<SubtitleCue>(),
                Array.Empty<SubtitleCue>(),
                stableSystemPrefix,
                glossaryBlock,
                cancellationToken).ConfigureAwait(false);

            return single.TryGetValue(cues[0].Index, out var translated) && !string.IsNullOrWhiteSpace(translated)
                ? single
                : new Dictionary<int, string> { [cues[0].Index] = cues[0].Text };
        }

        var mid = cues.Count / 2;
        var leftCues = cues.Take(mid).ToArray();
        var rightCues = cues.Skip(mid).ToArray();

        var leftMap = await TranslateCuesWithHalvingAsync(
            chatClient,
            leftCues,
            prevContext,
            rightCues.Take(3).ToArray(),
            stableSystemPrefix,
            glossaryBlock,
            cancellationToken).ConfigureAwait(false);

        var rightMap = await TranslateCuesWithHalvingAsync(
            chatClient,
            rightCues,
            leftCues.TakeLast(3).ToArray(),
            nextPreview,
            stableSystemPrefix,
            glossaryBlock,
            cancellationToken).ConfigureAwait(false);

        foreach (var pair in rightMap)
        {
            leftMap[pair.Key] = pair.Value;
        }

        return leftMap;
    }

    private static async Task<Dictionary<int, string>> RequestBatchTranslationAsync(
        IChatClient chatClient,
        IReadOnlyList<SubtitleCue> cues,
        IReadOnlyList<SubtitleCue> prevContext,
        IReadOnlyList<SubtitleCue> nextPreview,
        string stableSystemPrefix,
        string glossaryBlock,
        CancellationToken cancellationToken)
    {
        var userSb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(glossaryBlock))
        {
            userSb.AppendLine(glossaryBlock);
            userSb.AppendLine();
        }

        if (prevContext.Count > 0)
        {
            userSb.AppendLine("# PREVIOUS CONTEXT (READ-ONLY, DO NOT TRANSLATE)");
            foreach (var item in prevContext)
            {
                userSb.Append("- ").AppendLine(item.Text.Replace('\n', ' '));
            }

            userSb.AppendLine();
        }

        if (nextPreview.Count > 0)
        {
            userSb.AppendLine("# NEXT PREVIEW (READ-ONLY, DO NOT TRANSLATE)");
            foreach (var item in nextPreview)
            {
                userSb.Append("- ").AppendLine(item.Text.Replace('\n', ' '));
            }

            userSb.AppendLine();
        }

        var inputMap = cues.ToDictionary(
            static c => c.Index.ToString(CultureInfo.InvariantCulture),
            static c => c.Text
        );
        userSb.AppendLine("# LINES TO TRANSLATE (RETURN STRICT JSON OBJECT WITH IDENTICAL KEYS)");
        userSb.AppendLine(JsonSerializer.Serialize(inputMap));

        var response = await chatClient.GetResponseAsync(
            [
                new ChatMessage(ChatRole.System, stableSystemPrefix),
                new ChatMessage(ChatRole.User, userSb.ToString())
            ],
            new ChatOptions
            {
                Temperature = 0.2f,
                ResponseFormat = ChatResponseFormat.Json
            },
            cancellationToken).ConfigureAwait(false);

        var json = LlmJsonParser.ExtractJsonPayload(response.Text ?? string.Empty);
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new InvalidOperationException("LLM returned empty or non-JSON translation output.");
        }

        var rawDict = JsonSerializer.Deserialize<Dictionary<string, string>>(json)
            ?? throw new InvalidOperationException("Failed to deserialize translation map.");

        var parsed = new Dictionary<int, string>(rawDict.Count);
        foreach (var (key, value) in rawDict)
        {
            if (int.TryParse(key, out var index) && !string.IsNullOrWhiteSpace(value))
            {
                parsed[index] = value.Trim();
            }
        }

        return parsed;
    }

    private static PluginConfiguration CreateEffectiveConfiguration(PluginConfiguration configuration, string modelName)
    {
        if (string.Equals(modelName, configuration.MainModel.Trim(), StringComparison.Ordinal))
        {
            return configuration;
        }

        return new PluginConfiguration
        {
            BaseUrl = configuration.BaseUrl,
            ApiKeys = configuration.ApiKeys,
            MainModel = modelName,
            FastModel = configuration.FastModel,
            DefaultTargetLanguage = configuration.DefaultTargetLanguage,
            EnableWebUiIntegration = configuration.EnableWebUiIntegration,
            MaxConcurrency = configuration.MaxConcurrency,
            TimeoutSeconds = configuration.TimeoutSeconds,
            EnableRefinePass = configuration.EnableRefinePass,
            ChunkTargetLines = configuration.ChunkTargetLines,
            SilenceGapSeconds = configuration.SilenceGapSeconds,
            BilingualOrder = configuration.BilingualOrder
        };
    }

    private static string BuildStableSystemPrefix(
        MediaContext mediaContext,
        NormalizedLanguage sourceLang,
        NormalizedLanguage targetLang,
        IReadOnlyList<GlossaryTerm> allTerms)
    {
        var sb = new StringBuilder();
        sb.AppendLine(
            CultureInfo.InvariantCulture,
            $"You are an expert subtitle translator localizing dialogue from {sourceLang.DisplayName} into natural, concise {targetLang.DisplayName}."
        );
        sb.AppendLine("Rules:");
        sb.AppendLine("- Preserve timing alignment: return a strict JSON object with the exact same numeric string keys as input.");
        sb.AppendLine("- Never merge, drop, or reorder keys.");
        sb.AppendLine("- Keep subtitle lines natural, spoken, and concise for comfortable on-screen reading.");
        sb.AppendLine("- Follow all glossary terms and character genders strictly.");
        sb.AppendLine();

        sb.AppendLine("# SHOW CONTEXT");
        sb.Append("Title: ").AppendLine(mediaContext.Title);
        if (!string.IsNullOrWhiteSpace(mediaContext.SeriesName))
        {
            sb.Append("Series: ").AppendLine(mediaContext.SeriesName);
        }

        if (mediaContext.Genres is { Count: > 0 })
        {
            sb.Append("Genres: ").AppendLine(string.Join(", ", mediaContext.Genres));
        }

        if (!string.IsNullOrWhiteSpace(mediaContext.SeriesOverview))
        {
            sb.Append("Series Synopsis: ").AppendLine(mediaContext.SeriesOverview);
        }

        if (!string.IsNullOrWhiteSpace(mediaContext.Overview))
        {
            sb.Append("Episode Synopsis: ").AppendLine(mediaContext.Overview);
        }

        var castBlock = GlossaryFilter.BuildCastBlock(allTerms);
        if (!string.IsNullOrWhiteSpace(castBlock))
        {
            sb.AppendLine();
            sb.AppendLine(castBlock);
        }

        return sb.ToString().TrimEnd();
    }

    private static JobProgress MakeProgress(
        Guid itemId,
        string targetLang,
        string modelName,
        JobStage stage,
        int completed,
        int total,
        string? message) =>
        new(itemId, targetLang, modelName, stage, completed, total, message);

    private sealed class PipelineContext : IDisposable
    {
        private PipelineContext(
            TranslationRequest request,
            PluginConfiguration configuration,
            long jobId,
            NormalizedLanguage sourceLanguage,
            NormalizedLanguage targetLanguage,
            string modelName,
            IReadOnlyList<SubtitleCue> sourceCues,
            HashSet<int> completedIndices,
            IChatClient? mainClient,
            IChatClient? fastClient,
            bool isCacheHit)
        {
            Request = request;
            Configuration = configuration;
            JobId = jobId;
            SourceLanguage = sourceLanguage;
            TargetLanguage = targetLanguage;
            ModelName = modelName;
            SourceCues = sourceCues;
            CompletedIndices = completedIndices;
            MainClient = mainClient;
            FastClient = fastClient;
            IsCacheHit = isCacheHit;
        }

        public TranslationRequest Request { get; }

        public PluginConfiguration Configuration { get; }

        public long JobId { get; }

        public NormalizedLanguage SourceLanguage { get; }

        public NormalizedLanguage TargetLanguage { get; }

        public string ModelName { get; }

        public IReadOnlyList<SubtitleCue> SourceCues { get; }

        public HashSet<int> CompletedIndices { get; }

        public IChatClient? MainClient { get; }

        public IChatClient? FastClient { get; }

        public bool IsCacheHit { get; }

        public int TotalCues => SourceCues.Count;

        public int InitialCompleted => CompletedIndices.Count;

        public int MaxConcurrency => Math.Clamp(Configuration.MaxConcurrency, 1, 16);

        public IReadOnlyList<GlossaryTerm> AllTerms { get; set; } = Array.Empty<GlossaryTerm>();

        public string StableSystemPrefix { get; set; } = string.Empty;

        public JobProgress Progress(JobStage stage, int completed, string? message = null) =>
            new(Request.MediaContext.ItemId, TargetLanguage.CanonicalCode, ModelName, stage, completed, TotalCues, message);

        public static PipelineContext CreateCacheHit(
            TranslationRequest request,
            PluginConfiguration configuration,
            long jobId,
            NormalizedLanguage sourceLanguage,
            NormalizedLanguage targetLanguage,
            string modelName,
            IReadOnlyList<SubtitleCue> sourceCues) =>
            new(request, configuration, jobId, sourceLanguage, targetLanguage, modelName, sourceCues, new HashSet<int>(), null, null, isCacheHit: true);

        public static PipelineContext CreateActive(
            TranslationRequest request,
            PluginConfiguration configuration,
            long jobId,
            NormalizedLanguage sourceLanguage,
            NormalizedLanguage targetLanguage,
            string modelName,
            IReadOnlyList<SubtitleCue> sourceCues,
            HashSet<int> completedIndices,
            IChatClient mainClient,
            IChatClient fastClient) =>
            new(request, configuration, jobId, sourceLanguage, targetLanguage, modelName, sourceCues, completedIndices, mainClient, fastClient, isCacheHit: false);

        public void Dispose()
        {
            MainClient?.Dispose();
            FastClient?.Dispose();
        }
    }
}
