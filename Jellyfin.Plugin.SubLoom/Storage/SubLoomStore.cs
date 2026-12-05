using System.Globalization;
using Jellyfin.Plugin.SubLoom.Subtitles;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.SubLoom.Storage;

public interface ISubLoomStore
{
    Task InitializeAsync(CancellationToken cancellationToken = default);

    Task<SeriesGlossary?> GetGlossaryAsync(
        Guid seriesId,
        string sourceLanguage,
        string targetLanguage,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SeriesGlossary>> ListGlossariesAsync(CancellationToken cancellationToken = default);

    Task UpsertGlossaryTermsAsync(
        Guid seriesId,
        string sourceLanguage,
        string targetLanguage,
        string? seriesName,
        IEnumerable<GlossaryTerm> terms,
        bool preserveExistingTargets = true,
        CancellationToken cancellationToken = default);

    Task ReplaceGlossaryTermsAsync(
        Guid seriesId,
        string sourceLanguage,
        string targetLanguage,
        string? seriesName,
        IEnumerable<GlossaryTerm> terms,
        CancellationToken cancellationToken = default);

    Task<TranslationJobRecord?> GetJobAsync(
        Guid itemId,
        string targetLanguage,
        string modelName,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TranslationJobRecord>> ListJobsAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TranslationJobRecord>> ListJobsByItemAsync(
        Guid itemId,
        string? targetLanguage = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TranslationJobRecord>> ListJobsBySeriesAsync(
        Guid seriesId,
        string targetLanguage,
        CancellationToken cancellationToken = default);

    Task<TranslationJobRecord> CreateOrResetJobAsync(
        Guid itemId,
        Guid seriesId,
        string sourceLanguage,
        string targetLanguage,
        string modelName,
        string sourceHash,
        bool forceReset = false,
        CancellationToken cancellationToken = default);

    Task UpdateJobStatusAsync(
        long jobId,
        TranslationJobStatus status,
        string? errorMessage = null,
        CancellationToken cancellationToken = default);

    Task SaveTranslatedCuesAsync(
        long jobId,
        IEnumerable<BilingualCue> cues,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<BilingualCue>> GetTranslatedCuesAsync(
        long jobId,
        CancellationToken cancellationToken = default);

    Task<int> DeleteJobsAsync(
        Guid itemId,
        string? targetLanguage = null,
        string? modelName = null,
        CancellationToken cancellationToken = default);

    Task<int> DeleteByItemIdAsync(Guid itemId, CancellationToken cancellationToken = default);

    Task<OrphanCleanupResult> DeleteBySeriesIdAsync(Guid seriesId, CancellationToken cancellationToken = default);

    Task<OrphanCleanupResult> SweepOrphansAsync(
        Func<Guid, bool> itemExists,
        CancellationToken cancellationToken = default);
}

public sealed class SubLoomStore : ISubLoomStore, IDisposable
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private bool _initialized;

    public void Dispose()
    {
        _initGate.Dispose();
    }

    public SubLoomStore(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);

        var dir = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized)
        {
            return;
        }

        await _initGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA foreign_keys = ON;
                PRAGMA auto_vacuum = INCREMENTAL;

                CREATE TABLE IF NOT EXISTS series_glossaries (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    series_id TEXT NOT NULL,
                    source_lang TEXT NOT NULL,
                    target_lang TEXT NOT NULL,
                    series_name TEXT,
                    updated_at TEXT NOT NULL,
                    UNIQUE(series_id, source_lang, target_lang)
                );

                CREATE TABLE IF NOT EXISTS glossary_terms (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    glossary_id INTEGER NOT NULL REFERENCES series_glossaries(id) ON DELETE CASCADE,
                    source TEXT NOT NULL,
                    target TEXT NOT NULL,
                    category TEXT NOT NULL DEFAULT 'other',
                    gender TEXT,
                    UNIQUE(glossary_id, source)
                );

                CREATE TABLE IF NOT EXISTS translation_jobs (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    item_id TEXT NOT NULL,
                    series_id TEXT NOT NULL,
                    source_lang TEXT NOT NULL,
                    target_lang TEXT NOT NULL,
                    model_name TEXT NOT NULL DEFAULT '',
                    source_hash TEXT NOT NULL,
                    status TEXT NOT NULL,
                    error_message TEXT,
                    updated_at TEXT NOT NULL,
                    UNIQUE(item_id, target_lang, model_name)
                );

                CREATE TABLE IF NOT EXISTS translation_cues (
                    job_id INTEGER NOT NULL REFERENCES translation_jobs(id) ON DELETE CASCADE,
                    cue_index INTEGER NOT NULL,
                    start_ms INTEGER NOT NULL,
                    end_ms INTEGER NOT NULL,
                    source_text TEXT NOT NULL,
                    translated_text TEXT NOT NULL,
                    PRIMARY KEY(job_id, cue_index)
                );

                CREATE INDEX IF NOT EXISTS idx_jobs_series ON translation_jobs(series_id);
                CREATE INDEX IF NOT EXISTS idx_glossaries_series ON series_glossaries(series_id);
                """;
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            _initialized = true;
        }
        finally
        {
            _initGate.Release();
        }
    }

    public async Task<SeriesGlossary?> GetGlossaryAsync(
        Guid seriesId,
        string sourceLanguage,
        string targetLanguage,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        long glossaryId;
        string? seriesName;
        DateTimeOffset updatedAt;

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT id, series_name, updated_at
                FROM series_glossaries
                WHERE series_id = $seriesId AND source_lang = $sourceLang AND target_lang = $targetLang;
                """;
            cmd.Parameters.AddWithValue("$seriesId", seriesId.ToString("D"));
            cmd.Parameters.AddWithValue("$sourceLang", sourceLanguage);
            cmd.Parameters.AddWithValue("$targetLang", targetLanguage);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            glossaryId = reader.GetInt64(0);
            seriesName = reader.IsDBNull(1) ? null : reader.GetString(1);
            updatedAt = DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture);
        }

