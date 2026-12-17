# ADR 0246: Runtime C ABI (`atlantis_runtime_capi`), `Atlantis.Engine` Interop Quarantine, and Fixed-Step Host Lifecycle

- **Status:** Proposed
- **Date:** 2026-12-17
- **Deciders:** slmao (Human Review pending)
- **Acceptance:** pending reviewing PR
- **Related Spec:** [Spec 0205](../specs/0205-managed-csharp-runtime-host.md)

Record one directional architecture decision and its rationale. Follow the
[ADR lifecycle](README.md); keep approval discussion and execution evidence in
PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

[ADR 0243](0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md)
selected Option A (managed `.NET` host calling a thin, versioned native C ABI
shared library `atlantis_runtime_capi`) with a three-assembly split (`Launcher` /
AOT-safe `Atlantis.Engine` / pure-managed `GameLogic`). Turning that direction
into concrete build targets and enforceable rules requires settling four
architectural boundaries:

1. **Where `atlantis_runtime_capi` lives without violating [ADR-0047](0047-runtime-host-executable-library-structure-and-test-boundary.md):**
   `Atlantis::RuntimeHost` is a private composition library inside `src/runtime/`
   that no other top-level module may link.
2. **How local C# gameplay mutates rendered entity poses without violating [ADR-0102](0102-authoring-runtime-world-separation-and-scene-bake.md) D4 or [ADR-0033](0033-runtime-authority-and-client-boundary.md):**
   In the baked Runtime World, `WorldMatrix` is render-authoritative (raw
   `Transform` writes do not move rendered meshes), and every client mutation
   must traverse the validated `RuntimeConnection` boundary rather than touching
   ECS storage directly.
3. **How `Atlantis.Engine` coexists with [ADR-0113](0113-dotnet-toolchain-and-build-integration.md)'s zero-native-interop rule:**
   `tests/csharp/check_csharp_rules.cmake` currently forbids `[LibraryImport]` /
   `NativeLibrary` / `unsafe` across all of `src/csharp/`, which was written
   when `Atlantis.Gameplay` (the pure-managed `atlantis.remote/1` client) was
   the only assembly under `src/csharp/`.
4. **How `FixedTick` ordering, input edges, and managed exceptions behave across the C ABI boundary:**
   Managed exceptions must never unwind through native frames, input edge events
   (`WasKeyPressed`) must not double-fire during multi-step catch-up frames, and
   Vulkan resources must tear down cleanly even when gameplay code throws.

## Decision

### D1 — `atlantis_runtime_capi` Is a Runtime-Owned Peer Entry Point (`src/runtime/capi/`)

- Place `atlantis_runtime_capi` inside `src/runtime/capi/` as a peer entry point
  to `atlantis_runtime.exe` (both inside Atlantis Runtime), linking
  `PRIVATE Atlantis::RuntimeHost` and `Atlantis::RemoteServer` only — zero
  Editor, Authoring, Cli, or `.NET` dependencies. `Atlantis::RuntimeHost`
  remains strictly private to `src/runtime/`, preserving [ADR-0047](0047-runtime-host-executable-library-structure-and-test-boundary.md).
- Expose a strict C11 header
  (`atlantis/runtime_capi/atlantis_runtime_capi.h`) with explicit semantic ABI
  versioning (`ATLANTIS_CAPI_VERSION_MAJOR/MINOR/PATCH`), `struct_size` checks
  on ABI structs, `int32_t` `AtlantisResult` error codes, thread-local UTF-8
  diagnostics (`atlantis_rt_last_error`), and single-thread ownership checks
  ([ADR-0004](0004-phase1-threading-baseline.md)).
- Extend `RuntimeApplication` with only three minimal, zero-overhead hooks:
  `applyPendingWorldCommands()`, `requestClose()`, and
  `setPlatformEventObserver(PlatformEventCallback, void*)`.

### D2 — Local World Access Routes Through `RuntimeConnection` with Atomic `Transform + WorldMatrix` Helpers

- `atlantis_runtime_capi` opens one in-process `RuntimeConnection` via
  `RuntimeApplication::openConnection()` and routes all entity queries and
  mutations through it ([ADR-0033](0033-runtime-authority-and-client-boundary.md),
  [ADR-0105](0105-runtime-connection-and-cli-client.md)).
- `atlantis_rt_set_entity_transform()` computes the column-major TRS matrix
  `T * Ry(yaw) * Rx(pitch) * Rz(roll) * S` ([ADR-0050](0050-transform-hierarchy-composition-and-update-model.md))
  and submits one atomic `Transaction` updating both `Transform.*` and
  `WorldMatrix.column0..3`. Existing raw `Transform` property semantics
  ([ADR-0102](0102-authoring-runtime-world-separation-and-scene-bake.md) D4) remain
  completely unchanged.

