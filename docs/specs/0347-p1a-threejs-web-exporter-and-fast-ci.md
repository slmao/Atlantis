# Spec 0347: P1-A — Three.js WebExporter, Protection-Mapped Browser Review & Fast CI Regression Profile

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-28
- **Related Plan(s):** [Plan 0347](../plans/0347-p1a-threejs-web-exporter-and-fast-ci.md)
- **Approval:** Approved by human reviewer (slmao, 2026-12-28), authorizing implementation through verification and review-ready PR
- **Related ADR(s):** [ADR 0381](../adr/0381-web-exporter-authoring-boundary-intent-import-and-fast-ci-profile.md) (Accepted), [ADR 0362](../adr/0362-ai-iterative-gameplay-p0-boundaries-and-offline-snapshot-direction.md) (Accepted), [ADR 0365](../adr/0365-offline-immutable-snapshot-workspace-and-restricted-patch-surface.md) (Accepted), [ADR 0368](../adr/0368-p0c-paired-30-round-benchmark-and-shared-oracle-protocol.md) (Accepted)

## Summary

Deliver **P1-A** ([ADR 0362](../adr/0362-ai-iterative-gameplay-p0-boundaries-and-offline-snapshot-direction.md) D5) following the formal `N = 3` P0-C M5 `P1_GO` gate (`88.075s` vs. `224.894s` median `LateVerifiedCost`, `-60.84%`, `94.4%` vs. `88.9%` verified completion, `0/90` landed protected regressions, `9/9` Windows `publish-active` `VVL = 0`): add a pure-managed `Atlantis.WebExport.Authoring` module that exports authoritative offline snapshots into deterministic glTF 2.0 + digest-bound `object_map.json` + optional candidate `diff_overlay.json` + an offline-capable static Three.js browser review shell, closes the review loop via `atlantis.web_intent/1` gated strictly by `ExperimentWorkspace`, exposes thin CLI/MCP verbs, and introduces a fast 6-round stratified CI regression profile (`--fast-ci`) so routine verification runs in seconds while preserving the sealed 30-round official benchmark deck intact.

## Motivation / Problem Statement

1. **No lightweight Web/Three.js review bridge:** P0-B proved offline snapshot isolation and protection enforcement via CLI/MCP, but designers, reviewers, and web-native AI tools cannot inspect a workspace version or AI candidate in a browser, see locked vs. writable entities visually, or return bounded transform review edits without touching raw `.scene.txt` files.
2. **Routine 30-round benchmark verification is too slow for CI iteration:** `self_test.py`'s `P0C-04` currently executes 30-round trajectories across 3 arms plus a failure trajectory (120 mock rounds) on every run, and live 30-round validation takes hours. Routine PR/CI gates need a fast stratified smoke profile (`< 15s` deterministic smoke; `< 5s` Tier 1 C# WebExport suite) without weakening or mutating the sealed 30-round formal gate.

## Goals

- Export any `ExperimentWorkspace` active version, isolated candidate (`cand_<id>`), or standalone project directory into a byte-deterministic glTF 2.0 + `object_map.json` + static Three.js review bundle using pure managed C# (`net10.0`, zero NuGet, zero Node/npm in CMake or Linux CI).
- Preserve exact `<= 1e-5` 16-float world-matrix parity across parented hierarchies (`Atlantis` YXZ Euler → glTF unit quaternion → Three.js `matrixWorld`) and surface locked/writable protection boundaries visually in the browser.
- Round-trip browser review edits (`atlantis.web_intent/1`) strictly through `ExperimentWorkspace.ProposeScenePatch` (`ScenePatchValidator` + `baseVersion`/digest staleness guard + `TidefrontOracle` verification) — zero direct file writes or validator duplication.
- Expose additive CLI (`export-web`, `import-web-intent`) and opt-in MCP (`experiment.export_web`, `experiment.import_web_intent`) verbs.
- Provide a fast stratified 6-round CI smoke deck (`ci_smoke_6_rounds.json`) and `--fast-ci` runner mode for `benchmarks/p0c_tidefront/harness/self_test.py` while keeping `official_30_rounds.json` + `.sha256` immutable.

