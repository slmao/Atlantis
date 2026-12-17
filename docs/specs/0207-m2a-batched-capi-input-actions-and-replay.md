# Spec 0207: Batched World C ABI v1.1, Render-Rate `OnUpdate`, Input Action Mapping, Frame Timing Attribution, and Deterministic Input Replay (M2A-1)

- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-18
- **Related Plan(s):** [Plan 0207](../plans/0207-m2a-batched-capi-input-actions-and-replay.md)
- **Approval:** pending
- **Related ADR(s):** [ADR 0243](../adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md) (Accepted), [ADR 0246](../adr/0246-runtime-capi-and-managed-engine-host-boundary.md) (Accepted), [ADR 0248](../adr/0248-batched-capi-replay-contract-and-dotnet11-mobile-amendment.md) (Proposed)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Deliver the first M2A slice (**M2A-1**) on top of completed Milestone M1 (Specs 0203 / 0205 / 0206): additive batched transform reads/writes in `atlantis_runtime_capi` v1.1, a render-rate `OnUpdate` hook with interpolation alpha on `IGameModule`, declarative `InputActionMap` action/axis bindings, deterministic input recording and replay (`atlantis.input_replay/1`) wired through `GameHost`, `Launcher`, and `atlantis_project`, three-way frame timing attribution (`managed` / `boundary` / `native`), and a targeted `.NET 11` mobile runtime correction in [ADR 0248](../adr/0248-batched-capi-replay-contract-and-dotnet11-mobile-amendment.md) and [docs/project-blueprint.md](../project-blueprint.md).

## Motivation / Problem Statement

1. **Per-Entity P/Invoke Bottleneck Ahead of M2A/M3:** In [Spec 0205](0205-managed-csharp-runtime-host.md), `GetTransform` and `SetTransform` cross the C ABI once per entity (each issuing a 7-command `RuntimeConnection` transaction). That works for M1's single starter cube, but updating dozens or hundreds of crystals, moving platforms, or enemies in `Ruins Adventure` and M4 games requires batched C ABI crossings (`O(systems)` instead of `O(entities)`) without prematurely exposing raw native ECS Chunk pointers.
2. **Missing Render-Rate Interpolation Hook:** `IGameModule` currently exposes only `OnStart`, `OnFixedTick`, and `OnShutdown`. Separating deterministic `OnFixedTick(fixedDt)` from render-rate `OnUpdate(dt)` (with `InterpolationAlpha`) is required so camera smoothing, visual interpolation, and UI stay smooth across refresh rates while simulation stays strictly deterministic at 60 Hz.
3. **Hardcoded Keys and No Deterministic Input Replay:** `templates/blank_csharp/src/GameLogic/GameModule.cs` checks raw `KeyCode.W/A/S/D` directly, and M2A's exit gate (*"reproduce the run from a recorded input file"*) plus Phase 02 AI playtesting require semantic input actions and a versioned, deterministic input recording/replay pipeline usable both headless (zero GPU) and in live Vulkan sessions.
4. **No Three-Way C# vs Boundary vs Native Timing Attribution:** Measuring whether a frame bottleneck sits in managed C# logic, C ABI boundary crossings, or native Vulkan/simulation work requires explicit low-overhead timing attribution before M2A/M3 optimization work.
5. **`.NET 11` Mobile Runtime Direction Update:** [ADR 0243](../adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md) referenced `.NET for iOS` Mono AOT + Interpreter (`UseInterpreter=true`). Microsoft's `.NET 11` mobile roadmap transitions mobile workloads toward **CoreCLR (ReadyToRun + CoreCLR Interpreter)** where Mono's `MtouchInterpreter`/`UseInterpreter` flags do not apply; recording this correction and the three-way iOS capability/compliance distinction now keeps the blueprint accurate without silently mutating accepted ADR 0243.

## Goals

