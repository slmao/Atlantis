# Spec 0205: Local C# Gameplay Execution (`atlantis_runtime_capi`, `Atlantis.Engine`, Fixed-Step Loop, and Clean Teardown)

- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-17
- **Related Plan(s):** [Plan 0205](../plans/0205-managed-csharp-runtime-host.md)
- **Approval:** pending
- **Related ADR(s):** [ADR 0243](../adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md) (Accepted), [ADR 0246](../adr/0246-runtime-capi-and-managed-engine-host-boundary.md) (Proposed)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Implement M1 candidate Spec #2 from [docs/project-blueprint.md](../project-blueprint.md): local, in-process C# gameplay execution following [ADR 0243](../adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md) Option A. This spec adds a thin, versioned pure-C11 shared library (`atlantis_runtime_capi`) inside Atlantis Runtime, an AOT/trim-safe BCL-only managed base library (`Atlantis.Engine`) quarantining all `[LibraryImport]` P/Invokes, a deterministic `FixedStepLoop` with per-tick input snapshots and line-numbered C# exception diagnostics with guaranteed native Vulkan teardown, SDK staging updates, and a live playable `templates/blank_csharp/` starter project where pure-managed `GameLogic` moves the starter cube with WASD/Arrow keys.

## Motivation / Problem Statement

1. **No In-Process Gameplay Loop:** After [Spec 0203](0203-standalone-project-and-binary-distribution.md), a standalone C# project can build against the precompiled Windows SDK and cook/boot its scene via `atlantis_runtime.exe`, but `templates/blank_csharp/src/Launcher/Program.cs` only prints a placeholder string and exits — C# code cannot yet own startup, 60 Hz `FixedTick` simulation, keyboard/pointer input, or live cube movement inside a real Vulkan window.
2. **Render-Authoritative `WorldMatrix` Gap:** Under [ADR-0102](../adr/0102-authoring-runtime-world-separation-and-scene-bake.md) D4, `WorldMatrix` — not `Transform` — is render-authoritative in the baked Runtime World, and pending commands apply only at the top of `runFrame()`. Local fixed-step gameplay needs (a) an atomic helper that updates both `Transform` and `WorldMatrix` consistently using Atlantis's canonical TRS math ([ADR-0050](../adr/0050-transform-hierarchy-composition-and-update-model.md)) without altering raw `Transform` property semantics, and (b) explicit between-tick command application so multi-step catch-up ticks observe each prior tick's mutations immediately.
3. **Platform Input Is Not Exposed Outside `FrameOverlay`:** `RuntimeApplication::runFrame()` drains `platform::processEvents()` and currently delivers keyboard/pointer events only to an attached ImGui `FrameOverlay`. Local games need a lightweight, zero-overhead input observer with proper `FocusLost` clearing and deterministic edge consumption across fixed steps.
4. **Enforcing the Three-Assembly Split & Clean Failure Diagnostics:** [ADR 0243](../adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md) D2 requires `Atlantis.Engine` to be the sole managed assembly declaring native P/Invokes (preserving future iOS Mono AOT + Interpreter hot-update viability for `GameLogic`) while keeping `Atlantis.Gameplay` pure managed ([ADR-0113](../adr/0113-dotnet-toolchain-and-build-integration.md)) and guaranteeing that uncaught C# gameplay exceptions report exact source file and line numbers and still shut down Vulkan cleanly.

## Goals

