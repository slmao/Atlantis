# ADR 0403: Shared Runtime Data Packaging, Multi-Primitive Ingest & Parity Trace v2

- **Status:** Accepted
- **Date:** 2027-01-01
- **Deciders:** slmao
- **Acceptance:** Accepted by slmao alongside Spec 0373 and Plan 0373
- **Related Spec:** [Spec 0373](../specs/0373-prototype-bridge-live-host-delivery-and-parity-v2.md)
- **Amends:** [ADR 0402](0402-prototype-bridge-host-execution-rolling-parity-and-contract-hardening.md) (D2, D3)
- **Extends:** [ADR 0276](0276-android-managed-csharp-host-touch-lifecycle-and-apk-packaging.md)

## Context

After [ADR 0402](0402-prototype-bridge-host-execution-rolling-parity-and-contract-hardening.md), four cross-cutting contracts remained unfinished for real cross-platform game delivery and BR-P1 (`HarborRush`):
1. `atlantis_project publish --target android` compiles `GameLogic.csproj` inside an ephemeral Android host (ignoring `Launcher.csproj` `<Content>` items), dropping `behavior_ir.json` and schedule/scene runtime files from APKs; meanwhile `AtlantisGameActivity.ExtractPackagedAssets` skips non-JSON/TXT files when byte lengths match, causing stale binaries across upgrades.
2. `PulseCorridor` lacked relocated live `GameHost` frame/input/trace execution out of a portable publish folder.
3. Path A `--overwrite` replaced user-ported `src/GameLogic/*.cs`, and multi-primitive glTF meshes failed closed instead of preserving sub-primitives.
4. `atlantis.parity_trace/1` `rollingDigest` could not separate independent per-tick divergence counts from chain propagation or bind traces to `import_record.json` and `executionSource`.

## Decision

### D1 — Shared `runtimeData` Manifest & Content-Stamped Android Extraction (extends ADR 0276)
- `atlantis.project.json` (`schemaVersion: 1`) gains an optional `runtimeData: string[]` of safe forward-slash relative file/directory paths validated by `project_model`.
- Both `--target windows` and `--target android` in `project_cli` stage declared `runtimeData` to the package root (enforcing `findForbiddenPublishedAuthoringBinary`) and record `runtimeDataFiles` + SHA-256 `contentSha256` in `package_manifest.json`.
- `AtlantisGameActivity.ExtractPackagedAssets` validates `<FilesDir>/.atlantis_package_stamp` against the APK `package_manifest.json` content digest, cleaning managed subdirectories and re-extracting unconditionally on mismatch while keeping repeat launches `O(1)`.

### D2 — Live `GameHost` Interactive & Deterministic Bridge Execution
- Path B generated `<Name>Module` binds real `IGameContext.Actions` (`CreateDefaultInputActions()`), drives safe visual/HUD feedback via `World`/`Hud`, supports `--headless`, `--capture-frame`, and `--exit-on-complete` via `GameHost`, and writes live-host parity traces directly from `OnFixedTick`/`OnShutdown` inside relocated Windows packages and Android APKs.

### D3 — Path A Custom-Code Preservation & Lossless Multi-Primitive Splitting (amends ADR 0402 D3)
- Path A separates generated code into `src/GameLogic/Generated/` and preserves user-owned `src/GameLogic/*.cs` across `--overwrite` by default (opt-out via `--reset-custom-code`).
- `PrototypeSceneIngestor` splits multi-primitive glTF meshes (`k > 1`) into deterministic static mesh assets (`mesh/{m}/{p}`) and identity-transform child nodes (`node/{i}/{name}/prim/{p}`), keeping primitive `0` on the owning node's bound `EntityGuid` and failing closed (`PB_INVALID_GLTF_PRIMITIVE`) on malformed primitives.

### D4 — Backward-Compatible `atlantis.parity_trace/2` (amends ADR 0402 D2)
- `atlantis.parity_trace/2` extends v1 additively with `executionSource`, optional `importRecordSha256`, and independent per-tick 16-hex SHA-256 `tickDigests` alongside checkpoint `rollingDigest`.
- `ParityGateVerifier` remains v1-compatible by default, computes exact independent divergent-tick counts from `tickDigests` when present, and enforces v2 provenance (`--strict`, `--import-record`, `--require-source`) when requested.

## Consequences

### Positive
- One declarative `runtimeData` contract serves Windows portable packages and Android APKs without duplicating asset logic or touching C ABI / shaders.
- Android `adb install -r` upgrades cannot silently serve stale same-length cooked/runtime assets.
- Relocated Windows packages prove real end-to-end `GameHost` Vulkan rendering + live parity, multi-material glTF prototypes import cleanly, and Path A users can safely re-import scenes/rules without losing C# simulation edits.

### Negative / Trade-offs
- Adds small additive fields to `atlantis.project.json`, `package_manifest.json`, and `atlantis.parity_trace/2` (~36 KB per 1800-tick trace).
- Multi-primitive glTF nodes increase scene node count by `k - 1` identity children per multi-primitive mesh instance.

## Alternatives Considered

- **Implicit `gameplay/**` copy in `project_cli`:** Rejected — violates explicit manifest ownership and risks bundling authoring/parity scratch artifacts into shipping APKs.
- **Single-mesh vertex merging for multi-primitive glTF:** Rejected — destroys per-primitive material assignments and complicates deterministic mesh identity.
- **Replacing v1 trace schema incompatibly:** Rejected — keeping v1 readable preserves backward compatibility for existing Path A fixtures and tools.
