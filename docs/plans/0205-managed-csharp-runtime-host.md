# Plan 0205: Local C# Gameplay Execution (`atlantis_runtime_capi`, `Atlantis.Engine`, Fixed-Step Loop, and Clean Teardown)

- **Spec:** [Spec 0205](../specs/0205-managed-csharp-runtime-host.md)
- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** pending

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Spec 0205 R1–R6: add three minimal additive hooks on `RuntimeApplication`, build the pure-C11 versioned `atlantis_runtime_capi.dll` under `src/runtime/capi/`, implement the AOT/trim-safe BCL-only `Atlantis.Engine` managed host assembly (`src/csharp/Atlantis.Engine/`), enforce three-assembly / interop-quarantine checks, stage both new artifacts in `atlantis_windows_sdk_dist`, and upgrade `templates/blank_csharp/` into a live playable cube-control project.

## Milestones / Task Breakdown

1. **M1 — Minimal Additive `RuntimeApplication` Hooks (R2):**
   - Add `applyPendingWorldCommands()`, `requestClose()`, and `setPlatformEventObserver(PlatformEventCallback, void*)` to `src/runtime/include/atlantis/runtime/runtime_application.h` and `src/runtime/src/runtime_application.cpp`.
   - Verify existing `atlantis_runtime_tests` (including `runtime_control_tests` `commandsHeld_` static scan) remain 100% green.
2. **M2 — Pure-C11 `atlantis_runtime_capi` Shared Library & Native Tests (R1):**
   - Add `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h` (strict C11 header with version handshake, `struct_size`, lifecycle, `Transform + WorldMatrix` atomic transaction helpers, input polling/injection, optional `parent_window` + `RemoteServer`).
   - Implement `src/runtime/capi/runtime_capi.cpp` (Windows `SHARED` target `atlantis_runtime_capi`, thread-affinity guard, sibling SDK discovery, exception-free C boundary, thread-local `atlantis_rt_last_error`).
   - Add C11 header compilation test (`capi_header_c11_test.c`) and native unit + Vulkan GPU smoke tests in `tests/runtime/capi/`.
3. **M3 — `Atlantis.Engine` Managed Assembly & Quarantine Tests (R3, R4, R5):**
   - Add `src/csharp/Atlantis.Engine/Atlantis.Engine.csproj` (BCL-only, `<IsTrimmable>true</IsTrimmable>`, `<EnableTrimAnalyzer>true</EnableTrimAnalyzer>`, references `Atlantis.Gameplay`).
   - Quarantine all `[LibraryImport("atlantis_runtime_capi")]`, `NativeLibrary.SetDllImportResolver`, and blittable native structs under `src/csharp/Atlantis.Engine/Native/`.
   - Implement pure-managed public contract (`IGameModule`, `IGameContext`, `IWorldView`, `IInputState`, `TransformData`, `KeyCode`, `PointerButton`, `FixedStepLoop`, `GameHostOptions`, `GameHost.Run` with exact file:line exception reporting and guaranteed native teardown).
   - Register `atlantis_csharp_engine` in `src/csharp/CMakeLists.txt`.
   - Update `tests/csharp/check_csharp_rules.cmake` to quarantine native interop to `src/csharp/Atlantis.Engine/Native/` and check `templates/blank_csharp/src/`.
   - Add `tests/csharp/Atlantis.Engine.Tests/` covering `FixedStepLoop`, mock `GameModule` cube movement, `GameLogic.dll` zero-P/Invoke metadata inspection, and live Vulkan exception-teardown + clean-run verification.
4. **M4 — Windows SDK Staging & Playable `templates/blank_csharp/` (R6):**
   - Update `cmake/AtlantisDistribution.cmake`, `cmake/stage_windows_sdk.cmake`, and `cmake/templates/Atlantis.Sdk.props.in` to stage `bin/atlantis_runtime_capi.dll` and `managed/Atlantis.Engine.dll` into `dist/atlantis-sdk-win-x64/`.
   - Upgrade `templates/blank_csharp/src/GameLogic/GameModule.cs` (pure-managed `IGameModule` moving cube `20300000-0000-4000-8000-000000000102` with WASD/Arrow keys + Escape exit) and `templates/blank_csharp/src/Launcher/Program.cs` (thin `GameHost.Run` entrypoint supporting `atlantis.project.json` + CLI overrides).
   - Run full relocated SDK E2E proof in `%TEMP%` outside the repo/build tree plus Release `atlantis_runtime --gate --json`.
   - Update `docs/architecture/module_boundaries.md` and `docs/specs/README.md`.

## Files / Modules Touched (expected)