- Deliver `atlantis_runtime_capi` (`src/runtime/capi/`, producing `atlantis_runtime_capi.dll` on Windows) as a thin, versioned pure-C11 peer entry point over `Atlantis::RuntimeHost` and `Atlantis::RemoteServer`, keeping `atlantis_runtime.exe` pure C++20 and `Atlantis::RuntimeHost` private to `src/runtime/` ([ADR-0047](../adr/0047-runtime-host-executable-library-structure-and-test-boundary.md)).
- Add three minimal, strictly additive, zero-overhead hooks on `RuntimeApplication` (`applyPendingWorldCommands()`, `requestClose()`, `setPlatformEventObserver()`).
- Deliver `Atlantis.Engine` (`src/csharp/Atlantis.Engine/`), a BCL-only, trim/AOT-safe `.NET 10` library quarantining all `[LibraryImport]` P/Invokes under `Native/`, exposing `IGameModule`, `IGameContext`, `IWorldView`, `IInputState`, `FixedStepLoop`, and `GameHost.Run(...)`.
- Guarantee deterministic fixed-step ordering, first-tick edge-input consumption, exact file:line C# stack traces on uncaught gameplay exceptions, and leak-free Vulkan teardown on both normal exit and managed failure.
- Mechanically enforce the three-assembly / zero-NuGet / interop-quarantine rules in `tests/csharp/check_csharp_rules.cmake` and managed metadata tests.
- Stage `bin/atlantis_runtime_capi.dll` and `managed/Atlantis.Engine.dll` into `atlantis_windows_sdk_dist` (`sdk_manifest.json` v1 + `Atlantis.Sdk.props`) and upgrade `templates/blank_csharp/` so pure-managed `GameLogic` drives live cube movement in a standalone Vulkan window.

## Non-Goals

- Does **not** add unified `atlantis create / run / test / publish` project CLI commands (next M1 spec: Spec 0206).
- Does **not** add physics, collision, character controllers, triggers, input action-mapping assets, or input replay files (M2A).
- Does **not** add build-time `gameplay_schema.json` source generation or Avalonia Editor Playtest child-process launch (M2B).
- Does **not** add skeletal animation, audio, in-game HUD, or runtime save/load (M3).
- Does **not** add Android/iOS native packaging or Linux support.
- Does **not** add any NuGet (`PackageReference`) dependency anywhere in `src/csharp/`, `tests/csharp/`, or `templates/blank_csharp/`.
- Does **not** modify `Core`, `Platform`, `RHI`, `VulkanBackend`, `Renderer`, `RenderGraph`, `ShaderSystem`, `AssetSystem`, `World`, `Connection`, `Remote`, `Cli`, `Authoring`, `Atlantis.Gameplay`, or `Atlantis.Editor`.

## Requirements

### Functional

