using System.Net.Mime;
using System.Text;
using Jellyfin.Plugin.SubLoom.Configuration;
using Jellyfin.Plugin.SubLoom.Context;
using Jellyfin.Plugin.SubLoom.Llm;
using Jellyfin.Plugin.SubLoom.Pipeline;
using Jellyfin.Plugin.SubLoom.Storage;
using Jellyfin.Plugin.SubLoom.Subtitles;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.SubLoom.Api;

public sealed record TermFixRequestDto(
    string TargetLanguage,
    TermFixMode Mode,
    IReadOnlyList<TermFixRule> Rules);

public sealed record GlossaryImportDto(
    string? SeriesName,
    string SourceLanguage,
    string TargetLanguage,
    string Format,
    string Content);

public sealed record TestConnectionRequestDto(
    string? BaseUrl,
    string? ApiKeys,
    string? MainModel,
    string? FastModel,
    int? TimeoutSeconds);

[ApiController]
[Authorize(Policy = "RequiresElevation")]
[Route("SubLoom")]
public sealed class SubLoomController : ControllerBase
{
    private readonly ISubLoomStore _store;
    private readonly JobCoordinator _jobCoordinator;
    private readonly SubtitleDeliveryService _deliveryService;
    private readonly ISubLoomChatClientFactory _chatClientFactory;
    private readonly LlmConnectionTester _connectionTester;
    private readonly TermFixer _termFixer;
    private readonly ILibraryManager _libraryManager;

    public SubLoomController(
        ISubLoomStore store,
        JobCoordinator jobCoordinator,
        SubtitleDeliveryService deliveryService,
        ISubLoomChatClientFactory chatClientFactory,
        LlmConnectionTester connectionTester,
        TermFixer termFixer,
        ILibraryManager libraryManager)
    {
        _store = store;
        _jobCoordinator = jobCoordinator;
        _deliveryService = deliveryService;
        _chatClientFactory = chatClientFactory;
        _connectionTester = connectionTester;
        _termFixer = termFixer;
        _libraryManager = libraryManager;
    }

