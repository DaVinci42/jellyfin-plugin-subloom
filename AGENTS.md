# SubLoom (`jellyfin-plugin-subloom`)

> **Maintenance Rule**: Whenever architecture, module boundaries, database schema, configuration fields, build/test commands, or phased milestones change, you **MUST** update this `AGENTS.md` in the same change so it remains the single source of truth.

## Overview

**SubLoom** is a native Jellyfin plugin (`net10.0`) that generates bilingual subtitles on demand using user-supplied OpenAI-compatible LLM providers.

- **Trigger model**: Primary admin Web UI controls (state-aware native inline links with automatic zh/en i18n) injected onto **Series, Season, Movie, and Episode** detail pages via `WebUiInjectionMiddleware` + `/SubLoom/client.js` (toggleable via `EnableWebUiIntegration`), plus native `ISubtitleProvider` ("Edit Subtitles -> Search") fallback.
- **Source subtitles**: Existing sidecar subtitles first, falling back to embedded soft subtitles extracted via `ffmpeg`. **No ASR / speech-to-text.**
- **Languages**: Language-agnostic pipeline with sensible defaults for Chinese (target language on top, source language below). Language pair is derived from Jellyfin's search request and video audio/subtitle tracks.

## Target Environment & Version Anchoring

- **Jellyfin Server**: `12.4` (`targetAbi: 12.4.0.0`, `AssemblyVersion: 12.4.0`)
- **Runtime / SDK**: `.NET 10` (`net10.0`)
- **Dev environment**: Nix Flake + `direnv` (`flake.nix`, `.envrc` with `use flake`) providing `dotnet-sdk_10`, `ffmpeg`, `sqlite`, and `uv`.
- **Single source of truth**: `Directory.Build.props` pins `<JellyfinVersion>`, `<JellyfinTargetAbi>`, and `<TargetFramework>`, and `Directory.Packages.props` centrally manages all NuGet versions (including pinning `Microsoft.Data.Sqlite` to `10.0.14` to match the Jellyfin 12.4 host runtime). `Jellyfin.Controller`, `Jellyfin.Model`, and `Microsoft.Data.Sqlite` are referenced with `<ExcludeAssets>runtime</ExcludeAssets>` in the plugin project so host assemblies are never bundled (the test project references them normally at runtime).
- **Distribution**: Standard Jellyfin plugin repository (`build.yaml` + `jprm` packaging -> GitHub Release assets `.zip` + `manifest.json` served via `releases/latest/download/manifest.json`). Plugin version evolves independently (4-part semver); compatibility is declared strictly via `targetAbi`.
- **Release Changelog Rule**: Before tagging a release (`vX.Y.Z`), always update `build.yaml` (`changelog`) with a concise summary of user-facing changes. `.github/workflows/release.yml` also sets `generate_release_notes: true` so every GitHub Release includes a structured changelog.

## Core Architecture & Design Decisions

### 1. Unified Stack & Reactive Orchestration
- Single native C# plugin (no external companion service).
- **`System.Reactive` (Rx.NET)** orchestrates the entire lifecycle as pure declarative streams (`Observable.Defer`, `SelectMany`, `Merge(maxConcurrent)`, `Scan`, `Concat`, `Catch`, `Finally`) with no manual `TaskCompletionSource` bridges:
  - `JobCoordinator` is the single source of truth for active job state (`ReplaySubject<JobProgress>`), deduplicating concurrent requests and orchestrating sequential `Series`/`Season` batches via `EnqueueSequentialBatch`.
  - Sidecar writing and Jellyfin metadata refresh run as a first-class `JobStage.Saving` step inside the same Rx stream so UI polling only sees `Ready` once the library has refreshed.

### 2. LLM Layer
- Built on **`Microsoft.Extensions.AI`** + **`Microsoft.Extensions.AI.OpenAI`** (`IChatClient`) rather than hand-rolled HTTP clients.
- Supports any standard OpenAI-compatible `/v1/chat/completions` endpoint.
- Uses `DelegatingChatClient` middleware for comma-separated **multi-API-key rotation** and 429/5xx failover.
- Two model slots: `MainModel` (translation & optional refine pass) and `FastModel` (glossary NER pre-pass & term-fix; defaults to `MainModel`).

### 3. Clean Bilingual SRT Output (Unified Format)
- **`SubLoom Bilingual (SRT)`**: Clean two-line output (`Target\nSource`) with **no HTML tags**, respecting every client's native subtitle styling globally (ASS output intentionally removed for cross-client style consistency).
- Detail-page generation writes sidecars named `{videoStem}.{lang}.subloom.srt` and refreshes item metadata, ensuring `Delete` removes only SubLoom-generated files.

### 4. Context & Glossary Pipeline (Inspired by `TranslateBooksWithLLMs`)
1. **Jellyfin Metadata**: Pull `Series` / `Season` / `Episode` title, `OriginalTitle`, `Overview`, `Genres`, and `People` (`Role`) directly via `ILibraryManager`.
2. **Series-scoped Glossary & Cast (SQLite)**: Keyed by `(series_id, source_lang, target_lang)` (movies use `item_id`). Pre-pass runs incremental NER extraction (`{source, target, category, gender}`) and locks previously established renderings across episodes.
3. **Per-chunk Glossary Filter**: Inject only terms matching the current chunk (Latin word-boundary / CJK substring, longest-first, capped) to save tokens and keep focus.
4. **Fixed Cast Block**: Inject gendered character/addressing entries identically into **every chunk's** system prefix to prevent pronoun drift and maximize LLM prompt-cache hit rates.
5. **Scene Chunking & Sliding Window**: Split by subtitle silence gaps (`> 2.5s`) into ~30-50 cue batches, attaching read-only previous context (source + translation) and next preview (source only).
6. **Post-processing & Optional Refine**: CJK-aware punctuation cleanup, untranslated-line detection/retry, optional second-pass literary refine, and **Term-Fix** (literal or lightweight LLM targeted correction on already-cached subtitles without re-translating the whole episode).

