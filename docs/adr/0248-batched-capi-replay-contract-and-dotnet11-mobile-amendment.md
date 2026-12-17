# ADR 0248: Batched C ABI v1.1, Deterministic Input Replay Contract, and `.NET 11` Mobile Runtime Amendment

- **Status:** Proposed
- **Date:** 2026-12-18
- **Deciders:** slmao (Human Review pending)
- **Acceptance:** pending reviewing PR
- **Related Spec:** [Spec 0207](../specs/0207-m2a-batched-capi-input-actions-and-replay.md)
- **Amends (in part):** [ADR 0243](0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md) D2.2 (mobile runtime note only), [ADR 0246](0246-runtime-capi-and-managed-engine-host-boundary.md) D1/D2/D4 (additive v1.1 batch & `OnUpdate` extensions)

Record one directional architecture decision and its rationale. Follow the
[ADR lifecycle](README.md); keep approval discussion and execution evidence in
PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

With Milestone M1 complete (Specs 0203, 0205, 0206), Milestone M2A begins
building playable local C# gameplay for `Ruins Adventure` and future external
games. Four concrete architectural decisions govern the M2A-1 foundation and
align our long-term mobile runtime assumptions with current `.NET` evolution:

1. **Boundary Scaling Before Premature Raw-Pointer Exposure:** Per-entity
   `GetTransform`/`SetTransform` P/Invokes scale linearly with entity count, yet
   exposing raw native ECS Chunk `Span<T>` views requires borrow-lifetime locks,
   dirty-column tracking, and cross-language migration guards before real
   gameplay profiling exists.
2. **Separating Fixed Simulation from Render-Rate Visual Updates:** Games need
   deterministic 60 Hz `OnFixedTick` for physics and replay alongside
   render-rate `OnUpdate(deltaTime)` with `InterpolationAlpha` for smooth camera
   and UI updates.
3. **Deterministic Input Replay & Three-Way Timing Attribution:** Reproducing
   gameplay bugs (M2A exit gate) and enabling Phase 02 AI automated playtesting
   require a canonical, versioned input-replay format and a clean attribution
   split between managed C# time, C ABI boundary time, and native frame time.
4. **`.NET 11` Mobile Runtime Direction (Amending ADR 0243 D2.2 Note):**
   [ADR 0243](0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md)
   D2.2 noted future iOS C# hot-update viability under `.NET for iOS` Mono AOT +
   Interpreter (`UseInterpreter=true`). Microsoft's `.NET 11` mobile roadmap
   transitions mobile workloads toward **CoreCLR (ReadyToRun + CoreCLR
   Interpreter)**, where Mono-specific `MtouchInterpreter` / `UseInterpreter`
   properties do not configure CoreCLR. Future iOS design also requires
   explicitly separating three distinct concerns — in-bundle interpreted IL,
   loading build-time-unknown external assemblies, and Apple App Store
   distribution compliance (§3.3.1 B / §2.5.2) — rather than conflating them.

## Decision

### D1 — Additive Batched World C ABI v1.1 First; Defer Raw Chunk Views & Parallel Jobs to P1

- Bump `atlantis_runtime_capi` to `1.1.0` (`ATLANTIS_CAPI_VERSION_MINOR = 1u`)
  adding `atlantis_rt_get_entity_transforms()` and
  `atlantis_rt_set_entity_transforms()`, routed through one atomic
  `RuntimeConnection::submitTransaction()` per write batch and bound via
  zero-allocation `Span` wrappers quarantined inside
  `src/csharp/Atlantis.Engine/Native/`.
- Defer raw native Chunk `Span<T>` borrowing and multi-threaded C# Job
  scheduling to P1 (opened only if real workload profiling shows batched copy
  overhead dominates the CPU critical path), and defer any custom
  register-based Gameplay Kernel VM to P2 (opened only if official `.NET`
  runtimes miss device frame budgets on hotspots that fixed C++ algorithms plus
  data parameters cannot cover).

### D2 — Render-Rate `OnUpdate` + `InterpolationAlpha` and Declarative `InputActionMap`