- **R1 — Pure-C11 Versioned Runtime C ABI (`atlantis_runtime_capi`):**
  - Lives under `src/runtime/capi/` as a Runtime-owned peer entry point (Windows `SHARED` target `atlantis_runtime_capi` emitting `atlantis_runtime_capi.dll`; links `PRIVATE Atlantis::RuntimeHost` and `Atlantis::RemoteServer` only — zero Editor/Authoring/Cli/.NET dependency).
  - Public header `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h` MUST compile cleanly as strict C11 (`extern "C"`, fixed-width `<stdint.h>` types only, zero C++ or OS headers).
  - Versioning & diagnostics:
    - `ATLANTIS_CAPI_VERSION_MAJOR = 1`, `MINOR = 0`, `PATCH = 0`; `atlantis_rt_abi_version(uint32_t* major, uint32_t* minor, uint32_t* patch)`.
    - Every config/output struct passed across the ABI starts with `uint32_t struct_size`; mismatched sizes return `ATLANTIS_RESULT_INVALID_ARGUMENT`.
    - No C++ exception ever crosses the C ABI; every function returns `AtlantisResult` (`0 = OK`, `1 = InvalidArgument`, `2 = NotFound`, `3 = Refused`, `4 = InitFailed`, `5 = RuntimeError`, `6 = AbiMismatch`) and populates thread-local UTF-8 `atlantis_rt_last_error()`.
  - Lifecycle API (frame-thread-only, matching [ADR-0004](../adr/0004-phase1-threading-baseline.md)):
    - `atlantis_rt_create(const AtlantisRuntimeConfig* config, AtlantisRuntime** out_rt)` — resolves shader manifest, fallback cube, and default environment in precedence order: (1) explicit config fields, (2) `config->sdk_root`, (3) sibling DLL layout (`<dll_dir>/../sdk_manifest.json` or `<dll_dir>/shaders/shader_manifest.json`). Opens one in-process `RuntimeConnection`. Supports optional `parent_window_handle` and optional `remote_port` + `session_file_path` hosting `RuntimeControlHost` + `RemoteServer` (`atlantis.remote/1`).
    - `atlantis_rt_should_continue(const AtlantisRuntime* rt)` (`uint8_t`), `atlantis_rt_apply_world_commands(AtlantisRuntime* rt)`, `atlantis_rt_run_frame(AtlantisRuntime* rt)` (runs `RuntimeApplication::runFrame()` and polls optional `RemoteServer`), `atlantis_rt_request_close(AtlantisRuntime* rt)`, `atlantis_rt_shutdown(AtlantisRuntime* rt)` (idempotent), `atlantis_rt_destroy(AtlantisRuntime* rt)` (calls shutdown if needed and frees handle), `atlantis_rt_log(int32_t level, const char* utf8_message)`.
  - World API (strictly routed through `RuntimeConnection`, preserving [ADR-0033](../adr/0033-runtime-authority-and-client-boundary.md) and [ADR-0105](../adr/0105-runtime-connection-and-cli-client.md)):
    - `atlantis_rt_find_entity(rt, const AtlantisGuid* guid, uint8_t* out_found)`
    - `atlantis_rt_get_entity_transform(rt, const AtlantisGuid* guid, AtlantisTransform* out_transform)` (reads `Transform.{localPosition, localEulerAnglesRadians, localScale}`)
    - `atlantis_rt_set_entity_transform(rt, const AtlantisGuid* guid, const AtlantisTransform* transform)` (computes the exact column-major TRS matrix `T * Ry(yaw) * Rx(pitch) * Rz(roll) * S` per [ADR-0050](../adr/0050-transform-hierarchy-composition-and-update-model.md) and submits one atomic `Transaction` setting `Transform.*` and `WorldMatrix.column0..3`)
    - `atlantis_rt_get_entity_world_matrix(rt, const AtlantisGuid* guid, float out_col_major_16[16])`
    - `atlantis_rt_set_entity_world_matrix(rt, const AtlantisGuid* guid, const float col_major_16[16])`
  - Input API:
    - `atlantis_rt_poll_input(rt, uint8_t consume_edges, AtlantisInputSnapshot* out_snapshot)` — returns 128-bit (`uint64_t[2]`) key-down, key-pressed, and key-released masks matching `atlantis::platform::Key` ordinal values, pointer `(x, y, dx, dy)`, pointer button mask (`Left/Right/Middle`), wheel `(dx, dy)`, and `window_focused`. `FocusLost` clears held keys and pointer buttons. When `consume_edges != 0`, per-tick pressed/released masks and pointer/wheel deltas are cleared after copying.
    - `atlantis_rt_inject_key(rt, uint16_t key, uint8_t down)` — injects a synthetic key transition into the same input state for deterministic automated testing.
- **R2 — Minimal Additive `RuntimeApplication` Hooks (`Atlantis::RuntimeHost`):**
  - Add `void applyPendingWorldCommands()`, `void requestClose() noexcept`, and `void setPlatformEventObserver(PlatformEventCallback callback, void* userData) noexcept` to `RuntimeApplication`.
  - `applyPendingWorldCommands()` executes `if (worldAccess_.has_value() && !commandsHeld_) (void)worldAccess_->applyPending();` (frame-thread, between frames).
  - `setPlatformEventObserver()` invokes the plain function pointer inside `runFrame()`'s existing `platform::processEvents()` loop when non-null; zero heap allocation, zero cost when unset, no `commandsHeld_` writer added.