### D3 — `Atlantis.Engine` Quarantines Native Interop Under `Native/` (Refining ADR-0113 Enforcement)

- Create `Atlantis.Engine` (`src/csharp/Atlantis.Engine/`) as a BCL-only (zero
  NuGet), `<IsTrimmable>true</IsTrimmable>`, `<EnableTrimAnalyzer>true</EnableTrimAnalyzer>`
  library referencing `Atlantis.Gameplay` for shared `EntityGuid`/`AssetGuid`
  value types.
- Quarantine all `[LibraryImport("atlantis_runtime_capi")]`,
  `NativeLibrary.SetDllImportResolver`, and blittable native structs strictly
  inside `src/csharp/Atlantis.Engine/Native/`.
- Refine `tests/csharp/check_csharp_rules.cmake` so zero-NuGet continues to
  cover all repository C# projects and `templates/blank_csharp/`, while
  zero-native-interop (`DllImport`/`LibraryImport`/`NativeLibrary`/`extern`/`unsafe`/`fixed(`)
  is enforced across `src/csharp/Atlantis.Gameplay/`, `examples/csharp/`,
  `src/csharp/Atlantis.Engine/` outside `Native/`, and `templates/blank_csharp/src/`.
  Managed metadata tests additionally verify `GameLogic.dll` has zero
  `PinvokeImpl` methods or unmanaged pointer signatures.

### D4 — Managed Fixed-Step Lifecycle, Edge-Once Input, and No-Throw C ABI Boundary

- `GameHost.Run` owns the deterministic frame loop in managed code (`OnStart` ->
  `applyPendingWorldCommands` -> frame loop: clamped dt `<= 0.25 s`,
  `0..MaxFixedStepsPerFrame` ticks calling `poll_input(consume_edges = firstTick)`
  -> `OnFixedTick` -> `applyPendingWorldCommands` -> `run_frame` -> guaranteed
  `OnShutdown` -> `shutdown` -> `destroy`).
- No managed exception crosses a native frame and no C++ exception crosses the
  C ABI. Uncaught gameplay exceptions print exact C# file/line stack traces,
  perform guaranteed native Vulkan teardown, and exit with deterministic status
  codes (`0` clean, `1` gameplay error, `2` ABI/config/init failure).

## Consequences

### Positive

- **Zero module-boundary erosion:** `Atlantis::RuntimeHost` stays private to
  `src/runtime/`, `Atlantis.Gameplay` stays 100% pure managed, and
  `atlantis_runtime.exe` stays pure C++20.
- **Mechanically enforced iOS hot-update readiness:** Both CMake rules and IL
  metadata tests prevent native interop from leaking into `GameLogic`.
- **Clean multi-step simulation:** Applying pending world commands after each
  fixed tick guarantees deterministic state visibility across catch-up ticks
  while keeping `WorldMatrix` visually synchronized with `Transform`.
- **Testable without a GPU:** `IGameContext` / `FixedStepLoop` allow pure-managed
  unit testing of `GameLogic`, while `atlantis_runtime_capi` tests validate the
  real Vulkan stack end to end.

### Negative / Trade-offs

- **Root-level TRS composition in M1:** `atlantis_rt_set_entity_transform()`
  composes world space directly from an entity's own `Transform` (matching the
  baked hierarchy-free Runtime World of [ADR-0102](0102-authoring-runtime-world-separation-and-scene-bake.md));
  dynamic runtime parent-child transform propagation remains deferred until a
  later simulation/skeletal spec needs it.
- **Two managed assemblies in the SDK:** `Atlantis.Gameplay.dll` (remote) and
  `Atlantis.Engine.dll` (local host) are both staged under `managed/` and
  referenced via `Atlantis.Sdk.props`.

## Alternatives Considered

- **Separate top-level `src/runtime_capi/` module:** Rejected to avoid relaxing
  [ADR-0047](0047-runtime-host-executable-library-structure-and-test-boundary.md)'s rule that no other
  top-level module depends on `Atlantis::RuntimeHost`.
- **Put `[LibraryImport]` inside `Atlantis.Gameplay`:** Rejected because it
  would break [ADR-0113](0113-dotnet-toolchain-and-build-integration.md) for the
  pure-managed remote SDK used by Editor/MCP/CLI tooling.
- **Run the fixed-step loop inside C++ calling back via `[UnmanagedCallersOnly]`:**
  Rejected for M1 because driving the loop from managed `GameHost.Run` calling
  into C11 functions keeps C# stack traces, debugger stepping, `try/finally`
  teardown, and future iOS interpreter execution simpler without reverse
  P/Invoke exception hazards.
