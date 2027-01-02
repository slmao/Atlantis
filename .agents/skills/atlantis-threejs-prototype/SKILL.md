---
name: atlantis-threejs-prototype
description: >-
  Guides agents through creating a constrained Three.js game prototype using Atlantis's
  starter template and atlantis.behavior_ir/2 or /3 (gridAction) contract, then importing,
  parity-verifying, auto-optimizing (O1-O5), and publishing it as a native Atlantis Windows
  or Android APK build. Use when the user asks to prototype a 3D game in Three.js and
  migrate or package it onto Atlantis native runtime.
---

# Atlantis Three.js Prototype-to-Native Skill

Follow [AGENTS.md](../../../AGENTS.md) for any repository edits. Treat the template SDK and
reference sample as the single source of truth for schema fields rather than guessing types:

- Starter template: [templates/threejs_prototype/](../../../templates/threejs_prototype/) (`define_prototype.ts`, `behavior_ir_v2.ts`, `grid_action_v3.ts`, `prototype.ts`, [AI_PROMPT_TEMPLATE.md](../../../templates/threejs_prototype/AI_PROMPT_TEMPLATE.md))
- Lane / 1K-unit reference (`v2`): [examples/threejs_prototypes/HarborRush/](../../../examples/threejs_prototypes/HarborRush/)
- Top-down 2D grid-action reference (`v3`): [examples/threejs_prototypes/Tidegate/](../../../examples/threejs_prototypes/Tidegate/)
- Native SDK & APK publishing: [docs/sdk-quickstart.md](../../../docs/sdk-quickstart.md)

## 1. Pre-Coding Boundary Triage (Before Writing Code)

Inspect the requested gameplay and choose the path up front:

| Path | Fits When | Action |
|---|---|---|
| **Path B — `v3` (`mode: "gridAction"`)** | Top-down 4-way grid action / tank wall-breach defense: fixed-point integer tile grid, layered `blocksMove`/`blocksShot` terrain (hard walls, destructible cover, shallow canals), concurrent multi-key held input + virtual `touchStick`, cardinal swept-segment two-phase projectiles, event-driven wave director + dirty-only reverse BFS + enemy tactical AI, explicit `Playing/Paused/Victory/Defeat`, `preset:*` VFX/Audio, declarative HUD & `ruleAssertions`. | Author inside `atlantis.behavior_ir/3` (`grid_action_v3.ts` + `buildGridSceneNodes`); **never** hand-edit generated C# or `.scene.txt`. |
| **Path B — `v2` (Lane / Crowd)** | Fixed-step lane rules, `actorTypes` pooled units, `goalX` or rotated-OBB `enterZone` triggers, deterministic `xorshift64star` PRNG, KBM/touch `inputStreams`, HUD counters, standard glTF 2.0 `MeshStandardMaterial` PBR hierarchy. | Author inside `atlantis.behavior_ir/2`; **never** hand-edit generated C# or `.scene.txt`. |
| **Path A (Hybrid)** | Requires mechanics outside IR v2/v3 (arbitrary 3D physics chains, navmesh AI, free-angle steering, networking). | Tell the user **before coding** what exceeds IR v2/v3; either scope into IR v2/v3 or confirm Path A (auto-import scene/assets + custom C# gameplay). |

**Always forbidden in exported prototypes:** arbitrary JS functions inside IR rules, `ShaderMaterial`/`RawShaderMaterial`, `SkinnedMesh` in prototype export, `Math.random()` / wall-clock timing inside rules, singular/zero-scale `triggerZones`, or `node:*` imports in browser entry paths.

## 2. Author & Export the Three.js Prototype

1. Copy [templates/threejs_prototype/](../../../templates/threejs_prototype/) to a fresh working directory.
2. Read `src/sdk/define_prototype.ts`, `src/sdk/behavior_ir_v2.ts` (for `v2`), or `src/sdk/grid_action_v3.ts` + `Tidegate` (for `v3 gridAction`) and `src/prototype.ts` to match exact field names.
3. Implement the prototype in `src/prototype.ts` using:
   - `definePrototype({ name, tickRateHz, totalTicks, activeCameraNode, entrySceneGuid })`
   - For `v3 gridAction`: synthesize all static/destructible/canal/core/entry meshes from `grid` via `buildGridSceneNodes(...)` (single coordinate source) and bind template meshes under `presentation.actorMeshes`.
   - `.bind(nodeName, object3D, { entityGuid, role })` (`"protected" | "writable" | "marker" | "camera" | "light"`)
   - `.useRules({ schedule, protection, behavior, presentation?, input?, workloads?, inputStreams? })`
4. Run validation and bundle export — **stop and fix all errors before importing**:

```powershell
npm ci
npm run typecheck
npm run validate
npm run export-bundle -- --out dist/bundle
```

Pass gate: every command exits `0` and JSON reports show `"ok": true` with empty `errors` and `unsupportedFeatures`.

## 3. Import, Verify Strict Parity & Auto-Optimize (O1–O5)

Build `Atlantis.Experiment.Cli` once if not already built:

```powershell
dotnet build src/csharp/Atlantis.Experiment.Cli/Atlantis.Experiment.Cli.csproj -c Release
```

Let `$cli = "src/csharp/Atlantis.Experiment.Cli/bin/Release/net10.0/Atlantis.Experiment.Cli.dll"`:

```powershell
# 1. Import bundle into native Atlantis C# project (N0)
dotnet $cli import-prototype --prototype dist/bundle --out dist/native_n0 --overwrite --json

# 2. Build generated Launcher, capture deterministic traces & enforce declarative ruleAssertions (v3)
dotnet build dist/native_n0/src/Launcher/<Name>.Launcher.csproj -c Release
dotnet dist/native_n0/src/Launcher/bin/Release/net10.0/<Name>.dll --headless-run --policy all --trace-out dist/cand_n0 --trace-json dist/playtest.json --fail-on-assertion

# 3. Verify 0-tick strict parity against golden traces
dotnet $cli verify-parity --prototype dist/bundle --candidate-dir dist/cand_n0 --strict --import-record dist/native_n0/gameplay/parity/import_record.json --json

# 4. Run offline auto-optimization (O1-O5) into N1 and verify zero regression
dotnet $cli optimize-apply --project dist/native_n0 --out dist/native_n1 --overwrite --json
dotnet $cli optimize-verify --baseline dist/native_n0 --candidate dist/native_n1 --prototype dist/bundle --json
```

Pass gates: `import-prototype`, `verify-parity`, `optimize-apply`, and `optimize-verify` all exit `0` with `"ok": true` (and `0` tick divergence).

## 4. Publish High-Performance Native Package

Using a staged Atlantis SDK (`$env:ATLANTIS_SDK_ROOT`; see [docs/sdk-quickstart.md](../../../docs/sdk-quickstart.md)):

```powershell
# Windows standalone release
& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_project.exe" publish --project dist/native_n1 --out dist/pkg-win-x64 --config Release

# Android arm64-v8a APK (check prerequisites first)
& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_doctor.exe" --android --json
& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_project.exe" publish --project dist/native_n1 --target android --config Release --out dist/pkg-android-arm64
```

## 5. Error-Code Remediation

| Error Code / Failure | Cause | Fix |
|---|---|---|
| `SDK_FORBIDDEN_SCRIPT` | JS function embedded inside `.useRules(...)` | Replace with declarative `atlantis.behavior_ir/2` fields (`actions`, `emitters`, `triggerZones`, `policies`). |
| `SDK_UNSUPPORTED_SHADER_MATERIAL` | `ShaderMaterial` / `RawShaderMaterial` on exported mesh | Replace with standard `THREE.MeshStandardMaterial`. |
| `SDK_UNSUPPORTED_SKINNED_MESH` | `SkinnedMesh` in prototype export | Use rigid hierarchy nodes or discuss Path A migration. |
| `SDK_MISSING_POSITION` | Geometry lacks `position` attribute | Ensure valid `BufferGeometry` with `position` attribute before binding. |
| `SDK_UNBOUND_NODE` / `SDK_UNBOUND_PROTECTED` / `SDK_UNBOUND_WRITABLE` | Node omitted from scene graph or `.bind(...)` | Attach `Object3D` to scene and bind every GUID referenced by `protection` / `behavior`. |
| `SDK_MISSING_CAMERA` | `activeCameraNode` not found in scene | Ensure a `PerspectiveCamera` with matching `name` is added to the scene. |
| `BIR_SINGULAR_TRANSFORM` | Zero-scale or non-invertible matrix on an active `triggerZone` | Give trigger zone nodes strictly non-zero positive scales and finite `halfExtents > 0`. |
| `BIR_OVERFLOW` | Scaled actor stats or integer variable exceed shared `Int32` / safe-integer bounds | Lower `hpScale`/`speedScale`/`rewardScale` or variable values within `Int32` limits. |
| `BIR_INVALID_RNG` / `BIR_INVALID_BREACH_MODE` / `BIR_MISSING_BREACH_ZONE` | Invalid PRNG config or `enterZone` without a `"breach"` zone | Set `rng: { algorithm: "xorshift64star", seed: <non-zero safe int> }` and declare at least one `triggerKind: "breach"` zone when using `breachMode: "enterZone"`. |
| `BIR_UNKNOWN_HUD_VAR` / `BIR_UNKNOWN_INPUT_ACTION` | HUD counter or input binding points to undeclared key | Declare matching key in `behavior.variables` / `behavior.actions`. |
| `BIR_GRID_BOUNDS` / `BIR_GRID_OVERLAP` / `BIR_GRID_UNEVEN_UNIT` / `BIR_GRID_UNREACHABLE` / `BIR_GRID_REF` | Invalid `v3 gridAction` layout, odd `unitsPerCell`, overlapping cells, bad wave entry ref, or no BFS path from wave entry to core firing set | Keep `unitsPerCell` even (`240`), eliminate tile overlaps across hard/destructible/low/core/spawn/entries, ensure every wave entry reaches a core LOS firing cell via BFS. |
| `BIR_INPUT_INVALID_PHASE` / `BIR_ASSERTION_INVALID` | Invalid multi-key event `phase` or malformed `ruleAssertions` entry | Use `phase: "press" | "hold" | "release" | "pulse"` and valid `when`/`metric`/`op` in `ruleAssertions`. |
| `PB_FEEDBACK_ASSET_NOT_FOUND` | Custom relative path in `eventFeedback` missing from prototype bundle | Use built-in `"preset:*"` tokens (`preset:muzzle`, `preset:debris`, `preset:shot`, `preset:wall_break`, etc.) or stage custom `.avfx`/`.wav` files in the prototype bundle. |
| `verify-parity` divergence | Non-deterministic browser rule or stale bundle | Re-run `export-bundle` after edits; confirm zero `Math.random()` / wall-clock usage and unmodified generated C#. |
