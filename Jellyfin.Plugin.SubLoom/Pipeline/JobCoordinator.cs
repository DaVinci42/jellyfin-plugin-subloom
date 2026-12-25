using System.Collections.Concurrent;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reactive.Threading.Tasks;
using Jellyfin.Plugin.SubLoom.Configuration;
using Jellyfin.Plugin.SubLoom.Storage;
using Jellyfin.Plugin.SubLoom.Subtitles;

namespace Jellyfin.Plugin.SubLoom.Pipeline;

public sealed class JobCoordinator : IDisposable
{
    private readonly TranslationPipeline _pipeline;
    private readonly ISubLoomStore _store;
    private readonly ConcurrentDictionary<JobKey, ActiveJob> _activeJobs = new();
    private readonly ConcurrentDictionary<JobKey, JobProgress> _recentFailures = new();

    public JobCoordinator(TranslationPipeline pipeline, ISubLoomStore store)
    {
        _pipeline = pipeline;
        _store = store;
    }

    public IObservable<JobProgress> StartOrAttach(
        TranslationRequest request,
        PluginConfiguration configuration)
    {
        var key = BuildKey(request, configuration);
        _recentFailures.TryRemove(key, out _);
        var active = _activeJobs.GetOrAdd(key, _ => CreateAndStartJob(key, request, configuration));
        return active.Subject.AsObservable();
    }

    public int EnqueueSequentialBatch(
        IReadOnlyList<TranslationRequest> requests,
        PluginConfiguration configuration,
        Action<Exception>? onError = null)
    {
        if (requests.Count == 0)
        {
            return 0;
        }

        var queued = new List<(JobKey Key, TranslationRequest Request, ActiveJob Job, bool Owned)>(requests.Count);
        foreach (var request in requests)
        {
            var key = BuildKey(request, configuration);
            _recentFailures.TryRemove(key, out _);
            var owned = false;
            var active = _activeJobs.GetOrAdd(key, _ =>
            {
                owned = true;
                return CreateDeferredJob(key);
            });
            queued.Add((key, request, active, owned));
        }

        queued
            .ToObservable()
            .Select(item =>
            {
                var stream = item.Owned
                    ? RunDeferredJob(item.Key, item.Request, configuration, item.Job)
                    : item.Job.Subject.AsObservable().IgnoreElements();

                return stream.Catch<JobProgress, Exception>(ex =>
                {
                    onError?.Invoke(ex);
                    return Observable.Empty<JobProgress>();
                });
            })
            .Concat()
            .Subscribe();

        return requests.Count;
    }