- Bump `atlantis_runtime_capi` to additive minor version **`1.1.0`** with batched `atlantis_rt_get_entity_transforms()` and `atlantis_rt_set_entity_transforms()`, exposed in `Atlantis.Engine` as zero-allocation `Span`-based `IWorldView.GetTransforms` / `SetTransforms`.
- Add backward-compatible default-interface `OnUpdate(IGameContext, float)` on `IGameModule` and `float InterpolationAlpha` on `IGameContext`.
- Add BCL-only declarative `InputActionMap` + `IInputActions` (`context.Actions`) supporting digital actions and 1D/2D composite axes, with optional JSON loading (`input_actions.json` v1).
- Add deterministic input recording and playback (`atlantis.input_replay/1`, `.atlantis-replay.jsonl`), a pure-managed headless replay harness (`ReplayRunner`) for zero-GPU determinism tests, and `--record-replay` / `--replay` plumbing in `GameHostOptions`, `templates/blank_csharp/src/Launcher/Program.cs`, and `atlantis_project run|test`.
- Add zero-allocation three-way frame timing attribution (`managed`, `boundary`, `native` + crossing counts) with optional `atlantis.game_timing/1` JSON output (`--timing-json`).
- Record the `.NET 11` CoreCLR mobile runtime amendment and three-way iOS verification/compliance framing in [ADR 0248](../adr/0248-batched-capi-replay-contract-and-dotnet11-mobile-amendment.md) and update [docs/project-blueprint.md](../project-blueprint.md) (including M1 completion and M2A split).

## Non-Goals

- Does **not** add raw native ECS Chunk `Span<T>` borrowing or a multi-threaded C# Job System (explicitly deferred to P1 only if profiling proves batched P/Invoke copy overhead dominates).
- Does **not** add a custom register-based Gameplay Kernel VM or IL interpreter (deferred to P2 only if real device profiling proves official runtimes miss frame budgets).
- Does **not** add physics, collision, character controllers, triggers, or custom C# `[Component]` Source Generators (next M2A slice: Spec 0208).
- Does **not** add iOS build/packaging targets or modify `Atlantis::RuntimeHost`, `atlantis_runtime.exe`, `RHI`, `VulkanBackend`, `Renderer`, `RenderGraph`, `World`, `Connection`, `Remote`, `Cli`, `Authoring`, `Atlantis.Gameplay`, or `Atlantis.Editor`.
- Does **not** add any NuGet dependency (`PackageReference` stays forbidden everywhere).

## Requirements

### Functional

- **R1 — Additive Batched World C ABI v1.1 (`src/runtime/capi/`, `src/csharp/Atlantis.Engine/`):**
  - Bump `ATLANTIS_CAPI_VERSION_MINOR` from `0u` to `1u` (`1.1.0`), preserving 100% compatibility with `1.0.0` callers.
  - Add pure-C11 exports to `atlantis_runtime_capi.h`:
    - `int32_t atlantis_rt_get_entity_transforms(const AtlantisRuntime* rt, const AtlantisGuid* guids, AtlantisTransform* out_transforms, uint32_t count);`
    - `int32_t atlantis_rt_set_entity_transforms(AtlantisRuntime* rt, const AtlantisGuid* guids, const AtlantisTransform* transforms, uint32_t count);`
  - Semantics:
    - `count == 0` succeeds as a validated no-op (`ATLANTIS_RESULT_OK`).
    - When `count > 0`, null pointers, mismatched `struct_size`, nil GUIDs, or non-finite floats return `ATLANTIS_RESULT_INVALID_ARGUMENT` without queuing any mutation.
    - Any unknown entity GUID returns `ATLANTIS_RESULT_NOT_FOUND` atomically (for `set`, zero commands are submitted if any entity is missing).
    - `atlantis_rt_set_entity_transforms` computes all `count` ADR-0050 column-major TRS matrices and submits **one single atomic `RuntimeConnection::submitTransaction`** (`7 * count` commands).
  - Expose in `Atlantis.Engine`:
    - `IWorldView.GetTransforms(ReadOnlySpan<EntityGuid> entities, Span<TransformData> destination)`
    - `IWorldView.SetTransforms(ReadOnlySpan<EntityGuid> entities, ReadOnlySpan<TransformData> transforms)`
    - Quarantined `[LibraryImport]` declarations in `src/csharp/Atlantis.Engine/Native/` using `fixed` pointers only inside `Native/` and reusable scratch buffers so steady-state calls allocate **0 bytes**.