    [HttpPost("TestConnection")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<ConnectionTestResult>> TestConnection(
        [FromBody] TestConnectionRequestDto? request,
        CancellationToken cancellationToken)
    {
        var saved = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var effective = new PluginConfiguration
        {
            BaseUrl = !string.IsNullOrWhiteSpace(request?.BaseUrl) ? request.BaseUrl.Trim() : saved.BaseUrl,
            ApiKeys = request?.ApiKeys is not null ? request.ApiKeys.Trim() : saved.ApiKeys,
            MainModel = !string.IsNullOrWhiteSpace(request?.MainModel) ? request.MainModel.Trim() : saved.MainModel,
            FastModel = request?.FastModel is not null ? request.FastModel.Trim() : saved.FastModel,
            TimeoutSeconds = request?.TimeoutSeconds is > 0 ? request.TimeoutSeconds.Value : Math.Min(saved.TimeoutSeconds, 30)
        };

        var result = await _connectionTester.TestAsync(effective, cancellationToken).ConfigureAwait(false);
        return Ok(result);
    }

    [HttpGet("client.js")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetClientScript()
    {
        var assembly = typeof(Plugin).Assembly;
        const string resourceName = "Jellyfin.Plugin.SubLoom.Web.client.js";
        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            return NotFound();
        }

        using var reader = new StreamReader(stream, Encoding.UTF8);
        var script = reader.ReadToEnd();
        Response.Headers.CacheControl = "no-cache";
        return Content(script, "application/javascript; charset=utf-8");
    }

    [HttpGet("Items/{itemId:guid}/Status")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ItemActionStatus>> GetItemStatus(
        [FromRoute] Guid itemId,
        [FromQuery] string? lang = null,
        CancellationToken cancellationToken = default)
    {
        var status = await _deliveryService.GetStatusAsync(itemId, lang, cancellationToken).ConfigureAwait(false);
        return status is null ? NotFound() : Ok(status);
    }

    [HttpPost("Items/{itemId:guid}/Generate")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult GenerateForItem(
        [FromRoute] Guid itemId,
        [FromQuery] string? lang = null)
    {
        var queued = _deliveryService.TriggerBackgroundGeneration(itemId, lang, forceRestart: false);
        return queued == 0 ? NotFound() : Accepted(new { queued, mode = "generate" });
    }

    [HttpPost("Items/{itemId:guid}/Refresh")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult RefreshForItem(
        [FromRoute] Guid itemId,
        [FromQuery] string? lang = null)
    {
        var queued = _deliveryService.TriggerBackgroundGeneration(itemId, lang, forceRestart: true);
        return queued == 0 ? NotFound() : Accepted(new { queued, mode = "refresh" });
    }

    [HttpDelete("Items/{itemId:guid}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ItemDeleteResult>> DeleteForItem(
        [FromRoute] Guid itemId,
        [FromQuery] string? lang = null,
        [FromQuery] string? model = null,
        CancellationToken cancellationToken = default)
    {
        var result = await _deliveryService.DeleteAsync(itemId, lang, model, cancellationToken).ConfigureAwait(false);
        return result is null ? NotFound() : Ok(result);
    }

    [HttpGet("Tasks")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult> GetTasks(CancellationToken cancellationToken)
    {
        var active = _jobCoordinator.ListActiveProgress();
        var stored = await _store.ListJobsAsync(cancellationToken).ConfigureAwait(false);
        return Ok(new { active, stored });
    }

    [HttpPost("Tasks/{itemId:guid}/Cancel")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult CancelTask(
        [FromRoute] Guid itemId,
        [FromQuery] string? lang = null,
        [FromQuery] string? model = null)
    {
        var cancelledCount = _jobCoordinator.CancelMatching(itemId, lang, model);
        return cancelledCount > 0 ? Ok(new { cancelled = cancelledCount }) : NotFound();
    }

    [HttpDelete("Tasks/{itemId:guid}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult> DeleteTaskCache(
        [FromRoute] Guid itemId,
        [FromQuery] string? lang = null,
        [FromQuery] string? model = null,
        CancellationToken cancellationToken = default)
    {
        var normalizedLang = string.IsNullOrWhiteSpace(lang)
            ? null
            : LanguageNormalizer.Normalize(lang).CanonicalCode;

        var cancelled = _jobCoordinator.CancelMatching(itemId, normalizedLang, model);
        var deleted = await _store.DeleteJobsAsync(itemId, normalizedLang, model, cancellationToken)
            .ConfigureAwait(false);

        return Ok(new { cancelled, deleted });
    }

    [HttpGet("Glossaries")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<SeriesGlossary>>> ListGlossaries(CancellationToken cancellationToken)
    {
        var list = await _store.ListGlossariesAsync(cancellationToken).ConfigureAwait(false);
        return Ok(list);
    }

    [HttpGet("Glossaries/{seriesId:guid}/Export")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> ExportGlossary(
        [FromRoute] Guid seriesId,
        [FromQuery] string sourceLang,
        [FromQuery] string targetLang,
        [FromQuery] string format = "json",
        CancellationToken cancellationToken = default)
    {
        var normalizedSource = LanguageNormalizer.Normalize(sourceLang).CanonicalCode;
        var normalizedTarget = LanguageNormalizer.Normalize(targetLang).CanonicalCode;
        var glossary = await _store.GetGlossaryAsync(seriesId, normalizedSource, normalizedTarget, cancellationToken)
            .ConfigureAwait(false);

        if (glossary is null)
        {
            return NotFound();
        }

        if (string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase))
        {
            var csv = GlossarySerializer.ExportCsv(glossary.Terms);
            return File(Encoding.UTF8.GetBytes(csv), "text/csv; charset=utf-8", $"subloom-glossary-{seriesId:N}.csv");
        }

        var json = GlossarySerializer.ExportJson(glossary);
        return File(Encoding.UTF8.GetBytes(json), MediaTypeNames.Application.Json, $"subloom-glossary-{seriesId:N}.json");
    }

    [HttpPost("Glossaries/{seriesId:guid}/Import")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult> ImportGlossary(
        [FromRoute] Guid seriesId,
        [FromBody] GlossaryImportDto body,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(body.Content))
        {
            return BadRequest("Glossary content cannot be empty.");
        }

        var terms = string.Equals(body.Format, "csv", StringComparison.OrdinalIgnoreCase)
            ? GlossarySerializer.ImportCsv(body.Content)
            : GlossarySerializer.ImportJson(body.Content);

        var normalizedSource = LanguageNormalizer.Normalize(body.SourceLanguage).CanonicalCode;
        var normalizedTarget = LanguageNormalizer.Normalize(body.TargetLanguage).CanonicalCode;

        await _store.ReplaceGlossaryTermsAsync(
            seriesId,
            normalizedSource,
            normalizedTarget,
            body.SeriesName,
            terms,
            cancellationToken).ConfigureAwait(false);

        return Ok(new { imported = terms.Count });
    }

    [HttpPost("Glossaries/{seriesId:guid}/TermFix")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult> RunTermFix(
        [FromRoute] Guid seriesId,
        [FromBody] TermFixRequestDto request,
        CancellationToken cancellationToken)
    {
        var targetLang = LanguageNormalizer.Normalize(request.TargetLanguage);
        var jobs = await _store.ListJobsBySeriesAsync(seriesId, targetLang.CanonicalCode, cancellationToken)
            .ConfigureAwait(false);

        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        using var fastClient = request.Mode == TermFixMode.Smart
            ? _chatClientFactory.CreateClient(config, config.EffectiveFastModel)
            : null;

        var reports = new List<object>(jobs.Count);
        foreach (var job in jobs)
        {
            var cues = await _store.GetTranslatedCuesAsync(job.JobId, cancellationToken).ConfigureAwait(false);
            if (cues.Count == 0)
            {
                continue;
            }

            var (updatedCues, report) = await _termFixer.ApplyAsync(
                cues,
                request.Rules,
                request.Mode,
                targetLang,
                fastClient,
                cancellationToken).ConfigureAwait(false);

            if (report.FixedCount > 0)
            {
                await _store.SaveTranslatedCuesAsync(job.JobId, updatedCues, cancellationToken).ConfigureAwait(false);
            }

            reports.Add(new { job.ItemId, report.MatchedCount, report.FixedCount, report.NeedsReviewCount });
        }

        return Ok(new { jobsProcessed = jobs.Count, results = reports });
    }

    [HttpPost("Cleanup/Orphans")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<OrphanCleanupResult>> SweepOrphans(CancellationToken cancellationToken)
    {
        var result = await _store.SweepOrphansAsync(
            id => _libraryManager.GetItemById(id) is not null,
            cancellationToken).ConfigureAwait(false);

        return Ok(result);
    }
}
