# SubLoom (`jellyfin-plugin-subloom`)

On-demand bilingual subtitle generation plugin for **Jellyfin 12.4 (.NET 10)** powered by user-supplied OpenAI-compatible LLMs.

## Features

- **Manual on-demand trigger**: Integrates via Jellyfin's native `ISubtitleProvider` (*Edit Subtitles → Search*). No automatic background spam.
- **No ASR required**: Extracts existing sidecar subtitles first, falling back to embedded soft text subtitles via `ffmpeg` (deprioritizing forced tracks and preferring original audio tracks).
- **Dual-format output from a shared cache**:
  - **SRT**: Clean two-line bilingual output (target on top, source below) with zero HTML tags so every client's native subtitle style applies cleanly.
  - **ASS**: 1080p baseline dual-style layout (larger white primary line + smaller light-gray secondary line) using Jellyfin's fallback sans-serif font.
- **Context & terminology consistency** (inspired by `TranslateBooksWithLLMs`):
  - Pulls Jellyfin `Series` / `Season` / `Episode` metadata, synopses, genres, and cast roles.
  - Persists series-scoped glossaries in SQLite (WAL mode) keyed by `(series_id, source_lang, target_lang)` with target-locking incremental NER extraction.
  - Injects per-chunk filtered glossary entries alongside a prompt-cache-friendly fixed cast gender block.
  - Supports JSON/CSV glossary import/export and post-translation **Term-Fix** (literal or smart).
- **Reactive Rx.NET pipeline**: Silence-gap scene chunking with sliding windows, `Merge(maxConcurrent)` concurrency control, recursive batch halving on malformed/moderated responses, per-batch checkpoint resume, and `ReplaySubject` request deduplication.
- **Model-scoped cache & automatic cleanup**: Caches are keyed by `(item_id, target_lang, model_name)` so switching models generates fresh translations without losing earlier versions. Deleted items are cleaned up via `ILibraryManager.ItemRemoved` and a weekly orphan-sweep scheduled task.

## Installation

1. In Jellyfin Dashboard → **Plugins → Repositories**, add the latest release `manifest.json` URL:
   ```text
   https://github.com/DaVinci42/jellyfin-plugin-subloom/releases/latest/download/manifest.json
   ```
2. Install **SubLoom** from the Catalog and restart Jellyfin.
3. Open **Dashboard → Plugins → SubLoom** and configure:
   - **LLM Base URL** (e.g. `https://api.openai.com/v1` or local OpenAI-compatible gateway)
   - **API Keys** (comma-separated for automatic 429/5xx rotation)
   - **Main Model** and optional **Fast Model** (used for glossary extraction and smart term-fix)

## Usage

Open any Movie or Episode → **⋮ → Edit Subtitles** → select target language → **Search** → download either the **SRT** or **ASS** bilingual entry.

## Admin REST API

All endpoints require Jellyfin admin elevation (`Authorization` token):

| Method | Path | Description |
| :--- | :--- | :--- |
| `GET` | `/SubLoom/Tasks` | List active progress and stored jobs |
| `POST` | `/SubLoom/Tasks/{itemId}/Cancel?lang=&model=` | Cancel matching active job(s) |
| `DELETE` | `/SubLoom/Tasks/{itemId}?lang=&model=` | Cancel and delete cached job(s) |
| `GET` | `/SubLoom/Glossaries` | List all series glossaries |
| `GET` | `/SubLoom/Glossaries/{seriesId}/Export?sourceLang=&targetLang=&format=json\|csv` | Export glossary |
| `POST` | `/SubLoom/Glossaries/{seriesId}/Import` | Replace glossary from JSON/CSV |
| `POST` | `/SubLoom/Glossaries/{seriesId}/TermFix` | Run literal or smart term-fix on cached series subtitles |
| `POST` | `/SubLoom/Cleanup/Orphans` | Trigger immediate orphan cache/glossary sweep |

## Development

Requires Nix with flakes (automatic via `direnv` + `.envrc`) or `.NET 10 SDK` + `ffmpeg`:

```bash
nix develop
dotnet build --configuration Release
dotnet test --configuration Release
```

Target Jellyfin version and ABI are anchored centrally in `Directory.Build.props` and `Directory.Packages.props`. Tagging `vX.Y.Z` triggers `.github/workflows/release.yml` to build, package via `jprm`, append to the previous release's `manifest.json`, and publish both the `.zip` and `manifest.json` as GitHub Release assets.
