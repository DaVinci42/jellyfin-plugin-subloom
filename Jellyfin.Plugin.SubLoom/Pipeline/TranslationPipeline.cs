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
        return Observable.Create<JobProgress>(async (observer, ct) =>
        {
            var targetLang = LanguageNormalizer.Normalize(request.TargetLanguage);
            var modelName = string.IsNullOrWhiteSpace(request.ModelOverride)
                ? configuration.MainModel.Trim()
                : request.ModelOverride.Trim();
            long? activeJobId = null;

            try
            {
                observer.OnNext(new JobProgress(
                    request.MediaContext.ItemId,
                    targetLang.CanonicalCode,
                    modelName,
                    JobStage.ExtractingSource,
                    0,
                    0,
                    "Extracting source subtitles"));

                var extracted = await _sourceExtractor.ExtractAsync(
                    request.MediaPath,
                    targetLang.CanonicalCode,
                    request.PreferredSourceLanguage,
                    ct).ConfigureAwait(false);

                if (extracted is null || extracted.Cues.Count == 0)
                {
                    throw new InvalidOperationException("No sidecar or embedded text subtitles found for this media item.");
                }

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
                        observer.OnNext(new JobProgress(
                            request.MediaContext.ItemId,
                            targetLang.CanonicalCode,
                            modelName,
                            JobStage.Completed,
                            totalCues,
                            totalCues,
                            "Loaded from cache"));
                        observer.OnCompleted();
                        return;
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
                activeJobId = job.JobId;

                var checkpointCues = await _store.GetTranslatedCuesAsync(job.JobId, ct).ConfigureAwait(false);
                var completedByIndex = checkpointCues.ToDictionary(static c => c.Index);

                observer.OnNext(new JobProgress(
                    request.MediaContext.ItemId,
                    targetLang.CanonicalCode,
                    modelName,
                    JobStage.BuildingGlossary,
                    completedByIndex.Count,
                    totalCues,
                    "Preparing series glossary and cast context"));

                var effectiveConfig = string.Equals(modelName, configuration.MainModel.Trim(), StringComparison.Ordinal)
                    ? configuration
                    : new PluginConfiguration
                    {
                        BaseUrl = configuration.BaseUrl,
                        ApiKeys = configuration.ApiKeys,
                        MainModel = modelName,
                        FastModel = configuration.FastModel,
                        MaxConcurrency = configuration.MaxConcurrency,
                        TimeoutSeconds = configuration.TimeoutSeconds,
                        EnableRefinePass = configuration.EnableRefinePass,
                        ChunkTargetLines = configuration.ChunkTargetLines,
                        SilenceGapSeconds = configuration.SilenceGapSeconds,
                        BilingualOrder = configuration.BilingualOrder,
                        AssFontName = configuration.AssFontName,
                        AssPrimaryFontSize = configuration.AssPrimaryFontSize,
                        AssSecondaryFontSize = configuration.AssSecondaryFontSize,
                        AssSecondaryColor = configuration.AssSecondaryColor
                    };

                using var mainClient = _chatClientFactory.CreateClient(effectiveConfig, LlmModelSlot.Main);
                using var fastClient = _chatClientFactory.CreateClient(effectiveConfig, LlmModelSlot.Fast);

                var seriesGlossary = await _store.GetGlossaryAsync(
                    request.MediaContext.SeriesId,
                    sourceLang.CanonicalCode,
                    targetLang.CanonicalCode,
                    ct).ConfigureAwait(false);
                var existingTerms = seriesGlossary?.Terms ?? Array.Empty<GlossaryTerm>();

                try
                {
                    var extractedTerms = await _glossaryExtractor.ExtractIncrementalAsync(
                        fastClient,
                        request.MediaContext,
                        extracted.Cues,
                        sourceLang,
                        targetLang,
                        existingTerms,
                        ct).ConfigureAwait(false);

                    if (extractedTerms.Count > 0)
                    {
                        await _store.UpsertGlossaryTermsAsync(
                            request.MediaContext.SeriesId,
                            sourceLang.CanonicalCode,
                            targetLang.CanonicalCode,
                            request.MediaContext.SeriesName ?? request.MediaContext.Title,
                            extractedTerms,
                            preserveExistingTargets: true,
                            ct).ConfigureAwait(false);

                        seriesGlossary = await _store.GetGlossaryAsync(
                            request.MediaContext.SeriesId,
                            sourceLang.CanonicalCode,
                            targetLang.CanonicalCode,
                            ct).ConfigureAwait(false);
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

                var allTerms = seriesGlossary?.Terms ?? existingTerms;
                var stableSystemPrefix = BuildStableSystemPrefix(
                    request.MediaContext,
                    sourceLang,
                    targetLang,
                    allTerms);

                var chunks = SceneChunker.BuildChunks(
                    extracted.Cues,
                    configuration.ChunkTargetLines,
                    configuration.SilenceGapSeconds);

                var pendingChunks = chunks
                    .Where(chunk => chunk.Cues.Any(cue => !completedByIndex.ContainsKey(cue.Index)))
                    .ToArray();

                var completedCount = completedByIndex.Count;
                observer.OnNext(new JobProgress(
                    request.MediaContext.ItemId,
                    targetLang.CanonicalCode,
                    modelName,
                    JobStage.Translating,
                    completedCount,
                    totalCues,
                    $"Translating {pendingChunks.Length} chunk(s)"));

                var maxConcurrency = Math.Clamp(configuration.MaxConcurrency, 1, 16);

                if (pendingChunks.Length > 0)
                {
                    var chunkStream = pendingChunks
                        .ToObservable()
                        .Select(chunk => Observable.FromAsync(innerCt => TranslateAndPersistChunkAsync(
                            mainClient,
                            job.JobId,
                            chunk,
                            stableSystemPrefix,
                            allTerms,
                            targetLang,
                            innerCt)))
                        .Merge(maxConcurrency);

                    var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var subscription = chunkStream.Subscribe(
                        translatedBatch =>
                        {
                            var nowDone = Interlocked.Add(ref completedCount, translatedBatch.Count);
                            observer.OnNext(new JobProgress(
                                request.MediaContext.ItemId,
                                targetLang.CanonicalCode,
                                modelName,
                                JobStage.Translating,
                                Math.Min(nowDone, totalCues),
                                totalCues,
                                "Translating chunks"));
                        },
                        ex => tcs.TrySetException(ex),
                        () => tcs.TrySetResult());

                    using var cancelReg = ct.Register(() =>
                    {
                        subscription.Dispose();
                        tcs.TrySetCanceled(ct);
                    });

                    await tcs.Task.ConfigureAwait(false);
                }

                var allTranslated = await _store.GetTranslatedCuesAsync(job.JobId, ct).ConfigureAwait(false);
                var suspectIndices = SubtitlePostProcessor.FindUntranslatedCueIndices(allTranslated, sourceLang, targetLang);
                if (suspectIndices.Count > 0)
                {
                    var suspectSet = suspectIndices.ToHashSet();
                    var retryCues = extracted.Cues.Where(c => suspectSet.Contains(c.Index)).ToArray();
                    var retryChunk = new SubtitleChunk(0, retryCues, Array.Empty<SubtitleCue>(), Array.Empty<SubtitleCue>());
                    await TranslateAndPersistChunkAsync(
                        mainClient,
                        job.JobId,
                        retryChunk,
                        stableSystemPrefix,
                        allTerms,
                        targetLang,
                        ct).ConfigureAwait(false);
                    allTranslated = await _store.GetTranslatedCuesAsync(job.JobId, ct).ConfigureAwait(false);
                }

                if (configuration.EnableRefinePass && allTranslated.Count > 0)
                {
                    observer.OnNext(new JobProgress(
                        request.MediaContext.ItemId,
                        targetLang.CanonicalCode,
                        modelName,
                        JobStage.Refining,
                        0,
                        totalCues,
                        "Running literary refinement pass"));

                    await RunRefinePassAsync(
                        mainClient,
                        job.JobId,
                        allTranslated,
                        stableSystemPrefix,
                        targetLang,
                        configuration.ChunkTargetLines,
                        maxConcurrency,
                        refinedCount => observer.OnNext(new JobProgress(
                            request.MediaContext.ItemId,
                            targetLang.CanonicalCode,
                            modelName,
                            JobStage.Refining,
                            Math.Min(refinedCount, totalCues),
                            totalCues,
                            "Refining subtitles")),
                        ct).ConfigureAwait(false);
                }

                await _store.UpdateJobStatusAsync(job.JobId, TranslationJobStatus.Completed, null, ct).ConfigureAwait(false);
                observer.OnNext(new JobProgress(
                    request.MediaContext.ItemId,
                    targetLang.CanonicalCode,
                    modelName,
                    JobStage.Completed,
                    totalCues,
                    totalCues,
                    "Completed"));
                observer.OnCompleted();
            }
            catch (OperationCanceledException)
            {
                if (activeJobId.HasValue)
                {
                    await _store.UpdateJobStatusAsync(activeJobId.Value, TranslationJobStatus.Cancelled, "Cancelled", CancellationToken.None).ConfigureAwait(false);
                }

                observer.OnNext(new JobProgress(
                    request.MediaContext.ItemId,
                    targetLang.CanonicalCode,
                    modelName,
                    JobStage.Cancelled,
                    0,
                    0,
                    "Cancelled"));
                observer.OnCompleted();
            }
            catch (Exception ex)
            {
                if (activeJobId.HasValue)
                {
                    await _store.UpdateJobStatusAsync(activeJobId.Value, TranslationJobStatus.Failed, ex.Message, CancellationToken.None).ConfigureAwait(false);
                }

                observer.OnNext(new JobProgress(
                    request.MediaContext.ItemId,
                    targetLang.CanonicalCode,
                    modelName,
                    JobStage.Failed,
                    0,
                    0,
                    ex.Message));
                observer.OnError(ex);
            }
        });
    }

    private async Task<IReadOnlyList<BilingualCue>> TranslateAndPersistChunkAsync(
        IChatClient chatClient,
        long jobId,
        SubtitleChunk chunk,
        string stableSystemPrefix,
        IReadOnlyList<GlossaryTerm> allTerms,
        NormalizedLanguage targetLang,
        CancellationToken cancellationToken)
    {
        var chunkText = string.Join("\n", chunk.Cues.Select(static c => c.Text));
        var matchedTerms = GlossaryFilter.MatchChunkTerms(allTerms, chunkText);
        var glossaryBlock = GlossaryFilter.BuildChunkGlossaryBlock(matchedTerms);

        var translatedMap = await TranslateCuesWithHalvingAsync(
            chatClient,
            chunk.Cues,
            chunk.PreviousContext,
            chunk.NextPreview,
            stableSystemPrefix,
            glossaryBlock,
            targetLang,
            cancellationToken).ConfigureAwait(false);

        var bilingualCues = chunk.Cues
            .Select(cue =>
            {
                var translated = translatedMap.TryGetValue(cue.Index, out var text) ? text : cue.Text;
                var cleaned = SubtitlePostProcessor.CleanTranslatedText(translated, targetLang);
                return new BilingualCue(cue.Index, cue.Start, cue.End, cue.Text, cleaned);
            })
            .ToArray();

        await _store.SaveTranslatedCuesAsync(jobId, bilingualCues, cancellationToken).ConfigureAwait(false);
        return bilingualCues;
    }

    private static async Task<Dictionary<int, string>> TranslateCuesWithHalvingAsync(
        IChatClient chatClient,
        IReadOnlyList<SubtitleCue> cues,
        IReadOnlyList<SubtitleCue> prevContext,
        IReadOnlyList<SubtitleCue> nextPreview,
        string stableSystemPrefix,
        string glossaryBlock,
        NormalizedLanguage targetLang,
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

            if (single.TryGetValue(cues[0].Index, out var translated) && !string.IsNullOrWhiteSpace(translated))
            {
                return single;
            }

            return new Dictionary<int, string> { [cues[0].Index] = cues[0].Text };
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
            targetLang,
            cancellationToken).ConfigureAwait(false);

        var rightMap = await TranslateCuesWithHalvingAsync(
            chatClient,
            rightCues,
            leftCues.TakeLast(3).ToArray(),
            nextPreview,
            stableSystemPrefix,
            glossaryBlock,
            targetLang,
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

        var inputMap = cues.ToDictionary(static c => c.Index.ToString(), static c => c.Text);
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

    private async Task RunRefinePassAsync(
        IChatClient chatClient,
        long jobId,
        IReadOnlyList<BilingualCue> cues,
        string stableSystemPrefix,
        NormalizedLanguage targetLang,
        int batchSize,
        int maxConcurrency,
        Action<int> onProgress,
        CancellationToken cancellationToken)
    {
        var safeBatch = Math.Clamp(batchSize, 10, 80);
        var batches = cues.Chunk(safeBatch).ToArray();
        var done = 0;

        var stream = batches
            .ToObservable()
            .Select(batch => Observable.FromAsync(async ct =>
            {
                var input = batch.ToDictionary(
                    static c => c.Index.ToString(),
                    static c => new { source = c.SourceText, draft = c.TranslatedText });

                var response = await chatClient.GetResponseAsync(
                    [
                        new ChatMessage(
                            ChatRole.System,
                            stableSystemPrefix + "\n\nYou are refining draft subtitles to sound natural, concise, and idiomatic while staying faithful to the source and glossary. Return ONLY a JSON object mapping each cue id string to its polished subtitle line."),
                        new ChatMessage(ChatRole.User, JsonSerializer.Serialize(input))
                    ],
                    new ChatOptions
                    {
                        Temperature = 0.2f,
                        ResponseFormat = ChatResponseFormat.Json
                    },
                    ct).ConfigureAwait(false);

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
                        .Select(c => refined.TryGetValue(c.Index.ToString(), out var text) && !string.IsNullOrWhiteSpace(text)
                            ? c with { TranslatedText = SubtitlePostProcessor.CleanTranslatedText(text, targetLang) }
                            : c)
                        .ToArray();

                    await _store.SaveTranslatedCuesAsync(jobId, updated, ct).ConfigureAwait(false);
                }

                return batch.Length;
            }))
            .Merge(maxConcurrency);

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sub = stream.Subscribe(
            count => onProgress(Interlocked.Add(ref done, count)),
            ex => tcs.TrySetException(ex),
            () => tcs.TrySetResult());

        using var reg = cancellationToken.Register(() =>
        {
            sub.Dispose();
            tcs.TrySetCanceled(cancellationToken);
        });

        await tcs.Task.ConfigureAwait(false);
    }

    private static string BuildStableSystemPrefix(
        MediaContext mediaContext,
        NormalizedLanguage sourceLang,
        NormalizedLanguage targetLang,
        IReadOnlyList<GlossaryTerm> allTerms)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"You are an expert subtitle translator localizing dialogue from {sourceLang.DisplayName} into natural, concise {targetLang.DisplayName}.");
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
}