- **R3 — `Atlantis.Engine` Managed Base Library (`src/csharp/Atlantis.Engine/`):**
  - BCL-only `.NET 10` library (`<IsTrimmable>true</IsTrimmable>`, `<EnableTrimAnalyzer>true</EnableTrimAnalyzer>`, zero `PackageReference`), referencing `Atlantis.Gameplay` for `EntityGuid` and `AssetGuid`.
  - All native interop (`[LibraryImport("atlantis_runtime_capi")]`, `NativeLibrary.SetDllImportResolver`, blittable C structs) MUST reside exclusively under `src/csharp/Atlantis.Engine/Native/`.
  - DLL resolver lookup order: (1) explicit `GameHostOptions.SdkRoot/bin/atlantis_runtime_capi.dll` if set, (2) `AppContext.BaseDirectory/atlantis_runtime_capi.dll` (packaged player), (3) `Environment.GetEnvironmentVariable("ATLANTIS_SDK_ROOT")/bin/atlantis_runtime_capi.dll`.
  - Public pure-managed surface:
    - `IGameModule` (`OnStart(IGameContext)`, `OnFixedTick(IGameContext, float)`, `OnShutdown(IGameContext)`).
    - `IGameContext` (`IWorldView World`, `IInputState Input`, `ulong TickCount`, `double ElapsedFixedTime`, `void RequestExit()`, `void LogInfo(string)`, `void LogError(string)`).
    - `IWorldView` (`bool Exists(EntityGuid)`, `TransformData GetTransform(EntityGuid)`, `void SetTransform(EntityGuid, TransformData)`).
    - `IInputState` (`bool IsKeyDown(KeyCode)`, `bool WasKeyPressed(KeyCode)`, `bool WasKeyReleased(KeyCode)`, `Vector2 PointerPosition`, `Vector2 PointerDelta`, `Vector2 WheelDelta`, `bool IsPointerDown(PointerButton)`, `bool IsWindowFocused`).
    - `TransformData` (`Vector3 Position`, `Vector3 EulerAnglesRadians`, `Vector3 Scale`, default `Scale = Vector3.One`), `KeyCode` (1:1 with `atlantis::platform::Key`), `PointerButton`.
    - `FixedStepLoop` — pure-managed deterministic fixed-timestep accumulator (`FixedDeltaTime = 1f / 60f`, `MaxFrameDelta = 0.25`, `MaxFixedStepsPerFrame = 4`), unit-testable without native DLLs.
    - `GameHostOptions` (`CatalogPath`, `SceneGuid`, `SdkRoot`, `ShaderManifestPath`, `DefaultEnvironmentPath`, `DefaultEnvironmentMetaPath`, `FixedDeltaTime`, `MaxFixedStepsPerFrame`, `ParentWindowHandle`, `RemotePort`, `SessionFilePath`, `EnableValidationLayers`, `MaxFrames`).
    - `GameHost.Run(IGameModule module, GameHostOptions options)` — performs ABI handshake, creates native runtime, runs `OnStart` + `applyPendingWorldCommands`, drives `FixedStepLoop` (consuming input edges only on the first tick of each render frame so edge presses never double-fire on catch-up ticks, calling `OnFixedTick` + `applyPendingWorldCommands` per tick, then `runFrame`), enforces optional `MaxFrames`, and performs guaranteed shutdown/teardown.
- **R4 — Exception Diagnostics & Clean Teardown:**
  - `GameHost.Run` catches any uncaught managed exception in `OnStart`, `OnFixedTick`, or `OnShutdown`, formats exception type + message + full stack trace with file path and line numbers (`<DebugType>portable</DebugType>` in template/engine builds), logs to `stderr` and `atlantis_rt_log`, runs guarded `OnShutdown` (when failure happened before shutdown) and unconditional `atlantis_rt_shutdown` + `atlantis_rt_destroy`, and returns exit code:
    - `0`: clean shutdown;
    - `1`: uncaught gameplay exception or refused world mutation;
    - `2`: invalid options, ABI mismatch, or native runtime initialization failure.
