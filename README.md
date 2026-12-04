# SubLoom (`jellyfin-plugin-subloom`)

On-demand bilingual SRT subtitle generation plugin for **Jellyfin 12.4 (.NET 10)** powered by user-supplied OpenAI-compatible LLMs.

## Features

- **Detail-page controls (Admin Web UI)**: Renders a minimal bordered SubLoom footer panel at the bottom of **Series, Season, Movie, and Episode** detail pages (with automatic Chinese/English i18n), keeping the main media view clean while offering state-aware Generate / Regenerate / Delete actions and automatic subtitle dropdown refresh.
- **Native `ISubtitleProvider` fallback**: Also integrates into *Edit Subtitles → Search* for non-Web clients.
- **Clean bilingual SRT only**: Outputs pure two-line bilingual `.srt` (`Target\nSource`, zero HTML tags) so every Jellyfin client's native subtitle styling stays consistent. Generated sidecars use `*.<lang>.subloom.srt` so deletion never touches unrelated subtitles.
- **No ASR required**: Extracts existing sidecar subtitles first, falling back to embedded soft text subtitles via `ffmpeg` (deprioritizing forced tracks and preferring original audio tracks).
- **Context & terminology consistency** (inspired by `TranslateBooksWithLLMs`):
  - Pulls Jellyfin `Series` / `Season` / `Episode` metadata, synopses, genres, and cast roles.
  - Persists series-scoped glossaries in SQLite (WAL mode) keyed by `(series_id, source_lang, target_lang)` with target-locking incremental NER extraction (season generation runs episodes sequentially so episode 1 locks the series glossary).
  - Injects per-chunk filtered glossary entries alongside a prompt-cache-friendly fixed cast gender block.
  - Supports JSON/CSV glossary import/export and post-translation **Term-Fix** (literal or smart).
- **Reactive Rx.NET pipeline**: Silence-gap scene chunking with sliding windows, `Merge(maxConcurrent)` concurrency control, recursive batch halving on malformed/moderated responses, per-batch checkpoint resume, and `ReplaySubject` request deduplication.
- **Model-scoped cache & automatic cleanup**: Caches are keyed by `(item_id, target_lang, model_name)` so switching models generates fresh translations without overwriting earlier versions. Deleted items are cleaned up via `ILibraryManager.ItemRemoved` and a weekly orphan-sweep scheduled task.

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
   - **Default Target Language** (used by detail-page buttons, default `zh-Hans`)

## Usage

- **Web UI (Recommended)**: Open any **Movie**, **Season**, or **Episode** detail page as an admin and click **Generate**, **Refresh**, or **Delete** in the SubLoom control bar.
- **Subtitle Search**: Open any Movie or Episode → **⋮ → Edit Subtitles** → pick language → **Search** → download the SubLoom bilingual SRT entry.

## Admin REST API

All endpoints except `/SubLoom/client.js` require Jellyfin admin elevation (`Authorization` token):

| Method | Path | Description |
| :--- | :--- | :--- |
| `GET` | `/SubLoom/client.js` | Embedded Web UI detail-page script (anonymous) |
| `GET` | `/SubLoom/Items/{itemId}/Status?lang=` | Status & progress for a Movie, Season, or Episode |
| `POST` | `/SubLoom/Items/{itemId}/Generate?lang=` | Queue background bilingual SRT generation & sidecar save |
| `POST` | `/SubLoom/Items/{itemId}/Refresh?lang=` | Force re-translation with current model & overwrite sidecar |
| `DELETE` | `/SubLoom/Items/{itemId}?lang=&model=` | Cancel jobs, delete SQLite cache and `*.subloom.srt` files |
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