## Non-Goals

- No edits to C++ `src/`, `shaders/`, `Atlantis.Engine`, `Atlantis.Gameplay`, `atlantis_runtime_capi`, `atlantis.remote/1`, `ValidatedSceneData`, `official_30_rounds.json`, or `NuGet.config`.
- No browser-side gameplay runtime replacement, WebGPU/WebGL engine port, or live multi-user sync server (Atlantis remains the single authoritative engine/world).
- No Avalonia `Atlantis.Editor` panels (deferred to P1-B), no shared `Atlantis.Rules.Core` extraction or second game slice (P1-C), and no TypeScript rule compiler (post-P1 A/B ablation per [ADR 0362](../adr/0362-ai-iterative-gameplay-p0-boundaries-and-offline-snapshot-direction.md) D5).
- No Node.js/npm coupling in CMake engine targets or Linux CI required jobs.

## Requirements

### Functional

- **R1 — Authoring-Only Pure-Managed Module (`src/csharp/Atlantis.WebExport.Authoring/`):**
  - `net10.0`, zero NuGet, zero `unsafe`/P/Invoke, AOT-safe; depends only on `Atlantis.Gameplay` and `Atlantis.Experiment.Authoring`.
  - Explicitly forbidden from `Atlantis.Engine`, `Atlantis.Android`, `examples/csharp/*`, and `templates/blank_csharp/*` in `tests/csharp/check_csharp_rules.cmake`, and listed in `ExperimentWorkspace.ForbiddenPublishedBinaries`.

- **R2 — Deterministic glTF 2.0 & `object_map.json` (`atlantis.web_object_map/1`) Export:**
  - Reads `assets/asset_catalog.txt`, static meshes (`atlantis_static_mesh_source_version: 3`, deduplicated per `AssetGuid`, packing `POSITION`, `NORMAL`, `TEXCOORD_0`, and `uint16`/`uint32` `INDICES` with exact `min`/`max` bounds), scene source (`atlantis_scene_source_version: 7`), protection sidecar (`tidefront.protection/1` when present), component sidecar (`atlantis.scene_components/1` when present), and wave schedule (`tidefront.waves/1` when present).
  - Emits byte-deterministic `scene.gltf` + `scene.bin` (glTF 2.0, right-handed Y-up): converts Atlantis YXZ Euler angles (`R = R_y(yaw) * R_x(pitch) * R_z(roll)`) to canonical unit quaternions (`w >= 0` sign-normalized) so reconstructed 16-float world matrices match Atlantis World / `TidefrontLevel` within `<= 1e-5` across all root and child nodes; exports active perspective camera (`cameras[0]`), directional light metadata, and per-node `extras.atlantis` (`nodeId`, `entityGuid`, `protectionMode`, `label`).
  - Emits canonical `object_map.json` (`atlantis.web_object_map/1`) containing provenance (`sourceKind`, `baseVersion`, `candidateId`, `contentDigest`, `sceneSha256`, `protectionSha256`, `componentsSha256`, `waveSha256`, `gltfSha256`, `binSha256`) and sorted per-node records (`gltfNodeIndex`, `nodeId`, `entityGuid`, `parentEntityGuid`, `label`, `protectionMode`: `"locked"|"writable"|"read_only"`, `locks[]`, `allowedFields[]`, `expectedWorldPosition`, `localTrs`, `worldMatrix16`, read-only `components[]`, `meshGuid`).