- `src/runtime/include/atlantis/runtime/runtime_application.h` (modified — 3 additive hooks)
- `src/runtime/src/runtime_application.cpp` (modified — 3 additive hooks)
- `src/runtime/CMakeLists.txt` (modified — `add_subdirectory(capi)` on Windows)
- `src/runtime/capi/CMakeLists.txt` (new)
- `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h` (new — pure C11 header)
- `src/runtime/capi/src/runtime_capi.cpp` (new)
- `src/csharp/CMakeLists.txt` (modified — declare `atlantis_csharp_engine`)
- `src/csharp/Atlantis.Engine/Atlantis.Engine.csproj` (new)
- `src/csharp/Atlantis.Engine/Native/NativeMethods.cs` (new — sole `[LibraryImport]` + `DllImportResolver` location)
- `src/csharp/Atlantis.Engine/Native/NativeTypes.cs` (new — blittable C structs)
- `src/csharp/Atlantis.Engine/GameTypes.cs` (new — `TransformData`, `KeyCode`, `PointerButton`, `GameHostOptions`)
- `src/csharp/Atlantis.Engine/Interfaces.cs` (new — `IGameModule`, `IGameContext`, `IWorldView`, `IInputState`)
- `src/csharp/Atlantis.Engine/FixedStepLoop.cs` (new — deterministic accumulator)
- `src/csharp/Atlantis.Engine/GameHost.cs` (new — lifecycle, input-edge discipline, exception diagnostics, guaranteed teardown)
- `cmake/AtlantisDistribution.cmake` (modified — depend on `atlantis_runtime_capi` and `atlantis_csharp_engine`)
- `cmake/stage_windows_sdk.cmake` (modified — stage `atlantis_runtime_capi.dll` and `Atlantis.Engine.dll` into `sdk_manifest.json` v1)
- `cmake/templates/Atlantis.Sdk.props.in` (modified — reference `Atlantis.Engine.dll` and enable portable PDBs)
- `templates/blank_csharp/src/GameLogic/GameLogic.csproj` & `GameModule.cs` (modified — `IGameModule` cube controller)
- `templates/blank_csharp/src/Launcher/Launcher.csproj` & `Program.cs` (modified — `GameHost.Run` host entrypoint)
- `tests/runtime/CMakeLists.txt` (modified — add `capi` tests)
- `tests/runtime/capi/CMakeLists.txt`, `capi_header_c11_test.c`, `runtime_capi_tests.cpp` (new)
- `tests/csharp/CMakeLists.txt` & `tests/csharp/check_csharp_rules.cmake` (modified — add `Atlantis.Engine.Tests` and quarantine enforcement)
- `tests/csharp/Atlantis.Engine.Tests/**` (new)
- `docs/architecture/module_boundaries.md` & `docs/specs/README.md` (post-implementation sync)

No changes to `Core`, `Platform`, `RHI`, `VulkanBackend`, `Renderer`, `RenderGraph`, `ShaderSystem`, `AssetSystem`, `World`, `Connection`, `Remote`, `Cli`, `Authoring`, `Atlantis.Gameplay`, or `Atlantis.Editor`.

## Sequencing & Dependencies

1. M1 lands first so `RuntimeApplication` exposes the hooks M2 needs.
2. M2 (`atlantis_runtime_capi`) lands second and verifies the native C11 ABI independently before C# binds it.
3. M3 (`Atlantis.Engine` + tests + `check_csharp_rules.cmake`) builds on M2.
4. M4 stages both new artifacts into the Windows SDK, upgrades `templates/blank_csharp/`, and runs the relocated E2E proof and Release performance gate.

## Verification Checklist

- [ ] Pure-C11 conformance (R1): `capi_header_c11_test.c` compiles cleanly under strict C11 with zero warnings.
- [ ] Native C ABI unit + Vulkan GPU smoke (R1, R2): `ctest -R runtime_capi` passes ABI validation, atomic `Transform + WorldMatrix` round-trip, input injection/edge consumption/`FocusLost` clear, optional `RemoteServer` attach, and clean teardown with Vulkan Validation Layers 0 warnings/errors.
- [ ] Managed unit + metadata + live exception tests (R3, R4, R5): `ctest -R "csharp: engine"` passes `FixedStepLoop` tests, mock `GameModule` tests, `GameLogic.dll` zero-P/Invoke metadata check, and uncaught-exception file:line diagnostic + clean Vulkan teardown test.
- [ ] C# governance rules (R5): `ctest -R "csharp: rules"` passes across `src/csharp/`, `examples/csharp/`, `tests/csharp/`, and `templates/blank_csharp/`.
- [ ] Existing Runtime tests (R2): full `atlantis_runtime_tests` (including `commandsHeld_` scan) and `atlantis_project_model_tests` remain 100% green.
- [ ] Relocated SDK E2E proof (R6): Copying `dist/atlantis-sdk-win-x64` + `templates/blank_csharp` to `%TEMP%`, running relocated `atlantis_doctor --project --json` (exit `0`), cooking assets, `dotnet build` (0 warnings/errors), and running `Launcher --max-frames 10` runs cleanly in a real Vulkan window with Validation Layers clean and exit `0`.
- [ ] Performance gate: Run clean Release profiling `atlantis_runtime --gate --json` and confirm `verdict: pass`.

## Rollback Plan

Revert the implementation PR commit; `atlantis_runtime_capi` and `Atlantis.Engine` are purely additive targets, `RuntimeApplication`'s three hooks are unused by existing callers, and `atlantis_runtime.exe` behavior is unchanged.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas; all listed build, unit, boundary, Vulkan Validation Layers, relocated E2E, and performance-gate checks must pass before opening the implementation PR.