- **R2 — Render-Rate `OnUpdate` & `InterpolationAlpha` (`Atlantis.Engine`):**
  - Add default-interface method `void OnUpdate(IGameContext context, float deltaTime) { }` to `IGameModule` (source-compatible with existing implementations).
  - Add `float InterpolationAlpha { get; }` to `IGameContext` (in `[0, 1)`, equal to `loop.Accumulator / loop.FixedDeltaTime`; `0` during deterministic playback frames).
  - Execution order per render frame in `GameHost.Run`: `0..MaxFixedStepsPerFrame` `OnFixedTick` steps (each followed by `ApplyWorldCommands`) -> `OnUpdate(context, clampedFrameDt)` -> `ApplyWorldCommands` -> `RunFrame`.
  - Uncaught exceptions in `OnUpdate` follow the exact Spec 0205 R4 contract (exact file:line C# stack trace, guaranteed `OnShutdown` + native Vulkan teardown, exit code `1`).
- **R3 — Declarative Input Action Mapping (`Atlantis.Engine`):**
  - Add pure-managed `InputActionMap` and `IInputActions` exposed as `IGameContext.Actions`:
    - Digital bindings: `BindAction(string name, params KeyCode[] keys)` / `BindPointerAction(string name, PointerButton button)` queried via `IsActionPressed(string)`, `WasActionJustPressed(string)`, `WasActionJustReleased(string)`.
    - Axis bindings: `BindAxis1D(string name, KeyCode negative, KeyCode positive)` (`ReadAxis1D(string)` in `[-1, 1]`) and `BindAxis2D(string name, KeyCode left, KeyCode right, KeyCode down, KeyCode up)` (`ReadAxis2D(string)` returning `Vector2` clamped to unit length when magnitude `> 1`).
    - JSON loader/serializer `InputActionMap.FromJson(string)` / `ToJson()` (`schemaVersion: 1`, BCL `System.Text.Json`, zero NuGet), plus `GameHostOptions.InputActions` / `InputActionsPath`.
    - Upgrade `templates/blank_csharp/src/GameLogic/GameModule.cs` to bind and query `"Move"` and `"Exit"` via `InputActionMap` / `context.Actions` (with WASD + Arrow keys and Escape).
- **R4 — Deterministic Input Recording & Replay (`Atlantis.Engine`, `templates/blank_csharp/`, `atlantis_project`):**
  - Define canonical line-delimited JSON replay format (`atlantis.input_replay/1`):
    - Line 1 (header): `{"schema":"atlantis.input_replay/1","sceneGuid":"<rfc9562>","fixedDeltaTime":<float>,"tickCount":<uint64>}`
    - Subsequent lines (sparse per-tick snapshots — emitted for every tick whose snapshot differs from the prior tick or carries non-zero pressed/released/pointer/wheel deltas): `{"tick":<uint64>,"keysDown":[<u64>,<u64>],"keysPressed":[<u64>,<u64>],"keysReleased":[<u64>,<u64>],"pointer":[x,y,dx,dy],"wheel":[dx,dy],"buttons":<byte>,"focused":<bool>}`.
  - Add pure-managed `InputReplay`, `InputReplayWriter`, `InputReplayReader`, and `ReplayRunner.RunHeadless(IGameModule, IWorldView, InputReplay, InputActionMap?)` (zero GPU, runs `0..tickCount-1` identically to `GameHost` playback).
  - Add `GameHostOptions.RecordReplayPath` and `GameHostOptions.PlaybackReplayPath` (mutually exclusive — passing both returns exit `2`).
  - During `PlaybackReplayPath`:
    - `GameHost.Run` bypasses wall-clock accumulation and executes **exactly 1 recorded fixed tick per render frame** for `0 .. replay.TickCount - 1` (capped by `MaxFrames` if smaller), feeding the exact recorded `InputSnapshot` into `OnFixedTick` and requesting clean close when playback finishes.
    - Guarantees bit-identical final entity transforms and tick counts across repeated runs on the same build.
  - Expose `--record-replay <path>`, `--replay <path>`, and `--timing-json <path>` in `templates/blank_csharp/src/Launcher/Program.cs` and forward `--replay <path>` / `--record-replay <path>` in `atlantis_project run` and `atlantis_project test` (`--replay <path>` replaces `--frames` when supplied in `atlantis_project test`).
- **R5 — Three-Way Frame Timing Attribution (`Atlantis.Engine`):**
  - Add `FrameTimingSummary` (`Frames`, `FixedTicks`, `ManagedTickMs`, `ManagedUpdateMs`, `BoundaryMs`, `BoundaryCrossings`, `NativeFrameMs`, `TotalAllocatedBytes`) collected with zero steady-state hot-loop allocations (`Stopwatch` accumulators + `GC.GetTotalAllocatedBytes(false)` delta across the loop).
  - When `GameHostOptions.TimingReportPath` (`--timing-json <path>`) is set, write compact `atlantis.game_timing/1` JSON atomically at shutdown.
- **R6 — Blueprint & `.NET 11` Mobile Runtime Amendment (`docs/project-blueprint.md`, `ADR 0248`):**
  - Record the `.NET 11` CoreCLR ReadyToRun + CoreCLR Interpreter mobile direction and the three-way iOS distinction (in-bundle IL / unknown external assembly / App Store §2.5.2 & §3.3.1 B + cold-start rollback & save-migration safety) in [ADR 0248](../adr/0248-batched-capi-replay-contract-and-dotnet11-mobile-amendment.md) without silently modifying accepted [ADR 0243](../adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md).
  - Update [docs/project-blueprint.md](../project-blueprint.md) to reflect M1 completion (Specs 0203 / 0205 / 0206), M2A's two-spec breakdown (`0207` + `0208`), the `.NET 11` mobile runtime update, and explicit P1/P2 deferral boundaries for parallel Jobs/Chunk views and custom Kernel VMs.

### Non-functional

- **Zero steady-state allocation in batched world calls & timing accumulation:** Verified by a managed allocation test asserting steady-state `GetTransforms` / `SetTransforms` and `FixedTick` recording stay bounded / zero-allocation after warmup.
- **Zero C++ `.NET` contamination & preserved interop quarantine:** `ctest -R "csharp: rules"` and `GameLogic` IL metadata audit remain 100% green.
- **Zero changes to `src/runtime/src/runtime_application.cpp` or `Atlantis::RuntimeHost`:** No frame-path changes in `atlantis_runtime.exe`.

## Proposed Design

```mermaid
flowchart TD
    G["GameLogic (IGameModule: OnStart / OnFixedTick / OnUpdate / OnShutdown)"] --> Ctx["IGameContext (World Batch + Actions + InterpolationAlpha)"]
    Ctx --> H["GameHost.Run (Three-Way Timing + Record/Playback Replay)"]
    H -->|"Native/ [LibraryImport] v1.1 Batch"| CAPI["atlantis_runtime_capi.dll"]
    CAPI -->|"1 Atomic Transaction per Batch"| RC["RuntimeConnection -> Baked World"]
    H -->|"--replay / --record-replay"| RP["atlantis.input_replay/1 (.jsonl)"]
    H -->|"--timing-json"| TM["atlantis.game_timing/1 (.json)"]
```

## Architectural Impact

**Yes — extends the native C ABI to v1.1, defines the canonical input-replay format, and amends ADR 0243's mobile runtime note.** Recorded in [ADR 0248](../adr/0248-batched-capi-replay-contract-and-dotnet11-mobile-amendment.md):
- Additive C ABI minor bump `1.1.0` for batched entity transform reads/writes (deferring raw Chunk `Span<T>` views and parallel Jobs to P1 and custom VMs to P2).
- Canonical `atlantis.input_replay/1` and `atlantis.game_timing/1` schemas shared across `Atlantis.Engine`, headless unit tests, `Launcher`, and `atlantis_project`.
- Formal `.NET 11` CoreCLR mobile runtime amendment to [ADR 0243](../adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md) D2.2.

## Alternatives Considered

- **Expose raw native ECS Chunk pointers (`Span<Transform>`) immediately in M2A:** Rejected because raw Chunk views require read/write borrow tracking, migration locks, and dirty-column propagation across the C ABI before profiling has shown batched copies to be a bottleneck.
- **Store dense per-tick binary replay blobs instead of sparse JSONL:** Rejected because sparse JSONL (`atlantis.input_replay/1`) is tiny, human-inspectable, git-diffable, and directly readable by Phase 02 AI playtesting agents while staying deterministic bit-for-bit.
- **Edit accepted ADR 0243 in place to mention `.NET 11` CoreCLR:** Rejected per `AGENTS.md` ("ADRs are not silently rewritten"); recorded cleanly as an amending decision in ADR 0248 linked from `docs/project-blueprint.md`.

## Testing & Verification Plan

1. **Native C11 & C ABI v1.1 GPU Tests (`tests/runtime/capi/`):**
   - Pure-C11 header check updated to verify `ATLANTIS_CAPI_VERSION_MINOR == 1u` and batched function prototypes.
   - Multi-entity `atlantis_rt_get_entity_transforms` / `atlantis_rt_set_entity_transforms` round-trip over 5 nodes in `integrated_showcase_demo`, atomic rejection when one GUID in the batch is unknown (asserting zero partial writes!), and `count == 0` no-op check with Vulkan Validation Layers clean.
2. **Managed `Atlantis.Engine.Tests` (`ctest -L csharp`):**
   - `InputActionMap` unit tests (digital actions, 1D/2D axis clamping, JSON round-trip).
   - `InputReplay` + `ReplayRunner` headless determinism test: two independent headless replay runs of `templates/blank_csharp/GameModule` produce bit-identical `TransformData` positions/rotations and tick counts.
   - Live Vulkan batched `GetTransforms` / `SetTransforms`, `OnUpdate` invocation + exception teardown, `--record-replay` -> `--replay` equivalence proof, and `--timing-json` three-way attribution verification (`BoundaryCrossings > 0`, `ManagedTickMs >= 0`, `NativeFrameMs > 0`) with **Vulkan Validation Layers clean**.
   - `csharp: rules` & `GameLogic` zero-P/Invoke IL metadata audit remain 100% green.
3. **CLI & Relocated E2E Proof (`ctest -R project_cli` + relocated SDK):**
   - `atlantis_project` parser tests for `--replay`, `--record-replay`, and `--timing-json`.
   - Relocated SDK proof: `create` -> `atlantis_project test --replay <sample_replay> --json` -> exit `0`, `"ok":true`, Vulkan Validation Layers clean.
4. **Performance Gate:** Check `atlantis_runtime --gate --applies`; run clean Release `--gate --json` if matched (`verdict: pass` required).

## Risks & Open Questions

- **Float Precision in JSON Replay Serialization:** `pointer` and `wheel` floats are serialized with round-trip `"R"` (`G9`) invariant formatting so `double`/`float` values round-trip bit-for-bit across record and playback on the same platform.
- **Replay File Size:** Sparse tick emission ensures 600 ticks (10 seconds at 60 Hz) with steady held input emit only transition ticks (~20 lines, < 4 KB) rather than 600 redundant lines.

## Out of Scope / Future Work

- **Spec 0208 (M2A-2):** Pure-value C# `[Component]` Source Generator with layout verification, physics/collision, character controller, and trigger callbacks for `Ruins Adventure`.
- **P1 / P2 Future Work (Data-Gated):** Controlled native Chunk views, unified parallel Job scheduler, and restricted Gameplay Kernel VM (only if real profiling justifies them).
