# ADR 0381: Pure-Managed WebExporter Boundary, Closed-Loop Browser Intent Import & Fast CI Smoke Profile

- **Status:** Accepted
- **Date:** 2026-12-28
- **Deciders:** slmao
- **Acceptance:** Accepted by human reviewer (slmao, 2026-12-28) alongside Spec 0347 and Plan 0347
- **Related Spec:** [Spec 0347](../specs/0347-p1a-threejs-web-exporter-and-fast-ci.md)

## Context

Formal P0-C M5 execution (`N = 3` paired 30-round trajectories, `AB / BA / AB`, `Gemini Neon (XHigh)`) passed every pre-registered `P1_GO` criterion (`88.075s` vs. `224.894s` median `LateVerifiedCost`, `-60.84%`, `94.4%` vs. `88.9%` completion, `0/90` landed protected regressions, `9/9` Windows `publish-active` `VVL = 0`), unlocking P1-A ([ADR 0362](0362-ai-iterative-gameplay-p0-boundaries-and-offline-snapshot-direction.md) D5).

P1-A must bridge Atlantis's authoritative offline snapshot workspace (`Atlantis.Experiment.Authoring`, [ADR 0365](0365-offline-immutable-snapshot-workspace-and-restricted-patch-surface.md)) to Three.js browser review/picking without: (1) duplicating scene/protection validators in C++ or JS, (2) coupling Node.js/npm into CMake or Linux CI, (3) opening a direct browser write path that bypasses `workspace.lock` or `TidefrontOracle`, or (4) burdening routine CI with full 30-round benchmark trajectories.

## Decision

### D1 — Pure-Managed Authoring-Only Module (`Atlantis.WebExport.Authoring`)
- Place Web export and intent import in a dedicated `net10.0` library (`src/csharp/Atlantis.WebExport.Authoring/`, zero NuGet, zero `unsafe`/P/Invoke, AOT-safe) depending solely on `Atlantis.Gameplay` and `Atlantis.Experiment.Authoring`.
- Enforce exclusion from runtime/game projects (`Atlantis.Engine`, `Atlantis.Android`, `examples/csharp/*`, `templates/blank_csharp/*`) via `tests/csharp/check_csharp_rules.cmake` and from published deliverables via `ExperimentWorkspace.ForbiddenPublishedBinaries`.
- Keep C++ `src/`, `Atlantis.Engine`, `atlantis_runtime_capi`, `atlantis.remote/1`, `ValidatedSceneData`, and `NuGet.config` untouched, with zero Node.js/npm dependency in CMake or required Linux CI jobs.

### D2 — Deterministic glTF 2.0 + `object_map.json` + Zero-Build Static Three.js Viewer
- Export canonical, byte-deterministic glTF 2.0 (`scene.gltf` + `scene.bin`) with exact Atlantis YXZ Euler → unit quaternion (`w >= 0`) conversion matching Atlantis World / Three.js 16-float world matrices within `<= 1e-5`.
- Emit digest-bound `object_map.json` (`atlantis.web_object_map/1`) as the single authoritative bridge for `EntityGuid`, protection locks, writable fields, read-only components, and SHA-256 provenance, plus optional `diff_overlay.json` (`atlantis.web_diff_overlay/1`) for candidate visual diffing.
- Ship an offline-capable static ES-module browser shell (`viewer/index.html` + `viewer/viewer.js`) with configurable `--three-module-base` import map and zero build step or CI network fetch.

### D3 — Closed-Loop `atlantis.web_intent/1` Import Through One Validator
- Browser reviews never mutate workspace files directly; they emit an `atlantis.web_intent/1` JSON payload carrying `baseVersion`, `baseDigest`, `sceneSha256`, `protectionSha256`, and bounded transform edits.
- `WebIntentImporter` enforces exact active-version provenance matching (`EX_STALE_BASE_VERSION` on any drift) and delegates all authorization/materialization exclusively to `ExperimentWorkspace.ProposeScenePatch` (`ScenePatchValidator`) — yielding a `PENDING` candidate still gated by `TidefrontOracle verify` and explicit `accept`.
- Owner-only `--as-human` CLI commit routes through `ExperimentWorkspace.ApplyHumanEdit` and is never exposed on MCP.

### D4 — Thin Additive CLI & Opt-In MCP Surface
- Expose `export-web` and `import-web-intent` on `Atlantis.Experiment.Cli` and additive `experiment.export_web` / `experiment.import_web_intent` on `Atlantis.Mcp --experiment-workspace` (closed 9-tool surface; zero change when flag omitted).
- `experiment.export_web` refuses output paths overlapping protected workspace internals (`versions/`, `candidates/`, `ledger.jsonl`, manifests, `workspace.lock`).

### D5 — Fast 6-Round Stratified CI Smoke Profile Beside Immutable 30-Round Official Deck
- Keep `benchmarks/p0c_tidefront/tasks/official_30_rounds.json` + `.sha256` immutable for formal Go/No-Go benchmarks ([ADR 0368](0368-p0c-paired-30-round-benchmark-and-shared-oracle-protocol.md)).
- Add `benchmarks/p0c_tidefront/tasks/ci_smoke_6_rounds.json` (covering all 4 task kinds plus mid-round `H01` and before-round `H02` human edits) and `--fast-ci` mode on `self_test.py` (`< 15s` deterministic smoke) alongside the GPU-free Tier 1 CTest suite `csharp: webexport` (`< 5s`).

## Consequences

### Positive

- Single source of truth for scene parsing, protection locks, and staleness enforcement (`ExperimentWorkspace`), eliminating C++/JS validator drift.
- Zero runtime/engine footprint, zero NuGet/Node build coupling, and fast Tier 1 Linux CI (`< 5s` WebExport tests; `< 15s` fast P0-C smoke).
- Browser reviewers and external web/AI tools gain immediate Three.js 3D inspection and safe round-trip transform proposals without compromising Atlantis's authority.

### Negative / Trade-offs

- P1-A supports static text meshes (`v3`) and scenes (`v7`); PBR textures, materials, and skeletal animations require additive follow-up extensions.
- Offline users viewing `viewer/index.html` locally must serve the folder over a local static server with a local Three.js module path (standard ES-module browser CORS rule).

## Alternatives Considered

- **Native C++ `web_exporter` tool:** Rejected — duplicates managed `ExperimentWorkspace` / `ProtectionDocument` / `ScenePatchValidator` logic and expands C++ CI scope unnecessarily.
- **Live HTTP/WebSocket edit server inside the browser viewer:** Rejected — introduces concurrent write state outside `workspace.lock` and risks bypassing `TidefrontOracle`.
- **Replace the 30-round official deck with a shorter deck:** Rejected — breaks pre-registered P0-C comparability; a separate 6-round CI smoke deck achieves fast CI without weakening formal gates.