        var terms = await ReadGlossaryTermsAsync(conn, glossaryId, cancellationToken).ConfigureAwait(false);
        return new SeriesGlossary(seriesId, sourceLanguage, targetLanguage, seriesName, updatedAt, terms);
    }

    public async Task<IReadOnlyList<SeriesGlossary>> ListGlossariesAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        var headers = new List<(long Id, Guid SeriesId, string SourceLang, string TargetLang, string? SeriesName, DateTimeOffset UpdatedAt)>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT id, series_id, source_lang, target_lang, series_name, updated_at
                FROM series_glossaries
                ORDER BY updated_at DESC;
                """;
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                headers.Add((
                    reader.GetInt64(0),
                    Guid.Parse(reader.GetString(1)),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture)));
            }
        }

        var results = new List<SeriesGlossary>(headers.Count);
        foreach (var header in headers)
        {
            var terms = await ReadGlossaryTermsAsync(conn, header.Id, cancellationToken).ConfigureAwait(false);
            results.Add(new SeriesGlossary(
                header.SeriesId,
                header.SourceLang,
                header.TargetLang,
                header.SeriesName,
                header.UpdatedAt,
                terms));
        }

        return results;
    }

    public async Task UpsertGlossaryTermsAsync(
        Guid seriesId,
        string sourceLanguage,
        string targetLanguage,
        string? seriesName,
        IEnumerable<GlossaryTerm> terms,
        bool preserveExistingTargets = true,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var glossaryId = await EnsureGlossaryHeaderAsync(
            conn,
            tx,
            seriesId,
            sourceLanguage,
            targetLanguage,
            seriesName,
            cancellationToken).ConfigureAwait(false);

        foreach (var term in terms)
        {
            if (string.IsNullOrWhiteSpace(term.Source) || string.IsNullOrWhiteSpace(term.Target))
            {
                continue;
            }

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = preserveExistingTargets
                ? """
                  INSERT INTO glossary_terms (glossary_id, source, target, category, gender)
                  VALUES ($glossaryId, $source, $target, $category, $gender)
                  ON CONFLICT(glossary_id, source) DO UPDATE SET
                      category = CASE WHEN glossary_terms.category = 'other' THEN excluded.category ELSE glossary_terms.category END,
                      gender = COALESCE(glossary_terms.gender, excluded.gender);
                  """
                : """
                  INSERT INTO glossary_terms (glossary_id, source, target, category, gender)
                  VALUES ($glossaryId, $source, $target, $category, $gender)
                  ON CONFLICT(glossary_id, source) DO UPDATE SET
                      target = excluded.target,
                      category = excluded.category,
                      gender = excluded.gender;
                  """;
            cmd.Parameters.AddWithValue("$glossaryId", glossaryId);
            cmd.Parameters.AddWithValue("$source", term.Source.Trim());
            cmd.Parameters.AddWithValue("$target", term.Target.Trim());
            cmd.Parameters.AddWithValue("$category", GlossarySerializer.NormalizeCategory(term.Category));
            cmd.Parameters.AddWithValue("$gender", (object?)GlossarySerializer.NormalizeGender(term.Gender) ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ReplaceGlossaryTermsAsync(
        Guid seriesId,
        string sourceLanguage,
        string targetLanguage,
        string? seriesName,
        IEnumerable<GlossaryTerm> terms,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var glossaryId = await EnsureGlossaryHeaderAsync(
            conn,
            tx,
            seriesId,
            sourceLanguage,
            targetLanguage,
            seriesName,
            cancellationToken).ConfigureAwait(false);

        await using (var deleteCmd = conn.CreateCommand())
        {
            deleteCmd.Transaction = tx;
            deleteCmd.CommandText = "DELETE FROM glossary_terms WHERE glossary_id = $glossaryId;";
            deleteCmd.Parameters.AddWithValue("$glossaryId", glossaryId);
            await deleteCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var term in terms)
        {
            if (string.IsNullOrWhiteSpace(term.Source) || string.IsNullOrWhiteSpace(term.Target))
            {
                continue;
            }

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO glossary_terms (glossary_id, source, target, category, gender)
                VALUES ($glossaryId, $source, $target, $category, $gender)
                ON CONFLICT(glossary_id, source) DO UPDATE SET
                    target = excluded.target,
                    category = excluded.category,
                    gender = excluded.gender;
                """;
            cmd.Parameters.AddWithValue("$glossaryId", glossaryId);
            cmd.Parameters.AddWithValue("$source", term.Source.Trim());
            cmd.Parameters.AddWithValue("$target", term.Target.Trim());
            cmd.Parameters.AddWithValue("$category", GlossarySerializer.NormalizeCategory(term.Category));
            cmd.Parameters.AddWithValue("$gender", (object?)GlossarySerializer.NormalizeGender(term.Gender) ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<TranslationJobRecord?> GetJobAsync(
        Guid itemId,
        string targetLanguage,
        string modelName,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, item_id, series_id, source_lang, target_lang, model_name, source_hash, status, error_message, updated_at
            FROM translation_jobs
            WHERE item_id = $itemId AND target_lang = $targetLang AND model_name = $modelName;
            """;
        cmd.Parameters.AddWithValue("$itemId", itemId.ToString("D"));
        cmd.Parameters.AddWithValue("$targetLang", targetLanguage);
        cmd.Parameters.AddWithValue("$modelName", modelName.Trim());

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadJobRecord(reader)
            : null;
    }

    public async Task<IReadOnlyList<TranslationJobRecord>> ListJobsAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, item_id, series_id, source_lang, target_lang, model_name, source_hash, status, error_message, updated_at
            FROM translation_jobs
            ORDER BY updated_at DESC;
            """;

        var list = new List<TranslationJobRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(ReadJobRecord(reader));
        }

        return list;
    }

    public async Task<IReadOnlyList<TranslationJobRecord>> ListJobsByItemAsync(
        Guid itemId,
        string? targetLanguage = null,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        if (string.IsNullOrWhiteSpace(targetLanguage))
        {
            cmd.CommandText = """
                SELECT id, item_id, series_id, source_lang, target_lang, model_name, source_hash, status, error_message, updated_at
                FROM translation_jobs
                WHERE item_id = $itemId
                ORDER BY updated_at DESC;
                """;
        }
        else
        {
            cmd.CommandText = """
                SELECT id, item_id, series_id, source_lang, target_lang, model_name, source_hash, status, error_message, updated_at
                FROM translation_jobs
                WHERE item_id = $itemId AND target_lang = $targetLang
                ORDER BY updated_at DESC;
                """;
            cmd.Parameters.AddWithValue("$targetLang", targetLanguage);
        }

        cmd.Parameters.AddWithValue("$itemId", itemId.ToString("D"));

        var list = new List<TranslationJobRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(ReadJobRecord(reader));
        }

        return list;
    }

    public async Task<IReadOnlyList<TranslationJobRecord>> ListJobsBySeriesAsync(
        Guid seriesId,
        string targetLanguage,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, item_id, series_id, source_lang, target_lang, model_name, source_hash, status, error_message, updated_at
            FROM translation_jobs
            WHERE series_id = $seriesId AND target_lang = $targetLang
            ORDER BY updated_at DESC;
            """;
        cmd.Parameters.AddWithValue("$seriesId", seriesId.ToString("D"));
        cmd.Parameters.AddWithValue("$targetLang", targetLanguage);

        var list = new List<TranslationJobRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(ReadJobRecord(reader));
        }

        return list;
    }

    public async Task<TranslationJobRecord> CreateOrResetJobAsync(
        Guid itemId,
        Guid seriesId,
        string sourceLanguage,
        string targetLanguage,
        string modelName,
        string sourceHash,
        bool forceReset = false,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var normalizedModel = modelName.Trim();
        var now = DateTimeOffset.UtcNow;
        var nowText = now.ToString("O", CultureInfo.InvariantCulture);

        long? existingId = null;
        string? existingHash = null;

        await using (var selectCmd = conn.CreateCommand())
        {
            selectCmd.Transaction = tx;
            selectCmd.CommandText = """
                SELECT id, source_hash
                FROM translation_jobs
                WHERE item_id = $itemId AND target_lang = $targetLang AND model_name = $modelName;
                """;
            selectCmd.Parameters.AddWithValue("$itemId", itemId.ToString("D"));
            selectCmd.Parameters.AddWithValue("$targetLang", targetLanguage);
            selectCmd.Parameters.AddWithValue("$modelName", normalizedModel);

            await using var reader = await selectCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                existingId = reader.GetInt64(0);
                existingHash = reader.GetString(1);
            }
        }

        long jobId;
        if (existingId.HasValue)
        {
            jobId = existingId.Value;
            var hashChanged = !string.Equals(existingHash, sourceHash, StringComparison.Ordinal);
            if (forceReset || hashChanged)
            {
                await using var clearCmd = conn.CreateCommand();
                clearCmd.Transaction = tx;
                clearCmd.CommandText = "DELETE FROM translation_cues WHERE job_id = $jobId;";
                clearCmd.Parameters.AddWithValue("$jobId", jobId);
                await clearCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using var updateCmd = conn.CreateCommand();
            updateCmd.Transaction = tx;
            updateCmd.CommandText = """
                UPDATE translation_jobs
                SET series_id = $seriesId,
                    source_lang = $sourceLang,
                    source_hash = $sourceHash,
                    status = $status,
                    error_message = NULL,
                    updated_at = $updatedAt
                WHERE id = $jobId;
                """;
            updateCmd.Parameters.AddWithValue("$seriesId", seriesId.ToString("D"));
            updateCmd.Parameters.AddWithValue("$sourceLang", sourceLanguage);
            updateCmd.Parameters.AddWithValue("$sourceHash", sourceHash);
            updateCmd.Parameters.AddWithValue("$status", TranslationJobStatus.Running.ToString());
            updateCmd.Parameters.AddWithValue("$updatedAt", nowText);
            updateCmd.Parameters.AddWithValue("$jobId", jobId);
            await updateCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await using var insertCmd = conn.CreateCommand();
            insertCmd.Transaction = tx;
            insertCmd.CommandText = """
                INSERT INTO translation_jobs (item_id, series_id, source_lang, target_lang, model_name, source_hash, status, error_message, updated_at)
                VALUES ($itemId, $seriesId, $sourceLang, $targetLang, $modelName, $sourceHash, $status, NULL, $updatedAt);
                SELECT last_insert_rowid();
                """;
            insertCmd.Parameters.AddWithValue("$itemId", itemId.ToString("D"));
            insertCmd.Parameters.AddWithValue("$seriesId", seriesId.ToString("D"));
            insertCmd.Parameters.AddWithValue("$sourceLang", sourceLanguage);
            insertCmd.Parameters.AddWithValue("$targetLang", targetLanguage);
            insertCmd.Parameters.AddWithValue("$modelName", normalizedModel);
            insertCmd.Parameters.AddWithValue("$sourceHash", sourceHash);
            insertCmd.Parameters.AddWithValue("$status", TranslationJobStatus.Running.ToString());
            insertCmd.Parameters.AddWithValue("$updatedAt", nowText);
            jobId = (long)(await insertCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Failed to retrieve inserted job id."));
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new TranslationJobRecord(
            jobId,
            itemId,
            seriesId,
            sourceLanguage,
            targetLanguage,
            normalizedModel,
            sourceHash,
            TranslationJobStatus.Running,
            null,
            now);
    }

    public async Task UpdateJobStatusAsync(
        long jobId,
        TranslationJobStatus status,
        string? errorMessage = null,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE translation_jobs
            SET status = $status,
                error_message = $errorMessage,
                updated_at = $updatedAt
            WHERE id = $jobId;
            """;
        cmd.Parameters.AddWithValue("$status", status.ToString());
        cmd.Parameters.AddWithValue("$errorMessage", (object?)errorMessage ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$updatedAt", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$jobId", jobId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SaveTranslatedCuesAsync(
        long jobId,
        IEnumerable<BilingualCue> cues,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        foreach (var cue in cues)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO translation_cues (job_id, cue_index, start_ms, end_ms, source_text, translated_text)
                VALUES ($jobId, $cueIndex, $startMs, $endMs, $sourceText, $translatedText)
                ON CONFLICT(job_id, cue_index) DO UPDATE SET
                    start_ms = excluded.start_ms,
                    end_ms = excluded.end_ms,
                    source_text = excluded.source_text,
                    translated_text = excluded.translated_text;
                """;
            cmd.Parameters.AddWithValue("$jobId", jobId);
            cmd.Parameters.AddWithValue("$cueIndex", cue.Index);
            cmd.Parameters.AddWithValue("$startMs", (long)cue.Start.TotalMilliseconds);
            cmd.Parameters.AddWithValue("$endMs", (long)cue.End.TotalMilliseconds);
            cmd.Parameters.AddWithValue("$sourceText", cue.SourceText);
            cmd.Parameters.AddWithValue("$translatedText", cue.TranslatedText);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<BilingualCue>> GetTranslatedCuesAsync(
        long jobId,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT cue_index, start_ms, end_ms, source_text, translated_text
            FROM translation_cues
            WHERE job_id = $jobId
            ORDER BY cue_index ASC;
            """;
        cmd.Parameters.AddWithValue("$jobId", jobId);

        var cues = new List<BilingualCue>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            cues.Add(new BilingualCue(
                reader.GetInt32(0),
                TimeSpan.FromMilliseconds(reader.GetInt64(1)),
                TimeSpan.FromMilliseconds(reader.GetInt64(2)),
                reader.GetString(3),
                reader.GetString(4)));
        }

        return cues;
    }

    public async Task<int> DeleteJobsAsync(
        Guid itemId,
        string? targetLanguage = null,
        string? modelName = null,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();

        var clauses = new List<string> { "item_id = $itemId" };
        cmd.Parameters.AddWithValue("$itemId", itemId.ToString("D"));

        if (!string.IsNullOrWhiteSpace(targetLanguage))
        {
            clauses.Add("target_lang = $targetLang");
            cmd.Parameters.AddWithValue("$targetLang", targetLanguage.Trim());
        }

        if (!string.IsNullOrWhiteSpace(modelName))
        {
            clauses.Add("model_name = $modelName");
            cmd.Parameters.AddWithValue("$modelName", modelName.Trim());
        }

        cmd.CommandText = $"DELETE FROM translation_jobs WHERE {string.Join(" AND ", clauses)};";
        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task<int> DeleteByItemIdAsync(Guid itemId, CancellationToken cancellationToken = default) =>
        DeleteJobsAsync(itemId, null, null, cancellationToken);

    public async Task<OrphanCleanupResult> DeleteBySeriesIdAsync(Guid seriesId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        int removedJobs;
        await using (var jobsCmd = conn.CreateCommand())
        {
            jobsCmd.Transaction = tx;
            jobsCmd.CommandText = "DELETE FROM translation_jobs WHERE series_id = $seriesId;";
            jobsCmd.Parameters.AddWithValue("$seriesId", seriesId.ToString("D"));
            removedJobs = await jobsCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        int removedGlossaries;
        await using (var glossCmd = conn.CreateCommand())
        {
            glossCmd.Transaction = tx;
            glossCmd.CommandText = "DELETE FROM series_glossaries WHERE series_id = $seriesId;";
            glossCmd.Parameters.AddWithValue("$seriesId", seriesId.ToString("D"));
            removedGlossaries = await glossCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new OrphanCleanupResult(removedJobs, removedGlossaries);
    }

    public async Task<OrphanCleanupResult> SweepOrphansAsync(
        Func<Guid, bool> itemExists,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(itemExists);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        var orphanJobIds = new List<long>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id, item_id FROM translation_jobs;";
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var id = reader.GetInt64(0);
                var itemId = Guid.Parse(reader.GetString(1));
                if (!itemExists(itemId))
                {
                    orphanJobIds.Add(id);
                }
            }
        }

        var orphanGlossaryIds = new List<long>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id, series_id FROM series_glossaries;";
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var id = reader.GetInt64(0);
                var seriesId = Guid.Parse(reader.GetString(1));
                if (!itemExists(seriesId))
                {
                    orphanGlossaryIds.Add(id);
                }
            }
        }

        await using (var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            foreach (var id in orphanJobIds)
            {
                await using var del = conn.CreateCommand();
                del.Transaction = tx;
                del.CommandText = "DELETE FROM translation_jobs WHERE id = $id;";
                del.Parameters.AddWithValue("$id", id);
                await del.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            foreach (var id in orphanGlossaryIds)
            {
                await using var del = conn.CreateCommand();
                del.Transaction = tx;
                del.CommandText = "DELETE FROM series_glossaries WHERE id = $id;";
                del.Parameters.AddWithValue("$id", id);
                await del.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (orphanJobIds.Count > 0 || orphanGlossaryIds.Count > 0)
        {
            await using var vacuumCmd = conn.CreateCommand();
            vacuumCmd.CommandText = "PRAGMA incremental_vacuum;";
            await vacuumCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return new OrphanCleanupResult(orphanJobIds.Count, orphanGlossaryIds.Count);
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var fkCmd = conn.CreateCommand();
        fkCmd.CommandText = "PRAGMA foreign_keys = ON;";
        await fkCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return conn;
    }

    private static async Task<long> EnsureGlossaryHeaderAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Guid seriesId,
        string sourceLanguage,
        string targetLanguage,
        string? seriesName,
        CancellationToken cancellationToken)
    {
        var nowText = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        await using (var upsert = conn.CreateCommand())
        {
            upsert.Transaction = tx;
            upsert.CommandText = """
                INSERT INTO series_glossaries (series_id, source_lang, target_lang, series_name, updated_at)
                VALUES ($seriesId, $sourceLang, $targetLang, $seriesName, $updatedAt)
                ON CONFLICT(series_id, source_lang, target_lang) DO UPDATE SET
                    series_name = COALESCE(excluded.series_name, series_glossaries.series_name),
                    updated_at = excluded.updated_at;
                """;
            upsert.Parameters.AddWithValue("$seriesId", seriesId.ToString("D"));
            upsert.Parameters.AddWithValue("$sourceLang", sourceLanguage);
            upsert.Parameters.AddWithValue("$targetLang", targetLanguage);
            upsert.Parameters.AddWithValue("$seriesName", (object?)seriesName ?? DBNull.Value);
            upsert.Parameters.AddWithValue("$updatedAt", nowText);
            await upsert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var select = conn.CreateCommand();
        select.Transaction = tx;
        select.CommandText = """
            SELECT id
            FROM series_glossaries
            WHERE series_id = $seriesId AND source_lang = $sourceLang AND target_lang = $targetLang;
            """;
        select.Parameters.AddWithValue("$seriesId", seriesId.ToString("D"));
        select.Parameters.AddWithValue("$sourceLang", sourceLanguage);
        select.Parameters.AddWithValue("$targetLang", targetLanguage);

        return (long)(await select.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Failed to load glossary header id."));
    }

    private static async Task<IReadOnlyList<GlossaryTerm>> ReadGlossaryTermsAsync(
        SqliteConnection conn,
        long glossaryId,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT source, target, category, gender
            FROM glossary_terms
            WHERE glossary_id = $glossaryId
            ORDER BY length(source) DESC, source ASC;
            """;
        cmd.Parameters.AddWithValue("$glossaryId", glossaryId);

        var terms = new List<GlossaryTerm>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            terms.Add(new GlossaryTerm(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3)));
        }

        return terms;
    }

    private static TranslationJobRecord ReadJobRecord(SqliteDataReader reader)
    {
        return new TranslationJobRecord(
            reader.GetInt64(0),
            Guid.Parse(reader.GetString(1)),
            Guid.Parse(reader.GetString(2)),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6),
            Enum.Parse<TranslationJobStatus>(reader.GetString(7), ignoreCase: true),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            DateTimeOffset.Parse(reader.GetString(9), CultureInfo.InvariantCulture));
    }
}