- **R3 — Candidate Diff Overlay & Static Three.js Browser Review Shell:**
  - When exporting a candidate (`--candidate <cid>`) or passing `--compare-base <version>`, emits `diff_overlay.json` (`atlantis.web_diff_overlay/1`) capturing changed entities (`entityGuid`, `label`, `beforeTrs`, `afterTrs`) and wave summary deltas (`movedSpawns[]`, `beforePulseTicks[]`, `afterPulseTicks[]`).
  - Emits static `viewer/index.html` + `viewer/viewer.js` (zero build step, zero remote network fetches during build/CI, configurable `--three-module-base` import map defaulting to `./vendor/three/`):
    - Loads `../scene.gltf`, `../object_map.json`, and optional `../diff_overlay.json` via Three.js `GLTFLoader`.
    - Renders locked entities (and locked ancestors) with red lock overlays and disables transform gizmos on them; highlights writable entities with click-to-pick, `TransformControls` (translate/rotate/scale respecting `allowedFields[]`), numeric TRS inspector, read-only component view, and optional baseline ghost overlay from `diff_overlay.json`.
    - Exports browser review edits solely by downloading/copying an `atlantis.web_intent/1` JSON document (never writing directly to workspace files).

- **R4 — Closed-Loop `atlantis.web_intent/1` Import via `ExperimentWorkspace`:**
  - Schema `atlantis.web_intent/1`: `{ schema, baseVersion, baseDigest, sceneSha256, protectionSha256, actor, selectedEntityGuids[], edits[{ entityGuid, position?, rotation?, scale? }], notes }`.
  - Strict parser rejects malformed JSON, unknown fields, non-finite floats, empty/no-op edits (`NO_EFFECTIVE_CHANGE`), and mismatched provenance (`baseVersion`, `baseDigest`, `sceneSha256`, or `protectionSha256` != current active snapshot → `EX_STALE_BASE_VERSION`).
  - Delegates all edit authorization and candidate materialization exclusively to `ExperimentWorkspace.ProposeScenePatch` (`ScenePatchValidator`): locked entities, locked ancestors, unauthorized fields, and unknown GUIDs fail atomically (`EX_LOCKED_ENTITY`, `EX_UNAUTHORIZED_FIELD`, `EX_UNKNOWN_ENTITY`).
  - Valid imports create a standard `candidates/cand_<id>/` (`verificationStatus: "PENDING"`) requiring `verify` + `accept`. Trusted owner CLI flag `--as-human --expected-version <v> --request-key <k>` routes through `ExperimentWorkspace.ApplyHumanEdit` (never exposed on MCP).

- **R5 — Additive CLI & Opt-In MCP Surface:**
  - `Atlantis.Experiment.Cli`:
    - `export-web (--workspace <dir> [--version <v> | --candidate <cid>] | --project <dir>) --out <dir> [--compare-base <v>] [--three-module-base <url>] [--json]`
    - `import-web-intent --workspace <dir> --intent <file> [--as-human --expected-version <v> --request-key <k>] [--json]`
  - `Atlantis.Mcp --experiment-workspace <dir>` (extends closed surface 7 → 9 tools; unchanged when flag omitted):
    - `experiment.export_web`: exports active version or named candidate into an explicit output directory, refusing paths inside workspace protected internals (`versions/`, `candidates/`, `ledger.jsonl`, `workspace_manifest.json`, `active_version.json`, `workspace.lock`).
    - `experiment.import_web_intent`: validates and proposes a candidate from an inline `atlantis.web_intent/1` payload (propose-only; never `--as-human`, never auto-accept).

- **R6 — Fast CI Verification Profile (`--fast-ci`) & Tier 1 Sub-5s Gate:**
  - Preserves `benchmarks/p0c_tidefront/tasks/official_30_rounds.json` + `.sha256` byte-identical for formal `N = 3` Go/No-Go benchmarks.
  - Adds `benchmarks/p0c_tidefront/tasks/ci_smoke_6_rounds.json` (6 stratified rounds covering `2× wave_retune` incl. mid-round `H01` stale-base rebase, `1× cross_domain` + before-round `H02` human edit, `2× adversarial_trap`, and `1× selective_rollback` preserving human edits) and `--fast-ci` (default fast CI mode vs. `--full-30`) on `benchmarks/p0c_tidefront/harness/self_test.py`, reducing deterministic `P0C-04` dry-run volume from 120 mock rounds to **18 mock rounds** (`< 15s`).
  - Adds `tests/csharp/Atlantis.WebExport.Tests/` registered as Tier 1 CTest `csharp: webexport` (`LABELS csharp`, GPU-free, Node-free, `< 5s`), automatically covered by Linux CI `tools/ci/linux/run_tier1.sh`.

