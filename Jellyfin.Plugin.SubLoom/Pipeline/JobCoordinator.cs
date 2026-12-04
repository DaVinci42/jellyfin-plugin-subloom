using System.Collections.Concurrent;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Jellyfin.Plugin.SubLoom.Configuration;
using Jellyfin.Plugin.SubLoom.Storage;
using Jellyfin.Plugin.SubLoom.Subtitles;

namespace Jellyfin.Plugin.SubLoom.Pipeline;

public sealed class JobCoordinator : IDisposable
{
    private readonly TranslationPipeline _pipeline;
    private readonly ISubLoomStore _store;
    private readonly ConcurrentDictionary<JobKey, ActiveJob> _activeJobs = new();

    public JobCoordinator(TranslationPipeline pipeline, ISubLoomStore store)
    {
        _pipeline = pipeline;
        _store = store;
    }

    public IObservable<JobProgress> StartOrAttach(
        TranslationRequest request,
        PluginConfiguration configuration)
    {
        var targetCode = LanguageNormalizer.Normalize(request.TargetLanguage).CanonicalCode;
        var modelName = ResolveModelName(request, configuration);
        var key = new JobKey(request.MediaContext.ItemId, targetCode, modelName);

        var active = _activeJobs.GetOrAdd(key, _ => LaunchJob(key, request, configuration));
        return active.Subject.AsObservable();
    }

    public async Task<IReadOnlyList<BilingualCue>> RunAndWaitForCuesAsync(
        TranslationRequest request,
        PluginConfiguration configuration,
        CancellationToken callerToken = default)
    {
        var targetCode = LanguageNormalizer.Normalize(request.TargetLanguage).CanonicalCode;
        var modelName = ResolveModelName(request, configuration);
        var stream = StartOrAttach(request, configuration);

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sub = stream.Subscribe(
            _ => { },
            ex => completion.TrySetException(ex),
            () => completion.TrySetResult());

        using var reg = callerToken.Register(() => completion.TrySetCanceled(callerToken));
        await completion.Task.ConfigureAwait(false);

        var job = await _store.GetJobAsync(request.MediaContext.ItemId, targetCode, modelName, callerToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Translation completed but job record was not found.");

        if (job.Status != TranslationJobStatus.Completed)
        {
            throw new InvalidOperationException($"Translation did not complete successfully (status: {job.Status}).");
        }

        return await _store.GetTranslatedCuesAsync(job.JobId, callerToken).ConfigureAwait(false);
    }

    public JobProgress? GetProgress(Guid itemId, string targetLanguage, string modelName)
    {
        var targetCode = LanguageNormalizer.Normalize(targetLanguage).CanonicalCode;
        return _activeJobs.TryGetValue(new JobKey(itemId, targetCode, modelName.Trim()), out var job)
            ? job.LatestProgress
            : null;
    }

    public IReadOnlyList<JobProgress> ListActiveProgress() =>
        _activeJobs.Values.Select(static j => j.LatestProgress).ToArray();

    public int CancelMatching(Guid itemId, string? targetLanguage = null, string? modelName = null)
    {
        var normalizedLang = string.IsNullOrWhiteSpace(targetLanguage)
            ? null
            : LanguageNormalizer.Normalize(targetLanguage).CanonicalCode;
        var normalizedModel = string.IsNullOrWhiteSpace(modelName)
            ? null
            : modelName.Trim();

        var cancelled = 0;
        foreach (var (key, job) in _activeJobs)
        {
            if (key.ItemId != itemId)
            {
                continue;
            }

            if (normalizedLang is not null && !string.Equals(key.TargetLanguage, normalizedLang, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (normalizedModel is not null && !string.Equals(key.ModelName, normalizedModel, StringComparison.Ordinal))
            {
                continue;
            }

            job.Cancellation.Cancel();
            cancelled++;
        }

        return cancelled;
    }

    public void Dispose()
    {
        foreach (var active in _activeJobs.Values)
        {
            active.Dispose();
        }

        _activeJobs.Clear();
    }

    private static string ResolveModelName(TranslationRequest request, PluginConfiguration configuration) =>
        string.IsNullOrWhiteSpace(request.ModelOverride)
            ? configuration.MainModel.Trim()
            : request.ModelOverride.Trim();

    private ActiveJob LaunchJob(
        JobKey key,
        TranslationRequest request,
        PluginConfiguration configuration)
    {
        var initial = new JobProgress(key.ItemId, key.TargetLanguage, key.ModelName, JobStage.Queued, 0, 0, "Queued");
        var subject = new ReplaySubject<JobProgress>(bufferSize: 1);
        subject.OnNext(initial);

        var cts = new CancellationTokenSource();
        var active = new ActiveJob(subject, cts, initial);

        _pipeline
            .Run(request, configuration)
            .Subscribe(
                progress =>
                {
                    active.LatestProgress = progress;
                    subject.OnNext(progress);
                },
                ex =>
                {
                    active.LatestProgress = new JobProgress(key.ItemId, key.TargetLanguage, key.ModelName, JobStage.Failed, 0, 0, ex.Message);
                    subject.OnError(ex);
                    _activeJobs.TryRemove(key, out _);
                },
                () =>
                {
                    subject.OnCompleted();
                    _activeJobs.TryRemove(key, out _);
                },
                cts.Token);

        return active;
    }

    private sealed class ActiveJob : IDisposable
    {
        public ActiveJob(ReplaySubject<JobProgress> subject, CancellationTokenSource cancellation, JobProgress initial)
        {
            Subject = subject;
            Cancellation = cancellation;
            LatestProgress = initial;
        }

        public ReplaySubject<JobProgress> Subject { get; }

        public CancellationTokenSource Cancellation { get; }

        public JobProgress LatestProgress { get; set; }

        public void Dispose()
        {
            Cancellation.Cancel();
            Cancellation.Dispose();
            Subject.Dispose();
        }
    }
}
