# Plan 0207: Batched World C ABI v1.1, Render-Rate `OnUpdate`, Input Action Mapping, Frame Timing Attribution, and Deterministic Input Replay (M2A-1)

- **Spec:** [Spec 0207](../specs/0207-m2a-batched-capi-input-actions-and-replay.md)
- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** pending

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Spec 0207 R1–R6: additive `atlantis_runtime_capi` v1.1 batched transform APIs, render-rate `OnUpdate` + `InterpolationAlpha` on `IGameModule`/`IGameContext`, declarative `InputActionMap` (`IInputActions`), sparse deterministic input recording/playback (`atlantis.input_replay/1`) + headless `ReplayRunner`, three-way frame timing attribution (`atlantis.game_timing/1`), CLI/template integration, and documentation sync.

## Milestones / Task Breakdown

1. **M1 — `atlantis_runtime_capi` v1.1 Batched Transforms & Native Tests (R1):**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `1u` in `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h` and declare `atlantis_rt_get_entity_transforms` and `atlantis_rt_set_entity_transforms`.
   - Implement atomic batched read and single-transaction batched write in `src/runtime/capi/src/runtime_capi.cpp`.
   - Extend `tests/runtime/capi/capi_header_c11_test.c` and `tests/runtime/capi/runtime_capi_tests.cpp` with multi-entity round-trip, atomic unknown-GUID rollback, and `count == 0` tests.
2. **M2 — `Atlantis.Engine` Batched World, `OnUpdate`, `InputActionMap`, Replay & Three-Way Timing (R1–R5):**
   - Add quarantined batched `[LibraryImport]` declarations in `src/csharp/Atlantis.Engine/Native/NativeMethods.cs` and reusable-buffer zero-allocation wrappers in `NativeRuntimeBridge.cs`.
   - Add `GetTransforms` / `SetTransforms` to `IWorldView`, default `OnUpdate(IGameContext, float)` to `IGameModule`, and `InterpolationAlpha` + `IInputActions Actions` to `IGameContext`.
   - Implement `InputActionMap.cs` (`IInputActions`, digital + 1D/2D axis bindings, JSON v1 codec), `InputReplay.cs` (`atlantis.input_replay/1` sparse JSONL reader/writer + headless `ReplayRunner`), and `FrameTiming.cs` (`atlantis.game_timing/1` three-way timing summary).
   - Integrate `OnUpdate`, `InputActionMap`, record/playback replay, and three-way timing attribution into `GameHost.cs` and `GameHostOptions`.
3. **M3 — Template & `atlantis_project` CLI Plumbing (R3, R4, R5):**
   - Update `templates/blank_csharp/src/GameLogic/GameModule.cs` to use `context.Actions` (`"Move"`, `"Exit"`) and `OnUpdate`.
   - Update `templates/blank_csharp/src/Launcher/Program.cs` to accept `--record-replay`, `--replay`, and `--timing-json`.
   - Update `src/tools/project_cli/` (`project_cli.h`, `project_cli.cpp`) so `atlantis_project run` and `atlantis_project test` accept and forward `--replay <path>`, `--record-replay <path>`, and `--timing-json <path>`.
4. **M4 — Comprehensive Tests, Relocated Replay E2E, Gate Check, and Docs:**
   - Extend `tests/csharp/Atlantis.Engine.Tests/Program.cs` and `tests/csharp/CMakeLists.txt` with `actions-replay` (pure-managed `InputActionMap` + bit-identical headless `ReplayRunner`), batched live Vulkan `GetTransforms`/`SetTransforms`, `OnUpdate` exception teardown, live `--record-replay` -> `--replay` equivalence, and `--timing-json` verification.
   - Extend `tests/tools/project_cli/project_cli_tests.cpp` with `--replay` / `--record-replay` / `--timing-json` arg parsing tests.
   - Run relocated SDK proof (`atlantis_project create` -> `atlantis_project test --replay ... --json` -> Vulkan Validation Layers clean).
   - Run `atlantis_runtime --gate --applies` (and Release `--gate --json` if matched) and sync `docs/architecture/module_boundaries.md` and `docs/specs/README.md`.