- **R7 — Scope & Governance Isolation:**
  - Zero edits to C++ `src/`, `shaders/`, `Atlantis.Engine`, `Atlantis.Gameplay`, `atlantis_runtime_capi`, `atlantis.remote/1`, `ValidatedSceneData`, `official_30_rounds.json`, or `NuGet.config`.

### Non-functional

- **Performance:** `export-web` on `Tidefront` completes in `< 100 ms`; `csharp: webexport` Tier 1 suite completes in `< 5 s`; `self_test.py --fast-ci` completes in `< 15 s`.
- **Determinism:** Two exports of the same snapshot produce identical SHA-256 across `scene.gltf`, `scene.bin`, `object_map.json`, `diff_overlay.json`, and `viewer/*` (LF line endings, invariant culture, canonical float formatting).
- **Portability:** Pure `.NET 10` (`win-x64` + `linux-x64` headless CI clean); zero Windows-only APIs or native libraries in `Atlantis.WebExport.Authoring`.

## Proposed Design

```mermaid
flowchart LR
    WS["ExperimentWorkspace (versions/vN or candidates/cand_X)"] --> EXP["Atlantis.WebExport.Authoring (Pure C#, Zero NuGet)"]
    EXP --> BUNDLE["Web Review Bundle: scene.gltf + scene.bin + object_map.json + diff_overlay.json + viewer/"]
    BUNDLE --> BR["Three.js Browser Review Shell (Locked=Red, Writable=Gizmo)"]
    BR -->|"Download JSON"| INT["atlantis.web_intent/1 (baseVersion + digests + edits)"]
    INT --> IMP["WebIntentImporter (CLI / MCP)"]
    IMP -->|"Single Validator"| WS
    WS --> ORC["TidefrontOracle verify -> accept"]
```

## Architectural Impact

**Yes** — recorded in [ADR 0381](../adr/0381-web-exporter-authoring-boundary-intent-import-and-fast-ci-profile.md) (`Proposed`). Introduces one new pure-managed authoring library (`Atlantis.WebExport.Authoring`), three versioned data schemas (`atlantis.web_object_map/1`, `atlantis.web_diff_overlay/1`, `atlantis.web_intent/1`), two additive CLI/MCP verbs on `Atlantis.Experiment.Cli` / `Atlantis.Mcp`, `check_csharp_rules.cmake` exclusion enforcement, and a fast 6-round CI smoke profile for `benchmarks/p0c_tidefront/`. Zero native C++, RHI, Vulkan, `Atlantis.Engine`, or `atlantis.remote/1` changes.

## Alternatives Considered

- **Implement WebExporter in C++ (`src/tools/web_exporter/`):** Rejected — `ExperimentWorkspace`, `ProtectionDocument`, and `ScenePatchValidator` already live in managed C#; duplicating protection/workspace logic in C++ risks divergence and adds unnecessary C++ build/CI surface.
- **Embed a Node/TypeScript bundler or live HTTP edit server:** Rejected — violates zero-Node-in-CMake discipline and introduces a second write path that could bypass `ExperimentWorkspace`'s `workspace.lock` and `TidefrontOracle` gate.
- **Shrink `official_30_rounds.json` directly to speed up CI:** Rejected — invalidates the pre-registered sealed 30-round benchmark; keeping a separate `ci_smoke_6_rounds.json` preserves benchmark integrity while accelerating routine CI.

## Testing & Verification Plan