- Extend `IGameModule` with a backward-compatible default method
  `OnUpdate(IGameContext, float)` invoked once per render frame after fixed
  ticks and before `RunFrame()`, and expose `InterpolationAlpha` and
  `IInputActions Actions` (`InputActionMap`, `schemaVersion: 1`) on
  `IGameContext`.

### D3 — Canonical Sparse Replay (`atlantis.input_replay/1`) and Three-Way Timing (`atlantis.game_timing/1`)

- Adopt line-delimited sparse JSONL (`atlantis.input_replay/1`) as the canonical
  input recording and replay format shared by `GameHost`, headless
  `ReplayRunner`, `Launcher`, and `atlantis_project`. Playback executes
  deterministically (1 recorded tick per render frame for `0..tickCount-1`)
  bypassing wall-clock jitter.
- Adopt three-way timing attribution (`atlantis.game_timing/1`: `managed`,
  `boundary` + crossing count, and `native`) collected with zero per-tick
  allocations so CPU bottlenecks are accurately localized before optimization.

### D4 — `.NET 11` Mobile Runtime & iOS Cold-Start Safety Amendment (Amends ADR 0243 D2.2 Note)

- Retain the **three-assembly split** (`Launcher` / AOT-safe `Atlantis.Engine` /
  pure-managed `GameLogic`) from [ADR 0243](0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md)
  unchanged — it remains runtime-agnostic across CoreCLR, Mono, and Native AOT.
- Amend ADR 0243 D2.2's future mobile-runtime characterization:
  - **iOS primary future evaluation target:** `.NET 11` **CoreCLR** (Release
    ReadyToRun + CoreCLR Interpreter), with `.NET 10` Mono AOT + Interpreter as
    a baseline comparison group; Mono-only MSBuild flags (`UseInterpreter`,
    `MtouchInterpreter`) are not assumed to apply to CoreCLR.
  - **Three distinct iOS capabilities must be validated separately when an iOS
    spec opens:** (1) in-bundle interpreted IL, (2) loading build-time-unknown
    external assemblies on ARM64 Release hardware (never inferred from (1)), and
    (3) formal distribution compliance under Apple Developer Program License
    Agreement §3.3.1 B and App Review Guidelines §2.5.2 (App Store builds ship
    code in-bundle by default; remote updates remain content/parameter updates
    unless permitted by the applicable distribution channel).
  - **Cold-start version selection & save safety:** Any future dynamic logic
    loader chooses one module version strictly before World creation (no
    in-process hot-unload), retains the built-in version for automatic rollback
    if the first logical step fails, and commits migrated save files only after
    verified read/write compatibility.
- Phase 01 platform priority remains unchanged: **Windows** primary, **Android**
  secondary mobile, **iOS** future (not started), **Linux** excluded until
  Phase 02 review.

## Consequences

### Positive

- **Scales cleanly to M2A/M3 scenes:** Updating hundreds of gameplay entities
  crosses the C ABI once per batch instead of once per entity, with zero
  steady-state managed allocation and atomic rollback on invalid GUIDs.
- **Deterministic bug reproduction & AI playtesting ready:** Both headless
  (`ReplayRunner`) and live Vulkan sessions consume the same
  `atlantis.input_replay/1` files.
- **Accurate future iOS engineering posture:** Avoids locking future mobile work
  to deprecated Mono flags or conflating runtime interpretation with App Store
  policy compliance.

### Negative / Trade-offs

- **One copy per batch crossing:** Batched `Span` reads/writes copy struct
  arrays across the C ABI; acceptable for M2A/M3 entity counts and revisited in
  P1 only if measured as a real bottleneck.
- **Sparse replay assumes fixed-tick input sampling:** Per-frame high-frequency
  raw mouse movement within a single fixed tick is aggregated into that tick's
  `pointer` delta.

## Alternatives Considered

- **Skip batching and expose native Chunk `Span<T>` immediately:** Rejected as
  premature complexity before M2A gameplay workloads and profiling exist.
- **Keep `IGameModule` fixed-tick-only without `OnUpdate`:** Rejected because
  visual interpolation and HUD smoothness degrade on high-refresh displays.
- **Silently edit ADR 0243 for `.NET 11` CoreCLR:** Rejected per `AGENTS.md` ADR
  immutability rules; recorded transparently here as an amending decision.
