using Jellyfin.Plugin.SubLoom.Storage;
using Jellyfin.Plugin.SubLoom.Subtitles;
using Xunit;

namespace Jellyfin.Plugin.SubLoom.Tests.Storage;

public sealed class SubLoomStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SubLoomStore _store;

    public SubLoomStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"subloom-db-{Guid.NewGuid():N}");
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
    public async Task Glossary_UpsertLocksExistingTargetsAcrossEpisodes()
    {
        var seriesId = Guid.NewGuid();

        await _store.UpsertGlossaryTermsAsync(
            seriesId,
            "en",
            "zh-Hans",
            "Severance",
            [
                new GlossaryTerm("Lumon", "卢蒙", "organization"),
                new GlossaryTerm("Helly", "海莉", "character", "female")
            ],
            preserveExistingTargets: true);

        await _store.UpsertGlossaryTermsAsync(
            seriesId,
            "en",
            "zh-Hans",
            "Severance",
            [
                new GlossaryTerm("Lumon", "鲁蒙", "organization"),
                new GlossaryTerm("Mark", "马克", "character", "male")
            ],
            preserveExistingTargets: true);

        var glossary = await _store.GetGlossaryAsync(seriesId, "en", "zh-Hans");

        Assert.NotNull(glossary);
        Assert.Equal(3, glossary.Terms.Count);
        Assert.Equal("卢蒙", glossary.Terms.Single(t => t.Source == "Lumon").Target);
        Assert.Equal("female", glossary.Terms.Single(t => t.Source == "Helly").Gender);
        Assert.Equal("马克", glossary.Terms.Single(t => t.Source == "Mark").Target);
    }

    [Fact]
    public async Task Checkpoints_ResumeWhenHashMatchesAndResetWhenHashChanges()
    {
        var itemId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();

        var job = await _store.CreateOrResetJobAsync(itemId, seriesId, "en", "zh-Hans", "gpt-4o-mini", "hash-v1");
        await _store.SaveTranslatedCuesAsync(
            job.JobId,
            [
                new BilingualCue(1, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), "Hello", "你好"),
                new BilingualCue(2, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(6), "World", "世界")
            ]);

        var resumed = await _store.CreateOrResetJobAsync(itemId, seriesId, "en", "zh-Hans", "gpt-4o-mini", "hash-v1");
        var resumedCues = await _store.GetTranslatedCuesAsync(resumed.JobId);
        Assert.Equal(2, resumedCues.Count);

        var reset = await _store.CreateOrResetJobAsync(itemId, seriesId, "en", "zh-Hans", "gpt-4o-mini", "hash-v2");
        var resetCues = await _store.GetTranslatedCuesAsync(reset.JobId);
        Assert.Empty(resetCues);
    }

    [Fact]
    public async Task Jobs_SeparateCacheByModelNameAndSupportTargetedDeletion()
    {
        var itemId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();

        var jobA = await _store.CreateOrResetJobAsync(itemId, seriesId, "en", "zh-Hans", "gpt-4o-mini", "hash-1");
        await _store.SaveTranslatedCuesAsync(jobA.JobId, [new BilingualCue(1, TimeSpan.Zero, TimeSpan.FromSeconds(1), "Hi", "模型A")]);

        var jobB = await _store.CreateOrResetJobAsync(itemId, seriesId, "en", "zh-Hans", "qwen3:14b", "hash-1");
        await _store.SaveTranslatedCuesAsync(jobB.JobId, [new BilingualCue(1, TimeSpan.Zero, TimeSpan.FromSeconds(1), "Hi", "模型B")]);

        var allForItem = await _store.ListJobsByItemAsync(itemId, "zh-Hans");
        Assert.Equal(2, allForItem.Count);

        var deleted = await _store.DeleteJobsAsync(itemId, "zh-Hans", "gpt-4o-mini");
        Assert.Equal(1, deleted);
        Assert.Null(await _store.GetJobAsync(itemId, "zh-Hans", "gpt-4o-mini"));
        Assert.NotNull(await _store.GetJobAsync(itemId, "zh-Hans", "qwen3:14b"));
    }

    [Fact]
    public async Task Cleanup_DeletesByItemSeriesAndSweepsOrphans()
    {
        var aliveSeries = Guid.NewGuid();
        var aliveEpisode = Guid.NewGuid();
        var deadSeries = Guid.NewGuid();
        var deadEpisode = Guid.NewGuid();

        await _store.UpsertGlossaryTermsAsync(aliveSeries, "en", "zh-Hans", "Alive", [new GlossaryTerm("A", "甲")]);
        await _store.UpsertGlossaryTermsAsync(deadSeries, "en", "zh-Hans", "Dead", [new GlossaryTerm("B", "乙")]);

        var aliveJob = await _store.CreateOrResetJobAsync(aliveEpisode, aliveSeries, "en", "zh-Hans", "gpt-4o-mini", "h1");
        await _store.SaveTranslatedCuesAsync(aliveJob.JobId, [new BilingualCue(1, TimeSpan.Zero, TimeSpan.FromSeconds(1), "Hi", "嗨")]);

        var deadJob = await _store.CreateOrResetJobAsync(deadEpisode, deadSeries, "en", "zh-Hans", "gpt-4o-mini", "h2");
        await _store.SaveTranslatedCuesAsync(deadJob.JobId, [new BilingualCue(1, TimeSpan.Zero, TimeSpan.FromSeconds(1), "Bye", "再见")]);

        var sweep = await _store.SweepOrphansAsync(id => id == aliveSeries || id == aliveEpisode);
        Assert.Equal(1, sweep.RemovedJobs);
        Assert.Equal(1, sweep.RemovedGlossaries);

        Assert.Null(await _store.GetJobAsync(deadEpisode, "zh-Hans", "gpt-4o-mini"));
        Assert.Null(await _store.GetGlossaryAsync(deadSeries, "en", "zh-Hans"));
        Assert.NotNull(await _store.GetJobAsync(aliveEpisode, "zh-Hans", "gpt-4o-mini"));

        var removedByItem = await _store.DeleteByItemIdAsync(aliveEpisode);
        Assert.Equal(1, removedByItem);
        Assert.Null(await _store.GetJobAsync(aliveEpisode, "zh-Hans", "gpt-4o-mini"));

        var removedBySeries = await _store.DeleteBySeriesIdAsync(aliveSeries);
        Assert.Equal(1, removedBySeries.RemovedGlossaries);
    }

    [Fact]
    public void GlossarySerializer_RoundTripsJsonAndCsv()
    {
        var glossary = new SeriesGlossary(
            Guid.NewGuid(),
            "en",
            "zh-Hans",
            "Demo, Show",
            DateTimeOffset.UtcNow,
            [
                new GlossaryTerm("Lumon|Lumon Industries", "卢蒙工业", "organization"),
                new GlossaryTerm("Helly R.", "海莉·R", "character", "female")
            ]);

        var json = GlossarySerializer.ExportJson(glossary);
        var fromJson = GlossarySerializer.ImportJson(json);
        Assert.Equal(2, fromJson.Count);
        Assert.Equal("female", fromJson[1].Gender);

        var csv = GlossarySerializer.ExportCsv(glossary.Terms);
        var fromCsv = GlossarySerializer.ImportCsv(csv);
        Assert.Equal(2, fromCsv.Count);
        Assert.Equal("Lumon|Lumon Industries", fromCsv[0].Source);
        Assert.Equal("海莉·R", fromCsv[1].Target);
    }
}