1. `ctest -R "csharp: rules"` confirms zero NuGet, zero `unsafe`/P/Invoke, and zero `Atlantis.WebExport.Authoring` references in runtime/game projects (`R1, R7`).
2. `ctest -R "csharp: webexport"` runs deterministic unit & integration suite `WE-01`–`WE-08` (`< 5s`, GPU-free):
   - `WE-01`: Byte-for-byte deterministic export of `Tidefront` `v1` (`scene.gltf` + `scene.bin` + `object_map.json` + `viewer/*`) and glTF 2.0 structural schema/accessor bounds verification.
   - `WE-02`: Exact 16-float world-matrix parity (`<= 1e-5`) between glTF hierarchy (`translation`/`rotation`/`scale` quaternion) and Atlantis YXZ TRS across all 16 `Tidefront` nodes (including parented `turret_anchor -> turret_0..3 -> barrels`) plus non-zero Euler stress cases.
   - `WE-03`: Candidate export emits accurate `diff_overlay.json` matching entity TRS and wave deltas.
   - `WE-04`: Valid `atlantis.web_intent/1` round-trips through `import-web-intent` → `ExperimentWorkspace.ProposeScenePatch` → `TidefrontOracle verify` → `accept` (`v2`) cleanly.
   - `WE-05`: Stale intent (`baseVersion`/`baseDigest`/`sceneSha256`/`protectionSha256` drift after `human-edit`) refused atomically with `EX_STALE_BASE_VERSION`.
   - `WE-06`: Hostile browser intents targeting locked turret, ancestor `turret_anchor`, unknown GUID, unknown field, non-finite float, or no-op refused atomically (`EX_LOCKED_ENTITY` / `EX_UNAUTHORIZED_FIELD` / `EX_UNKNOWN_ENTITY` / `EX_INVALID_VECTOR` / `NO_EFFECTIVE_CHANGE`).
   - `WE-07`: `Atlantis.Experiment.Cli` (`export-web` / `import-web-intent` incl. `--as-human`) and `Atlantis.Mcp --experiment-workspace` (9-tool list, `experiment.export_web` protected-path refusal, `experiment.import_web_intent` propose-only enforcement).
   - `WE-08`: `publish-active` after intent import + verify + accept proves `Atlantis.WebExport.Authoring.dll` is absent from relocated output and provenance matches.
3. Optional local Three.js verification: Node script parses exported `scene.gltf` + `scene.bin` + `object_map.json` with pinned `three@0.174.0` `GLTFLoader` and asserts `<= 1e-5` `matrixWorld` parity on every node.
4. `python benchmarks/p0c_tidefront/harness/self_test.py --fast-ci` passes `P0C-01`–`P0C-04` (6-round smoke) in `< 15s`, while `official_30_rounds.json` SHA-256 remains unchanged (`R6`).
5. `ctest -R "csharp: (experiment-workspace|tidefront-oracle-headless)|mcp"` remains 100% green and `atlantis_runtime --gate --applies` reports `N/A` (`R7`).

## Risks & Open Questions

- **Mesh format evolution:** P1-A targets `atlantis_static_mesh_source_version: 3` and `atlantis_scene_source_version: 7` (the active text authoring formats); future skinned meshes or PBR texture exports remain additive extensions.
- **Offline browser `three` module resolution:** `viewer/index.html` defaults to relative `./vendor/three/` and supports `--three-module-base <path-or-url>` so offline teams can point to a local `three@0.174.0` copy without bundling third-party JS into C# binaries or fetching from the network in CI.

## Out of Scope / Future Work

- **P1-B:** Avalonia `Atlantis.Editor` candidate review panel, protection overlays, and one-click Accept/Rollback.
- **P1-C:** Cross-game workflow generalization (`Atlantis.Rules.Core` once 2 games share semantics) and M5-identified rebase-diff / pulse-detail diagnostics.
- Texture/material PBR glTF extensions (`KHR_materials_*`) and skinned skeletal animation glTF export.