- **R5 — Mechanical Three-Assembly & Interop-Quarantine Enforcement:**
  - Update `tests/csharp/check_csharp_rules.cmake` so:
    - Zero `PackageReference` applies across `src/csharp/`, `examples/csharp/`, `tests/csharp/`, `templates/blank_csharp/`, and `Directory.Build.props`;
    - Zero native interop (`DllImport`, `LibraryImport`, `NativeLibrary`, `extern`, `unsafe`, `fixed(`) is enforced across `src/csharp/Atlantis.Gameplay/`, `examples/csharp/`, `src/csharp/Atlantis.Engine/` outside `src/csharp/Atlantis.Engine/Native/`, and `templates/blank_csharp/src/`.
  - Add managed assembly-metadata tests verifying `GameLogic.dll` has zero `MethodAttributes.PinvokeImpl` methods and zero unmanaged pointer types in any method signature.
- **R6 — SDK Staging & Playable `templates/blank_csharp/`:**
  - Update `cmake/AtlantisDistribution.cmake`, `cmake/stage_windows_sdk.cmake`, and `cmake/templates/Atlantis.Sdk.props.in` to stage `bin/atlantis_runtime_capi.dll` (listed in `sdk_manifest.json` `binaries[]`) and `managed/Atlantis.Engine.dll` (listed in `managed[]` and referenced in `Atlantis.Sdk.props`, while keeping `sdk_manifest.json` `schemaVersion: 1`).
  - Upgrade `templates/blank_csharp/`:
    - `GameLogic/GameModule.cs`: implements `IGameModule`, reads cube `20300000-0000-4000-8000-000000000102`, moves it smoothly in `OnFixedTick` on `W/A/S/D` or Arrow keys (and optionally moves deterministically when `--smoke-step` or synthetic input is active, or provides a clean public method tested by unit tests), and requests exit on `Escape`.
    - `Launcher/Program.cs`: thin entrypoint resolving `atlantis.project.json` + CLI overrides (`--catalog`, `--scene-guid`, `--sdk-root`, `--max-frames`, `--parent-window`, `--remote-port`, `--session-file`) and returning `GameHost.Run(new GameModule(), options)`.

### Non-functional