## Files / Modules Touched (expected)

- `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h` (modified — v1.1 batched transform APIs)
- `src/runtime/capi/src/runtime_capi.cpp` (modified — batched read & atomic single-transaction write)
- `src/csharp/Atlantis.Engine/Native/NativeMethods.cs` & `NativeRuntimeBridge.cs` (modified — batched P/Invoke + scratch buffers + timing hooks)
- `src/csharp/Atlantis.Engine/GameTypes.cs` & `Interfaces.cs` (modified — `OnUpdate`, `InterpolationAlpha`, `IInputActions`, `GameHostOptions` replay/timing fields)
- `src/csharp/Atlantis.Engine/InputActionMap.cs` (new — declarative actions/axes + JSON v1 codec)
- `src/csharp/Atlantis.Engine/InputReplay.cs` (new — `atlantis.input_replay/1` sparse JSONL + headless `ReplayRunner`)
- `src/csharp/Atlantis.Engine/FrameTiming.cs` (new — three-way timing attribution + `atlantis.game_timing/1` JSON)
- `src/csharp/Atlantis.Engine/GameHost.cs` (modified — `OnUpdate`, actions, record/playback replay, three-way timing)
- `templates/blank_csharp/src/GameLogic/GameModule.cs` & `src/Launcher/Program.cs` (modified — action bindings + replay/timing CLI flags)
- `src/tools/project_cli/include/atlantis/tools/project_cli/project_cli.h` & `src/tools/project_cli/src/project_cli.cpp` (modified — forward `--replay`, `--record-replay`, `--timing-json`)
- `tests/runtime/capi/capi_header_c11_test.c` & `runtime_capi_tests.cpp` (modified — v1.1 batch + atomic failure tests)
- `tests/csharp/Atlantis.Engine.Tests/Program.cs` & `tests/csharp/CMakeLists.txt` (modified — actions, headless replay, live batch/replay/timing tests)
- `tests/tools/project_cli/project_cli_tests.cpp` (modified — CLI replay/timing arg tests)
- `docs/architecture/module_boundaries.md` & `docs/specs/README.md` (post-implementation sync)

No changes to `Atlantis::RuntimeHost`, `atlantis_runtime.exe`, `RHI`, `VulkanBackend`, `Renderer`, `RenderGraph`, `World`, `Connection`, `Remote`, `Cli`, `Authoring`, `Atlantis.Gameplay`, or `Atlantis.Editor`.

## Sequencing & Dependencies

1. M1 lands first so native v1.1 batched C ABI is built and verified before managed bindings call it.
2. M2 implements the managed APIs and tests them against M1.
3. M3 upgrades `templates/blank_csharp/` and `atlantis_project`.
4. M4 executes full unit, boundary, relocated replay E2E, Vulkan Validation Layers, and applicable performance-gate checks.

## Verification Checklist

- [ ] Native C11 & batched C ABI v1.1 (R1): `ctest -R runtime_capi` passes C11 v1.1 header check, 5-entity batch round-trip, and atomic partial-failure refusal with Vulkan Validation Layers clean.
- [ ] Managed unit, actions, headless replay & live Vulkan replay/timing tests (R1–R5): `ctest -L csharp` passes 100%, including `csharp: rules`, zero-P/Invoke `GameLogic` audit, bit-identical headless replay, live batch/record/playback equivalence, `OnUpdate` exception line-number teardown, and `atlantis.game_timing/1` verification.
- [ ] Project CLI tests (R4): `ctest -R "project_cli|project_model"` passes 100%.
- [ ] Relocated SDK E2E replay proof: Relocated `atlantis_project create` + `atlantis_project test --replay <file> --json` exits `0` with `"ok":true` and Vulkan Validation Layers clean.
- [ ] Performance gate: Run `atlantis_runtime --gate --applies` (and Release `--gate --json` if matched; `verdict: pass`).

## Rollback Plan

Revert the implementation PR commit; `atlantis_runtime_capi` v1.1 and `IGameModule.OnUpdate` are purely additive, and `src/runtime/src/` (`Atlantis::RuntimeHost`) is untouched.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas; all listed checks must pass before opening the implementation PR.
