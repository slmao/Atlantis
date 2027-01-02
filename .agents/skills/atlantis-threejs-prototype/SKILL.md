---
name: atlantis-threejs-prototype
description: >-
  Guides agents through creating a constrained Three.js game prototype using Atlantis's
  starter template and atlantis.behavior_ir/2 contract, then importing, parity-verifying,
  auto-optimizing (O1-O5), and publishing it as a native Atlantis Windows or Android APK build.
  Use when the user asks to prototype a 3D game in Three.js and migrate or package it onto
  Atlantis native runtime.
---

# Atlantis Three.js Prototype-to-Native Skill

Follow [AGENTS.md](../../../AGENTS.md) for any repository edits. Treat the template SDK and
reference sample as the single source of truth for schema fields rather than guessing types:

- Starter template: [templates/threejs_prototype/](../../../templates/threejs_prototype/) (`define_prototype.ts`, `behavior_ir_v2.ts`, `prototype.ts`, [AI_PROMPT_TEMPLATE.md](../../../templates/threejs_prototype/AI_PROMPT_TEMPLATE.md))
- Full 1K-unit reference: [examples/threejs_prototypes/HarborRush/](../../../examples/threejs_prototypes/HarborRush/)
- Native SDK & APK publishing: [docs/sdk-quickstart.md](../../../docs/sdk-quickstart.md)

## 1. Pre-Coding Boundary Triage (Before Writing Code)

Inspect the requested gameplay and choose the path up front:

| Path | Fits When | Action |
|---|---|---|
| **Path B (Zero-Edit Native, Preferred)** | Fixed-step rules, `actorTypes` pooled units, `goalX` or rotated-OBB `enterZone` triggers, deterministic `xorshift64star` PRNG, KBM/touch `inputStreams`, HUD counters, standard glTF 2.0 `MeshStandardMaterial` PBR hierarchy. | Author inside `atlantis.behavior_ir/2`; **never** hand-edit generated C# or `.scene.txt`. |
| **Path A (Hybrid)** | Requires mechanics outside IR v2 (complex 3D physics chains, navmesh AI, custom UI state machines, networking). | Tell the user **before coding** what exceeds IR v2; either scope the prototype into IR v2 or confirm Path A (auto-import scene/assets + custom C# gameplay). |

**Always forbidden in exported prototypes:** arbitrary JS functions inside IR rules, `ShaderMaterial`/`RawShaderMaterial`, `SkinnedMesh` in prototype export, `Math.random()` / wall-clock timing inside rules, singular/zero-scale `triggerZones`, or `node:*` imports in browser entry paths.

## 2. Author & Export the Three.js Prototype

1. Copy [templates/threejs_prototype/](../../../templates/threejs_prototype/) to a fresh working directory.
2. Read `src/sdk/define_prototype.ts`, `src/sdk/behavior_ir_v2.ts`, and `src/prototype.ts` (plus `HarborRush` if building multi-lane/touch/1K workloads) to match exact field names.
3. Implement the prototype in `src/prototype.ts` using:
   - `definePrototype({ name, tickRateHz, totalTicks, activeCameraNode, entrySceneGuid })`
   - `.bind(nodeName, object3D, { entityGuid, role })` (`"protected" | "writable" | "marker" | "camera" | "light"`)
   - `.useRules({ schedule, protection, behavior, presentation?, input? })`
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

# 2. Build generated Launcher and capture deterministic traces
dotnet build dist/native_n0/src/Launcher/<Name>.Launcher.csproj -c Release
dotnet dist/native_n0/src/Launcher/bin/Release/net10.0/<Name>.dll --headless-run --policy all --trace-out dist/cand_n0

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
| `verify-parity` divergence | Non-deterministic browser rule or stale bundle | Re-run `export-bundle` after edits; confirm zero `Math.random()` / wall-clock usage and unmodified generated C#. |