- **Zero `.NET` contamination in C++ engine targets:** `atlantis_runtime_host`, `atlantis_runtime`, and `atlantis_runtime_capi` link zero `.NET` / `hostfxr` headers or libraries.
- **Zero performance regression on existing `atlantis_runtime` frame path:** Adding the null-checked `platformEventObserver_` pointer check to `runFrame()` adds zero allocations and must pass `atlantis_runtime --gate`.
- **Single-line concise code comments & strict scope containment:** Follow [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Proposed Design

```mermaid
flowchart TD
    L["Launcher (Program.cs)"] --> E["Atlantis.Engine (AOT-safe Base)"]
    G["GameLogic (IGameModule, Pure Managed)"] --> E
    E -->|"Native/ [LibraryImport] C11 ABI"| C["atlantis_runtime_capi.dll"]
    C --> R["Atlantis::RuntimeHost (RuntimeApplication)"]
    C -->|"Optional --remote-port"| S["Atlantis::RemoteServer (atlantis.remote/1)"]
    R --> W["RuntimeConnection -> Baked Runtime World"]
    R --> Gfx["Renderer -> RenderGraph -> RHI -> Vulkan"]
```

### Fixed-Step Execution Order (Per Render Frame)

1. `OnStart(context)` runs once after `atlantis_rt_create()`, followed immediately by `atlantis_rt_apply_world_commands()`.
2. Each render-loop iteration while `atlantis_rt_should_continue()`:
   - Clamp wall-clock frame delta to `<= 0.25 s` and feed `FixedStepLoop`.
   - For each fixed step (`0..MaxFixedStepsPerFrame`):
     - Call `atlantis_rt_poll_input(rt, consume_edges = (step == 0), &snapshot)`.
     - Call `module.OnFixedTick(context, fixedDeltaTime)`.
     - Call `atlantis_rt_apply_world_commands(rt)` so the next step immediately sees updated `Transform` and `WorldMatrix` values.
     - If `context.RequestExit()` was called, call `atlantis_rt_request_close(rt)` and break.
   - Call `atlantis_rt_run_frame(rt)` (renders and presents frame, drains `platform::processEvents()` into `InputState` via `RuntimeApplication`'s observer, polls optional `RemoteServer`).
3. On loop exit or caught managed exception:
   - Log exact C# stack trace (file + line) if an exception occurred.
   - Invoke guarded `module.OnShutdown(context)` (if `OnStart` began and failure did not originate in `OnShutdown`).
   - Unconditionally call `atlantis_rt_shutdown(rt)` and `atlantis_rt_destroy(rt)`.

## Architectural Impact

**Yes — introduces a new native C ABI boundary and managed host assembly.** Recorded in [ADR 0246](../adr/0246-runtime-capi-and-managed-engine-host-boundary.md):
- Introduces `atlantis_runtime_capi` inside `src/runtime/capi/` as a second Runtime entry point (preserving [ADR-0047](../adr/0047-runtime-host-executable-library-structure-and-test-boundary.md) privacy of `Atlantis::RuntimeHost`).
- Adds `Atlantis.Engine` (`src/csharp/Atlantis.Engine/`) as the sole managed assembly permitted to declare `[LibraryImport]` P/Invokes (concretizing [ADR 0243](../adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md) D2.2 and narrowly refining [ADR-0113](../adr/0113-dotnet-toolchain-and-build-integration.md)'s `check_csharp_rules.cmake` scan to quarantine native interop inside `src/csharp/Atlantis.Engine/Native/`).
- Adds three minimal, strictly additive hooks on `RuntimeApplication` (`applyPendingWorldCommands`, `requestClose`, `setPlatformEventObserver`) without altering existing `RuntimeWorldAccess` raw `Transform` semantics ([ADR-0102](../adr/0102-authoring-runtime-world-separation-and-scene-bake.md) D4).

## Alternatives Considered

- **Put `atlantis_runtime_capi` in a new top-level `src/runtime_capi/` module:** Rejected because [ADR-0047](../adr/0047-runtime-host-executable-library-structure-and-test-boundary.md) states no other top-level module may depend on `Atlantis::RuntimeHost`; hosting `capi/` inside `src/runtime/capi/` preserves that boundary cleanly just like `atlantis_runtime.exe` and future `atlantis_runtime_android`.
- **Add P/Invoke directly into `Atlantis.Gameplay`:** Rejected because `Atlantis.Gameplay` is the pure-managed `atlantis.remote/1` client library ([ADR-0113](../adr/0113-dotnet-toolchain-and-build-integration.md)) used by Editor/MCP/remote scripts; separating `Atlantis.Engine` isolates native ABI concerns cleanly.
- **Change `RuntimeWorldAccess` so writing `Transform` implicitly mutates `WorldMatrix`:** Rejected because existing tests and [ADR-0102](../adr/0102-authoring-runtime-world-separation-and-scene-bake.md) D4 explicitly assert that raw `Transform` property writes do not alter `WorldMatrix`; performing an explicit atomic `Transform + WorldMatrix` transaction inside `atlantis_rt_set_entity_transform` preserves backward compatibility while giving local C# gameplay correct visual motion.

## Testing & Verification Plan

1. **Pure-C11 Header Conformance Test:** Compile a strict C11 `.c` translation unit including `atlantis_runtime_capi.h` verifying zero C++ or OS header dependencies.
2. **Native `atlantis_runtime_capi` Unit & GPU Smoke Tests (`tests/runtime/capi/`):**
   - ABI version handshake, `struct_size` rejection, null-handle/invalid-GUID error codes + `atlantis_rt_last_error()`.
   - Real Vulkan window smoke against cooked `templates/blank_csharp/` scene: create -> `find_entity` -> `get_entity_transform` -> `set_entity_transform` -> `apply_world_commands` -> verify updated `WorldMatrix` translation -> `inject_key` + `poll_input` (down + single-consumption pressed edge + `FocusLost` reset) -> `run_frame` -> `shutdown`/`destroy` with **Vulkan Validation Layers clean (0 warnings/errors)**.
   - Optional `--remote-port` smoke: verify `atlantis.exe` attaches to a running `atlantis_runtime_capi` session and observes the C#-updated cube position.
3. **Managed `Atlantis.Engine.Tests` (`tests/csharp/Atlantis.Engine.Tests/`):**
   - Pure-managed `FixedStepLoop` tests (fixed dt accumulation, spiral-of-death clamping, max-steps cap, first-tick-only edge consumption, deterministic `MaxFrames`).
   - Pure-managed `GameLogic.GameModule` cube movement tests over a mock `IGameContext` (WASD movement delta + Escape exit request).
   - Assembly-metadata inspection test asserting `GameLogic.dll` contains zero `PinvokeImpl` methods and zero pointer signatures.
   - Exception-diagnostic test asserting an uncaught exception thrown in `OnFixedTick` reports exact source file + line number, triggers clean native teardown (0 Vulkan validation errors), and returns exit code `1`.
4. **C# Rules Check:** `ctest -R "csharp: rules"` passes with updated quarantine enforcement (`Atlantis.Gameplay`, `examples/csharp/`, `Atlantis.Engine` outside `Native/`, and `templates/blank_csharp/src/` all clean).
5. **Relocated End-to-End SDK Proof:** Copy `dist/atlantis-sdk-win-x64` and `templates/blank_csharp` to `%TEMP%` outside the repo, run relocated `atlantis_doctor --project`, cook template assets, `dotnet build` (0 warnings, 0 errors), and run `Launcher` with `--max-frames 10` (plus synthetic or remote verification) observing clean Vulkan rendering and exit `0`.
6. **Existing Runtime & Performance Gate:** Run `atlantis_runtime_tests` (100% pass) and `atlantis_runtime --gate --json` on clean Release profiling build (`pass` required since `src/runtime/` is touched).

## Risks & Open Questions

- **Windows DLL Search Path in Dev vs Packaged Runs:** Mitigated by `NativeLibrary.SetDllImportResolver` in `Atlantis.Engine/Native/` checking explicit `SdkRoot`, `AppContext.BaseDirectory`, and `ATLANTIS_SDK_ROOT` in deterministic order, plus sibling SDK auto-discovery inside `atlantis_runtime_capi.dll`.
- **Single-Threaded Frame Ownership:** Calling `atlantis_rt_*` from background C# threads violates [ADR-0004](../adr/0004-phase1-threading-baseline.md). `atlantis_runtime_capi` records the owning thread ID at `atlantis_rt_create` and fails cross-thread calls cleanly with `ATLANTIS_RESULT_REFUSED` (except `atlantis_rt_log` and `atlantis_rt_abi_version`).

## Out of Scope / Future Work

- **Spec 0206 (Next M1 Spec):** Unified `atlantis create / run / test / publish` CLI orchestrating `atlantis.project.json`, asset cooking, C# builds, and self-contained Windows player packaging.
- **M2A:** Physics/collision, character controller, triggers, input action mapping, and deterministic input recording/replay feeding `atlantis_runtime_capi`.
- **M2B:** Build-time static `gameplay_schema.json` and isolated Editor Playtest launching `Launcher.exe --parent-window <hwnd> --remote-port 0`.
