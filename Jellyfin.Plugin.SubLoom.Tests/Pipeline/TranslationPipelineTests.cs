using System.Text.Json;
using Jellyfin.Plugin.SubLoom.Configuration;
using Jellyfin.Plugin.SubLoom.Context;
using Jellyfin.Plugin.SubLoom.Llm;
using Jellyfin.Plugin.SubLoom.Pipeline;
using Jellyfin.Plugin.SubLoom.Storage;
using Jellyfin.Plugin.SubLoom.Subtitles;
using Microsoft.Extensions.AI;
using Xunit;

namespace Jellyfin.Plugin.SubLoom.Tests.Pipeline;

public sealed class TranslationPipelineTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SubLoomStore _store;

    public TranslationPipelineTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"subloom-pipe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _store = new SubLoomStore(Path.Combine(_tempDir, "subloom.db"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void SceneChunker_SplitsOnSilenceGapAndBuildsSlidingWindows()
    {
        var cues = new List<SubtitleCue>();
        var cursor = TimeSpan.Zero;
        for (var i = 1; i <= 12; i++)
        {
            cues.Add(new SubtitleCue(i, cursor, cursor + TimeSpan.FromSeconds(1), $"Line {i}"));
            cursor += i == 6 ? TimeSpan.FromSeconds(5) : TimeSpan.FromSeconds(1.2);
        }

        var chunks = SceneChunker.BuildChunks(cues, targetLines: 8, silenceGapSeconds: 2.5, prevContextCount: 2, nextPreviewCount: 2);

        Assert.Equal(2, chunks.Count);
        Assert.Equal(6, chunks[0].Cues.Count);
        Assert.Equal(2, chunks[0].NextPreview.Count);
        Assert.Equal(7, chunks[0].NextPreview[0].Index);
        Assert.Equal(2, chunks[1].PreviousContext.Count);
        Assert.Equal(5, chunks[1].PreviousContext[0].Index);
    }

    [Fact]
    public async Task Pipeline_HalvesBatchOnFailureAndResumesFromCheckpoint()
    {
        var cues = Enumerable.Range(1, 4)
            .Select(i => new SubtitleCue(i, TimeSpan.FromSeconds(i * 2), TimeSpan.FromSeconds(i * 2 + 1), $"Hello Lumon line {i}"))
            .ToArray();

        var sourceExtractor = new StubSourceExtractor(new ExtractedSourceSubtitle("en", cues, "hash-abc", "sidecar:test.eng.srt"));
        var translationCalls = 0;

        var factory = new StubChatClientFactory(_ => new StubChatClient((messages, _) =>
        {
            var userText = messages.Last().Text ?? string.Empty;
            if (userText.Contains("# SUBTITLE EXCERPTS", StringComparison.Ordinal))
            {
                return new ChatResponse(new ChatMessage(
                    ChatRole.Assistant,
                    """{"terms":[{"source":"Lumon","target":"卢蒙","category":"organization","gender":null}]}"""));
            }

            Interlocked.Increment(ref translationCalls);
            var jsonLine = userText.Split('\n', StringSplitOptions.RemoveEmptyEntries).Last();
            var input = JsonSerializer.Deserialize<Dictionary<string, string>>(jsonLine)!;

            if (input.Count > 2)
            {
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "not valid json"));
            }

            var output = input.ToDictionary(kv => kv.Key, kv => $"译文-{kv.Key}。");
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, JsonSerializer.Serialize(output)));
        }));

        var pipeline = new TranslationPipeline(sourceExtractor, _store, factory, new GlossaryExtractor());
        using var coordinator = new JobCoordinator(pipeline, _store);

        var request = new TranslationRequest(
            new MediaContext(Guid.NewGuid(), Guid.NewGuid(), "Episode 1", SeriesName: "Severance"),
            "dummy.mkv",
            "zh-CN");

        var config = new PluginConfiguration
        {
            ChunkTargetLines = 10,
            MaxConcurrency = 2
        };

        var result = await coordinator.RunAndWaitForCuesAsync(request, config);

        Assert.Equal(4, result.Count);
        Assert.All(result, c => Assert.Equal($"译文-{c.Index}", c.TranslatedText));
        Assert.True(translationCalls >= 3);

        var callsBeforeCacheHit = translationCalls;
        var cachedResult = await coordinator.RunAndWaitForCuesAsync(request, config);

        Assert.Equal(4, cachedResult.Count);
        Assert.Equal(callsBeforeCacheHit, translationCalls);

        var newModelConfig = new PluginConfiguration
        {
            MainModel = "qwen3:14b",
            ChunkTargetLines = 10,
            MaxConcurrency = 2
        };
        var newModelResult = await coordinator.RunAndWaitForCuesAsync(request, newModelConfig);

        Assert.Equal(4, newModelResult.Count);
        Assert.True(translationCalls > callsBeforeCacheHit);
    }

    [Fact]
    public async Task JobCoordinator_DeduplicatesConcurrentRequests()
    {
        var cues = new[]
        {
            new SubtitleCue(1, TimeSpan.Zero, TimeSpan.FromSeconds(2), "Line one"),
            new SubtitleCue(2, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), "Line two")
        };

        var sourceExtractor = new StubSourceExtractor(new ExtractedSourceSubtitle("en", cues, "hash-dedup", "sidecar:test.srt"));
        var llmCalls = 0;

        var factory = new StubChatClientFactory(_ => new StubChatClient(async (messages, ct) =>
        {
            var userText = messages.Last().Text ?? string.Empty;
            if (userText.Contains("# SUBTITLE EXCERPTS", StringComparison.Ordinal))
            {
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, """{"terms":[]}"""));
            }

            Interlocked.Increment(ref llmCalls);
            await Task.Delay(80, ct);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, """{"1":"第一行","2":"第二行"}"""));
        }));

        var pipeline = new TranslationPipeline(sourceExtractor, _store, factory, new GlossaryExtractor());
        using var coordinator = new JobCoordinator(pipeline, _store);

        var request = new TranslationRequest(
            new MediaContext(Guid.NewGuid(), Guid.NewGuid(), "Movie"),
            "movie.mkv",
            "zh-Hans");
        var config = new PluginConfiguration();

        var task1 = coordinator.RunAndWaitForCuesAsync(request, config);
        var task2 = coordinator.RunAndWaitForCuesAsync(request, config);

        var results = await Task.WhenAll(task1, task2);

        Assert.Equal(1, llmCalls);
        Assert.Equal(2, results[0].Count);
        Assert.Equal(2, results[1].Count);
    }

    [Fact]
    public async Task Pipeline_ExecutesSavingStageInsideReactiveStream()
    {
        var cues = new[]
        {
            new SubtitleCue(1, TimeSpan.Zero, TimeSpan.FromSeconds(2), "Hello world")
        };

        var sourceExtractor = new StubSourceExtractor(new ExtractedSourceSubtitle("en", cues, "hash-save", "sidecar:test.srt"));
        var factory = new StubChatClientFactory(_ => new StubChatClient((messages, _) =>
        {
            var userText = messages.Last().Text ?? string.Empty;
            return userText.Contains("# SUBTITLE EXCERPTS", StringComparison.Ordinal)
                ? new ChatResponse(new ChatMessage(ChatRole.Assistant, """{"terms":[]}"""))
                : new ChatResponse(new ChatMessage(ChatRole.Assistant, """{"1":"你好世界"}"""));
        }));

        var stages = new List<JobStage>();
        var deliveredCount = 0;

        var pipeline = new TranslationPipeline(sourceExtractor, _store, factory, new GlossaryExtractor());
        using var coordinator = new JobCoordinator(pipeline, _store);

        var request = new TranslationRequest(
            new MediaContext(Guid.NewGuid(), Guid.NewGuid(), "Movie"),
            "movie.mkv",
            "zh-Hans",
            OnDeliverAsync: (deliveredCues, _) =>
            {
                deliveredCount = deliveredCues.Count;
                return Task.CompletedTask;
            });

        var done = new ManualResetEventSlim(false);
        using var sub = pipeline.Run(request, new PluginConfiguration()).Subscribe(
            p => stages.Add(p.Stage),
            _ => done.Set(),
            () => done.Set());

        Assert.True(done.Wait(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, deliveredCount);
        Assert.Contains(JobStage.ExtractingSource, stages);
        Assert.Contains(JobStage.Translating, stages);
        Assert.Contains(JobStage.Saving, stages);
        Assert.Equal(JobStage.Completed, stages[^1]);
    }

    [Fact]
    public async Task JobCoordinator_RetainsRecentFailureAndContinuesSequentialBatchOnError()
    {
        var cues = new[]
        {
            new SubtitleCue(1, TimeSpan.Zero, TimeSpan.FromSeconds(2), "Hello batch")
        };

        var sourceExtractor = new SelectiveSourceExtractor(path =>
            path.Contains("ok.mkv", StringComparison.Ordinal)
                ? new ExtractedSourceSubtitle("en", cues, "hash-ok", "sidecar:ok.srt")
                : null);

        var factory = new StubChatClientFactory(_ => new StubChatClient((messages, _) =>
        {
            var userText = messages.Last().Text ?? string.Empty;
            return userText.Contains("# SUBTITLE EXCERPTS", StringComparison.Ordinal)
                ? new ChatResponse(new ChatMessage(ChatRole.Assistant, """{"terms":[]}"""))
                : new ChatResponse(new ChatMessage(ChatRole.Assistant, """{"1":"你好批次"}"""));
        }));

        var pipeline = new TranslationPipeline(sourceExtractor, _store, factory, new GlossaryExtractor());
        using var coordinator = new JobCoordinator(pipeline, _store);

        var failItemId = Guid.NewGuid();
        var okItemId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var delivered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new List<Exception>();

        var config = new PluginConfiguration();
        var requests = new[]
        {
            new TranslationRequest(new MediaContext(failItemId, seriesId, "Ep1"), "pgs-only.mkv", "zh-Hans"),
            new TranslationRequest(
                new MediaContext(okItemId, seriesId, "Ep2"),
                "ok.mkv",
                "zh-Hans",
                OnDeliverAsync: (deliveredCues, _) =>
                {
                    delivered.TrySetResult(deliveredCues.Count);
                    return Task.CompletedTask;
                })
        };

        var queued = coordinator.EnqueueSequentialBatch(requests, config, ex => errors.Add(ex));
        Assert.Equal(2, queued);

        var count = await delivered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, count);
        Assert.Single(errors);

        var failure = coordinator.GetRecentFailure(failItemId, "zh-Hans", config.MainModel);
        Assert.NotNull(failure);
        Assert.Equal(JobStage.Failed, failure!.Stage);
        Assert.Contains("No sidecar or embedded text subtitles", failure.Message, StringComparison.OrdinalIgnoreCase);

        Assert.Null(coordinator.GetRecentFailure(okItemId, "zh-Hans", config.MainModel));
        Assert.Empty(coordinator.ListActiveProgress());

        coordinator.ClearFailures(failItemId, "zh-Hans", config.MainModel);
        Assert.Null(coordinator.GetRecentFailure(failItemId, "zh-Hans", config.MainModel));
    }

    private sealed class SelectiveSourceExtractor(Func<string, ExtractedSourceSubtitle?> resolver) : ISourceExtractor
    {
        public Task<bool> HasAvailableSourceAsync(string mediaPath, string targetLanguage, string? preferredSourceLanguage = null, CancellationToken cancellationToken = default)
            => Task.FromResult(resolver(mediaPath) is not null);

        public Task<ExtractedSourceSubtitle?> ExtractAsync(string mediaPath, string targetLanguage, string? preferredSourceLanguage = null, CancellationToken cancellationToken = default)
            => Task.FromResult(resolver(mediaPath));
    }

    private sealed class StubSourceExtractor(ExtractedSourceSubtitle subtitle) : ISourceExtractor
    {
        public Task<bool> HasAvailableSourceAsync(string mediaPath, string targetLanguage, string? preferredSourceLanguage = null, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<ExtractedSourceSubtitle?> ExtractAsync(string mediaPath, string targetLanguage, string? preferredSourceLanguage = null, CancellationToken cancellationToken = default)
            => Task.FromResult<ExtractedSourceSubtitle?>(subtitle);
    }

    private sealed class StubChatClientFactory(Func<LlmModelSlot, IChatClient> builder) : ISubLoomChatClientFactory
    {
        public IChatClient CreateClient(PluginConfiguration configuration, LlmModelSlot slot) => builder(slot);
    }

    private sealed class StubChatClient : IChatClient
    {
        private readonly Func<IEnumerable<ChatMessage>, CancellationToken, Task<ChatResponse>> _handler;

        public StubChatClient(Func<IEnumerable<ChatMessage>, CancellationToken, ChatResponse> syncHandler)
        {
            _handler = (msgs, ct) => Task.FromResult(syncHandler(msgs, ct));
        }

        public StubChatClient(Func<IEnumerable<ChatMessage>, CancellationToken, Task<ChatResponse>> asyncHandler)
        {
            _handler = asyncHandler;
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) => _handler(messages, cancellationToken);

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