    public async Task<IReadOnlyList<BilingualCue>> RunAndWaitForCuesAsync(
        TranslationRequest request,
        PluginConfiguration configuration,
        CancellationToken callerToken = default)
    {
        var key = BuildKey(request, configuration);
        var stream = StartOrAttach(request, configuration);

        await stream.LastOrDefaultAsync().ToTask(callerToken).ConfigureAwait(false);

        var job = await _store.GetJobAsync(key.ItemId, key.TargetLanguage, key.ModelName, callerToken).ConfigureAwait(false)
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

    public JobProgress? GetRecentFailure(Guid itemId, string targetLanguage, string modelName)
    {
        var targetCode = LanguageNormalizer.Normalize(targetLanguage).CanonicalCode;
        return _recentFailures.TryGetValue(new JobKey(itemId, targetCode, modelName.Trim()), out var failure)
            ? failure
            : null;
    }

    public void ClearFailures(Guid itemId, string? targetLanguage = null, string? modelName = null)
    {
        var (normalizedLang, normalizedModel) = NormalizeFilter(targetLanguage, modelName);
        ClearFailuresNormalized(itemId, normalizedLang, normalizedModel);
    }

    public IReadOnlyList<JobProgress> ListActiveProgress() =>
        _activeJobs.Values.Select(static j => j.LatestProgress).ToArray();

    public int CancelMatching(Guid itemId, string? targetLanguage = null, string? modelName = null)
    {
        var (normalizedLang, normalizedModel) = NormalizeFilter(targetLanguage, modelName);
        ClearFailuresNormalized(itemId, normalizedLang, normalizedModel);

        var cancelled = 0;
        foreach (var (key, job) in _activeJobs)
        {
            if (!MatchesFilter(key, itemId, normalizedLang, normalizedModel))
            {
                continue;
            }

            job.Cancellation.Cancel();
            _activeJobs.TryRemove(key, out _);
            cancelled++;
        }

        return cancelled;
    }

    private void ClearFailuresNormalized(Guid itemId, string? normalizedLang, string? normalizedModel)
    {
        foreach (var key in _recentFailures.Keys)
        {
            if (MatchesFilter(key, itemId, normalizedLang, normalizedModel))
            {
                _recentFailures.TryRemove(key, out _);
            }
        }
    }

    private static (string? Lang, string? Model) NormalizeFilter(string? targetLanguage, string? modelName) =>
        (string.IsNullOrWhiteSpace(targetLanguage) ? null : LanguageNormalizer.Normalize(targetLanguage).CanonicalCode,
         string.IsNullOrWhiteSpace(modelName) ? null : modelName.Trim());

    public void Dispose()
    {
        foreach (var active in _activeJobs.Values)
        {
            active.Dispose();
        }

        _activeJobs.Clear();
        _recentFailures.Clear();
    }

    private static bool MatchesFilter(JobKey key, Guid itemId, string? normalizedLang, string? normalizedModel)
    {
        if (key.ItemId != itemId)
        {
            return false;
        }

        if (normalizedLang is not null && !string.Equals(key.TargetLanguage, normalizedLang, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (normalizedModel is not null && !string.Equals(key.ModelName, normalizedModel, StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }

    private static JobKey BuildKey(TranslationRequest request, PluginConfiguration configuration)
    {
        var targetCode = LanguageNormalizer.Normalize(request.TargetLanguage).CanonicalCode;
        var modelName = string.IsNullOrWhiteSpace(request.ModelOverride)
            ? configuration.MainModel.Trim()
            : request.ModelOverride.Trim();
        return new JobKey(request.MediaContext.ItemId, targetCode, modelName);
    }

    private static ActiveJob CreateDeferredJob(JobKey key)
    {
        var initial = new JobProgress(key.ItemId, key.TargetLanguage, key.ModelName, JobStage.Queued, 0, 0, "Queued");
        var subject = new ReplaySubject<JobProgress>(bufferSize: 1);
        subject.OnNext(initial);
        return new ActiveJob(subject, new CancellationTokenSource(), initial);
    }

    private ActiveJob CreateAndStartJob(
        JobKey key,
        TranslationRequest request,
        PluginConfiguration configuration)
    {
        var active = CreateDeferredJob(key);
        AttachPipeline(key, request, configuration, active);
        return active;
    }

    private IObservable<JobProgress> RunDeferredJob(
        JobKey key,
        TranslationRequest request,
        PluginConfiguration configuration,
        ActiveJob active)
    {
        return Observable.Defer(() =>
        {
            if (active.Cancellation.IsCancellationRequested)
            {
                _activeJobs.TryRemove(key, out _);
                active.Subject.OnCompleted();
                return Observable.Empty<JobProgress>();
            }

            AttachPipeline(key, request, configuration, active);
            return active.Subject.AsObservable();
        });
    }

    private void AttachPipeline(
        JobKey key,
        TranslationRequest request,
        PluginConfiguration configuration,
        ActiveJob active)
    {
        _pipeline
            .Run(request, configuration)
            .Do(
                progress =>
                {
                    active.LatestProgress = progress;
                    active.Subject.OnNext(progress);
                },
                ex =>
                {
                    var failed = new JobProgress(key.ItemId, key.TargetLanguage, key.ModelName, JobStage.Failed, 0, 0, ex.Message);
                    active.LatestProgress = failed;
                    _recentFailures[key] = failed;
                    active.Subject.OnError(ex);
                },
                () =>
                {
                    _recentFailures.TryRemove(key, out _);
                    active.Subject.OnCompleted();
                })
            .Finally(() => _activeJobs.TryRemove(key, out _))
            .Subscribe(
                _ => { },
                _ => { },
                active.Cancellation.Token);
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
