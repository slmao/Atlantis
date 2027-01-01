# ADR 0402: Prototype Bridge Host Execution, Rolling Per-Tick Parity & Contract Hardening

- **Status:** Accepted
- **Date:** 2027-01-01
- **Deciders:** slmao
- **Acceptance:** Accepted by slmao alongside Spec 0372 and Plan 0372
- **Related Spec:** [Spec 0372](../specs/0372-prototype-bridge-hardening-runtime-execution-and-parity-soundness.md)
- **Amends:** [ADR 0399](0399-threejs-prototype-contract-native-bridge-and-parity-trace-gate.md) (D2, D3), [ADR 0400](0400-declarative-behavior-ir-shared-runtime-and-zero-translation-bridge.md) (D1, D3)

## Context

An independent adversarial audit (`Atlantis_PrototypeBridge_Review_86bce1dc.md`) of Path A (`ADR 0399`) and Path B (`ADR 0400`) uncovered concrete soundness gaps: (1) Path B generated `IGameModule` did not execute `BehaviorIrEngine`, and generated projects lacked a runnable `Exe` `Launcher` (`atlantis_project run` / `dotnet run` failed on `OutputType=Library`), (2) `verify-parity --prototype` accepted partial policy subsets, stale golden traces, and inter-checkpoint dynamic divergences, (3) offline world-position loaders ignored parent rotation/scale and glTF `matrix`, and (4) `Int64` vs. JS `Number` overflow, multi-primitive glTF dropping, and `--gltf-importer` semantics were under-specified.

## Decision

### D1 — Real `IGameModule` Execution & Zero-Authoring Standalone `Exe` Launcher (amends ADR 0399 D2 & ADR 0400 D3)
- `PrototypeProjectScaffolder` emits a runnable `src/Launcher/<Name>.Launcher.csproj` (`OutputType=Exe`, `AssemblyName=<Name>`, referencing `<Name>.GameLogic` only — zero `*.Authoring` or `Atlantis.PrototypeBridge` refs) alongside `src/GameLogic/<Name>.GameLogic.csproj`, and binds `atlantis.project.json` `gameplay.launcherProject` to it.
- Path B `<Name>Module : IGameModule` owns and steps `BehaviorIrEngine` on `OnStart`/`OnFixedTick`/`OnShutdown` so host execution and offline parity runs share one authoritative fixed-step path.

### D2 — Manifest-Exact Policy Coverage, Live Provenance & Rolling Per-Tick Parity (amends ADR 0399 D3 & ADR 0400 D3)
- `verify-parity --prototype` treats `manifest.Policies` as the immutable required policy set (`ComparisonScope = "prototype_manifest"`) and verifies golden and candidate provenance hashes (`scheduleSha256`, `protectionSha256`, LF+BOM-normalized source `.gltf` `sceneSha256`, and Path B `behaviorIrSha256`) against the live prototype files on disk.
- `BehaviorIrEngine` and `BehaviorIrRuntime` maintain a per-tick SHA-256 `rollingDigest` over all dynamic variables, action cooldowns, policy cursor, and active actors, folded into every checkpoint `stateDigest` (and exposed as optional `rollingDigest` on `atlantis.parity_trace/1` checkpoints).

### D3 — Shared Transform, Safe-Integer & Fail-Closed Asset Boundaries (amends ADR 0399 D2 & ADR 0400 D1)
- Both C# and TS compute full 4×4 affine parent hierarchies (`matrix` and TRS), quantize final world translations through IEEE-754 single precision (`float` / `Math.fround`) before `Round4`, and use double-precision gimbal-lock-safe YXZ Euler decomposition.
- `atlantis.behavior_ir/1` restricts all integers to the JS safe-integer domain `[-(2^53 - 1), +(2^53 - 1)]` with wide intermediate clamping (`Int128` / `BigInt`) and fail-closed overflow refusal.
- `PrototypeSceneIngestor` fails closed on multi-primitive glTF meshes (`PB_UNSUPPORTED_MULTI_PRIMITIVE`) and treats `--gltf-importer` explicitly as an opt-in core-glTF verification pass with full external buffer URI staging and deadline-enforced async stream draining.
- `triggerZones` in `atlantis.behavior_ir/1` is explicitly scoped to `Atlantis.Engine.TriggerBox` component persistence in v1; trigger-driven gameplay settlement is deferred to `atlantis.behavior_ir/2`.

## Consequences

### Positive
- Migrated projects are immediately executable via `dotnet run` / `atlantis_project run` with Path B gameplay genuinely driven by `IGameModule`.
- `verify-parity --prototype` cannot pass on missing policies, stale inputs, or inter-checkpoint actor/cooldown drift.
- Rotated/scaled hierarchies, glTF `matrix` nodes, ±90° rotations, CRLF/BOM checkouts, and extreme integer boundaries behave identically across Windows, Linux, Node, and .NET 10.

### Negative / Trade-offs
- Adding per-tick SHA-256 rolling hashing adds a small fixed CPU cost per tick (still well below `< 200 ms` for 4×1800 ticks).
- Prototypes using multi-primitive glTF meshes must split primitives or await a future multi-primitive ingestor Spec.