### 5. Persistence & Lifecycle Cleanup
- **SQLite (`Microsoft.Data.Sqlite`, WAL mode)** stores:
  - `series_glossaries` / `glossary_terms` (with JSON/CSV import & export fallback)
  - `translation_jobs` / `translation_cues` keyed by `(item_id, target_lang, model_name)` so switching models creates a new translation without overwriting previous model caches, and individual caches can be deleted via `DELETE /SubLoom/Tasks/{itemId}?lang=...&model=...`
- **Automatic cleanup**:
  - Real-time: subscribe to `ILibraryManager.ItemRemoved` to cascade-delete episode jobs or series/movie glossaries and jobs.
  - Fallback: low-frequency `IScheduledTask` orphan sweeper checks stored IDs against `ILibraryManager.GetItemById` and runs `PRAGMA incremental_vacuum`.

## Repository Layout

```text
jellyfin-plugin-subloom/
├── AGENTS.md
├── flake.nix / flake.lock / .envrc
├── Directory.Build.props              # Single source of truth for JellyfinVersion & TFM
├── Directory.Packages.props           # Central NuGet package version management
├── build.yaml                         # jprm packaging metadata
├── Jellyfin.Plugin.SubLoom.sln
├── Jellyfin.Plugin.SubLoom/
│   ├── Plugin.cs
│   ├── PluginServiceRegistrator.cs
│   ├── Configuration/                 # PluginConfiguration + configPage.html
│   ├── Web/                           # WebUiInjectionMiddleware + embedded client.js
│   ├── Providers/                     # SubLoomSubtitleProvider (ISubtitleProvider)
│   ├── Api/                           # Item Generate/Refresh/Delete, Tasks, Glossary, Term-Fix
│   ├── Pipeline/                      # Rx.NET JobCoordinator, TranslationPipeline, SubtitleDeliveryService, SceneChunker
│   ├── Context/                       # MetadataCollector, GlossaryExtractor/Filter, TermFixer
│   ├── Storage/                       # SQLite store, migrations, orphan cleanup
│   ├── Subtitles/                     # SourceExtractor, SRT parser & renderer, PostProcessor
│   └── Llm/                           # IChatClient factory, key-rotation middleware
└── Jellyfin.Plugin.SubLoom.Tests/     # xUnit tests (pure unit, FakeChatClient Rx, ffmpeg fixture)
```

## Development Commands

```bash
# Enter dev shell (automatic with direnv)
nix develop

# Format check, build, and test (no Jellyfin server required)
dotnet format --verify-no-changes
dotnet build --configuration Release
dotnet test
```

## Phased Implementation Plan

All 6 core implementation phases are complete and verified locally (`dotnet build --configuration Release` + `dotnet test`, 33 passing tests). Next milestone: live integration testing against a Jellyfin 12.4 server.

1. **Phase 1 - Project Skeleton & Version Anchoring** *(done)*: `Directory.Build.props`, `Directory.Packages.props`, `build.yaml`, `.sln`, `Jellyfin.Plugin.SubLoom` plugin entry + configuration model/page, `Jellyfin.Plugin.SubLoom.Tests`.
2. **Phase 2 - Subtitle Core** *(done)*: `LanguageNormalizer`, `SrtParser`, `SrtRenderer` (clean bilingual, target-on-top), `AssRenderer` (1080p dual-style), `SubtitlePostProcessor`, `SourceExtractor` (sidecar-first + `ffmpeg` embedded soft subtitle) with unit and `ffmpeg` `.mkv` fixture tests.
3. **Phase 3 - SQLite Persistence & Cleanup** *(done)*: WAL-mode `SubLoomStore` (`series_glossaries`, `glossary_terms`, `translation_jobs`, `translation_cues`), `GlossarySerializer` (JSON/CSV), cascade delete & `SweepOrphansAsync` with tests.
4. **Phase 4 - LLM & Context Engine** *(done)*: `SubLoomChatClientFactory` (`Microsoft.Extensions.AI.OpenAI`), `RotatingKeyChatClient` (multi-key failover), `LlmJsonParser`, `GlossaryFilter` (per-chunk + fixed Cast Block), `GlossaryExtractor`, `TermFixer` with `FakeChatClient` tests.
5. **Phase 5 - Rx.NET Translation Pipeline** *(done)*: `SceneChunker`, reactive `TranslationPipeline` (`Merge(maxConcurrent)`, recursive batch-halving, SQLite checkpoint resume, optional refine pass), `JobCoordinator` (`ReplaySubject` dedup/progress/cancel) with pipeline tests.
6. **Phase 6 - Jellyfin Integration & Release Automation** *(done)*: `SubLoomSubtitleProvider`, `MetadataCollector`, `MediaLifecycleCleanupService` (`ItemRemoved`), `OrphanCleanupTask` (`IScheduledTask`), `SubLoomController` REST API, updated `configPage.html`, and `.github/workflows/{ci,release}.yml` (publishing `.zip` + `manifest.json` as GitHub Release assets).
