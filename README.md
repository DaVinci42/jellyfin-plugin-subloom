<div align="center">
  <img src="logo.png" alt="SubLoom" width="88" height="88" />
  <h1>SubLoom</h1>
  <p>On-demand bilingual SRT subtitle generator for <strong>Jellyfin 12.4</strong>, powered by OpenAI-compatible LLMs.</p>
</div>

## Preview

| Episode — Idle | Episode — Ready |
| :---: | :---: |
| ![Episode idle](assets/episode-idle.webp) | ![Episode ready](assets/episode-ready.webp) |

| Series — Batch Progress | Settings |
| :---: | :---: |
| ![Series progress](assets/series-progress.webp) | ![Settings](assets/settings.webp) |

## Highlights

- **No ASR**: Translates existing sidecar or embedded soft subtitles (`ffmpeg`) into clean, tag-free bilingual `.srt` (`Target\nSource`) that respects every client's native style.
- **Series-aware context**: Uses Jellyfin metadata, SQLite series glossaries, per-chunk term filtering, and fixed cast gender blocks for consistent names and pronouns across episodes.
- **Native admin UI**: Minimal borderless controls on **Series, Season, Movie, and Episode** pages (Generate / Regenerate / Delete) with live progress and automatic subtitle dropdown refresh.
- **Model-scoped cache & cleanup**: Separate caches per `(item, language, model)` with per-batch checkpoints, automatic cleanup on item removal, and a weekly orphan sweep.

## Install

1. **Dashboard → Plugins → Repositories** → add:
   ```text
   https://github.com/DaVinci42/jellyfin-plugin-subloom/releases/latest/download/manifest.json
   ```
2. Install **SubLoom** from the Catalog and restart Jellyfin.
3. Configure your OpenAI-compatible **Base URL**, **API Key(s)**, and **Model** under **Plugins → SubLoom**.

<details>
<summary><strong>Admin REST API</strong></summary>

| Method | Path | Purpose |
| :--- | :--- | :--- |
| `GET` | `/SubLoom/Items/{id}/Status?lang=` | Status & progress (Series / Season / Movie / Episode) |
| `POST` | `/SubLoom/Items/{id}/Generate?lang=` | Queue background generation & save `*.subloom.srt` |
| `POST` | `/SubLoom/Items/{id}/Refresh?lang=` | Force re-translate with current model |
| `DELETE` | `/SubLoom/Items/{id}?lang=&model=` | Cancel jobs, delete cache & `*.subloom.srt` |
| `GET` | `/SubLoom/Tasks` | Active and stored jobs |
| `POST` | `/SubLoom/TestConnection` | Probe configured or form-provided LLM provider & models |
| `GET/POST` | `/SubLoom/Glossaries/{seriesId}/Export\|Import` | Glossary JSON/CSV backup & restore |
| `POST` | `/SubLoom/Glossaries/{seriesId}/TermFix` | Targeted literal/smart term fix on cached cues |
| `POST` | `/SubLoom/Cleanup/Orphans` | Sweep orphaned cache & glossary entries |

</details>

## Development

```bash
nix develop
dotnet build --configuration Release && dotnet test --configuration Release
```
