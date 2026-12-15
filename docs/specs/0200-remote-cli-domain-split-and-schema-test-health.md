# Spec 0200 — Remote/CLI Domain Translation-Unit Split and Schema/Drift Test Health Restoration

- **Status:** Draft
- **Author:** Antigravity, at the maintainer's direction (2026-12-15)
- **Created:** 2026-12-15
- **Related Plan(s):** [Plan 0200](../plans/0200-remote-cli-domain-split-and-schema-test-health.md)
- **Approval:** pending
- **Related ADR(s):** [ADR 0241](../adr/0241-remote-cli-domain-split-and-schema-derived-test-assertions.md) (`Proposed`)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
State each requirement once; link ADR rationale and map verification to the
requirements rather than adding duplicate acceptance or review-decision lists.
Keep implementation code, diffs, review transcripts, and execution logs in PRs.

## Summary

Complete Atlantis's 6-part architectural cleanup by (1) decomposing the monolithic C++ protocol and CLI translation units (`src/remote/src/codec.cpp` at 4,009 lines, `src/remote/src/remote_client.cpp` at 2,107 lines, and `src/cli/src/command_layer.cpp` at 4,012 lines) into domain-scoped `.cpp` units mirroring the already-modular C# SDK layout, with automated file-size ceilings enforced by existing boundary test suites, and (2) eliminating all **11** pre-existing hardcoded schema, RHI layout, and shader-refactor drift failures on `origin/main` so the entire non-GPU CTest suite (`2,280+` tests across C++ and C#) returns to **100% green** with zero wire-protocol or public-API changes.

## Motivation / Problem Statement

Measured on `origin/main` (`55804111`):

1. **Monolithic C++ Remote & CLI translation units:**
   - While the C# SDK (`src/csharp/Atlantis.Gameplay/Remote/`) already splits its wire codec by domain (`Codec.cs`, `AssetCodec.cs`, `AuthoringCodec.cs`, `ViewportVisibilityCodec.cs`, `OverlayCodec.cs`, `AlignmentCodec.cs`, `ViewportPlaytestCodec.cs`), the C++ side still packs every domain into three giant translation units:
     - `src/cli/src/command_layer.cpp`: **4,012 lines** (mixing world queries/commands, runtime control/diagnostics/viewport/RenderDoc, scene authoring, and asset commands in one TU).
     - `src/remote/src/codec.cpp`: **4,009 lines** (mixing primitive/world codec, asset codec, runtime control/diagnostic codec, viewport/alignment/playtest codec, and authoring codec in one TU).
     - `src/remote/src/remote_client.cpp`: **2,107 lines** (mixing core RPC transport + `RuntimeConnection` + `AssetConnection`, `RuntimeControl`, and `AuthoringConnection` in one TU).
   - Editing any single protocol domain forces multi-thousand-line recompiles and high-conflict reviews across unrelated domains.
2. **11 pre-existing hardcoded drift failures on `origin/main` (2,267/2,280 passing):**
   - **8 Schema-evolution drift failures** caused by hardcoding old field/leaf/type counts instead of deriving from `worldSchema()` / `sceneSchema()`:
     - `tests/connection/connection_text_tests.cpp` (`leaves == 24`, actual `32` after `Camera` and `Renderable` extensions).
     - `tests/cli/cli_command_tests.cpp` & `tests/cli/cli_tree_tests.cpp` (hardcoded `schema list` literal omitting `CameraDepthOfField`, `DepthOfFieldSwitch`, `CameraShadowGrade`, `ShadowGradeSwitch`).
     - `tests/cli/cli_scene_tests.cpp` & `tests/remote/remote_authoring_tests.cpp` (hardcoded `Renderable` field count `== 2`, actual `3` after `planarReflection`).
     - `tests/gameplay_sdk/reflective_tests.cpp`, `tests/gameplay_sdk/typed_tests.cpp`, and `tests/csharp/Atlantis.Gameplay.Tests/LiveReflectiveSuite.cs` (hardcoded `Camera` leaf count `== 11`, actual `19`).
   - **2 RHI creation-params layout drift failures** in `tests/rhi/instrumentation_layout_tests.cpp` (written before `AllocationLimit* allocation = nullptr` was appended after `debugName` on 5 `CreateParams` structs in `src/rhi/include/atlantis/rhi/types.h`).
   - **1 PBR shader-refactor string-search drift failure** in `tests/renderer/cofactor_normal_tests.cpp` (written before commit `77eb1a9b` extracted `evaluatePbrNormal` / `evaluatePbrFactors` into `shaders/common/pbr_surface.slang`).

## Goals

- Split `src/remote/src/codec.cpp` (4,009 lines) and `src/remote/src/remote_client.cpp` (2,107 lines) into domain-scoped translation units so every `src/remote/src/*.cpp` file is **<= 1,400 lines**.
- Split `src/cli/src/command_layer.cpp` (4,012 lines) into domain-scoped translation units so every `src/cli/src/*.cpp` file is **<= 1,400 lines**.
- Enforce those file-size ceilings automatically in `tests/remote/remote_boundary_tests.cpp` and `tests/cli/cli_boundary_tests.cpp`.
- Replace hardcoded schema-count literals in all 8 schema-drift tests with schema-derived assertions (verifying both exact schema alignment and core required fields/types), align `instrumentation_layout_tests.cpp` with the current `AllocationLimit*` trailing-metadata layout across build configurations, and align `cofactor_normal_tests.cpp` with `shaders/common/pbr_surface.slang`.
- Achieve **100% pass rate** across all non-GPU CTest targets (`ctest -LE gpu`), zero wire-protocol (`atlantis.remote/1`) changes, and zero module-boundary widening.

## Non-Goals

- **Changing `atlantis.remote/1` wire format, adding/removing RPC methods, or modifying C++ / C# public APIs.**
- **Introducing a new IDL / codegen pipeline for `atlantis.remote/1` DTOs and codecs** — protocol code generation is a separate future spec once domain boundaries are cleanly factored.
- **Splitting `RuntimeControl`'s C++ virtual interface (`runtime_control.h`) across multiple public interfaces** — keeps C++/C#/CLI/MCP/Editor public interfaces 100% binary and source compatible.
- **Reordering `src/rhi/include/atlantis/rhi/types.h` fields** — changing member order in `CreateParams` structs would risk breaking existing C++20 designated initializers across the repository; `instrumentation_layout_tests.cpp` should verify the real current struct contract.

## Requirements

### Functional

- **R1 — Domain Translation-Unit Split of `Atlantis Remote` (`src/remote/src/`):**
  - Retire monolithic `src/remote/src/codec.cpp` (4,009 lines) into 5 domain translation units + one private shared helper header (`src/remote/src/codec_detail.h`), leaving `src/remote/src/codec.h` declarations unchanged:
    - `codec_common.cpp` (primitives, errors, `PropertyValue`/`PropertyAddress`/`Command`/`Event`/`Failure`/`Ticket`/`Filter`, `ok`/`err`, `OwnedSchema`/`encodeSchema`),
    - `codec_assets.cpp` (asset summaries/details, import/texture-import/rebuild/removal/material/static-group types & errors),
    - `codec_control.cpp` (`ControlError`, `RuntimeStatus`, `StepRequest`, `FrameData`/`FrameReport`, `RenderDocCapture*`, `DiagnosticBatch`, directional-shadow/glass/normal-roughness/metallic-environment/material/RenderLook diagnostics),
    - `codec_viewport.cpp` (`ViewportOverlay`, `ViewportCamera`, `Playtest*`, `ViewportPolicy`/`Visibility`/`Pick`/`Rectangle*`/`MaterialBindingPick*`, `AlignmentFaces*`, `Ray`/`RayHit`, `ViewportNavigation*`),
    - `codec_authoring.cpp` (`AuthoringConnection` addresses, commands, events, failures, document state, apply records/receipts, recovery, save-as, prefabs).
  - Split `src/remote/src/remote_client.cpp` (2,107 lines) into 3 domain translation units sharing one private header (`src/remote/src/remote_client_detail.h`), preserving `atlantis::remote::RemoteClient` public API unchanged:
    - `remote_client.cpp` (connection lifecycle, RPC transport, `RuntimeConnection` & `AssetConnection`),
    - `remote_client_control.cpp` (`RuntimeControl` methods),
    - `remote_client_authoring.cpp` (`AuthoringConnection` methods).
  - Update `src/remote/CMakeLists.txt` target source lists (`atlantis_remote_wire`, `atlantis_remote_client`) with zero change to link dependencies (`Atlantis::Connection` + `ws2_32` on Windows only).
  - Every `src/remote/src/*.cpp` file must be **<= 1,400 lines** (enforced in `tests/remote/remote_boundary_tests.cpp`).

- **R2 — Domain Translation-Unit Split of `Atlantis CLI` (`src/cli/src/`):**
  - Split `src/cli/src/command_layer.cpp` (4,012 lines) into 5 domain translation units sharing one private header (`src/cli/src/command_layer_detail.h`), preserving `atlantis::cli::CommandLayer` public API and CLI text/JSON output byte-for-byte unchanged:
    - `command_layer.cpp` (core `CommandLayer` lifecycle, top-level dispatch, shared formatting/parsing helpers),
    - `command_layer_world.cpp` (`schema`, `entity`, `get`/`set`/`add`/`remove`, `tx`, `events`, `watch`),
    - `command_layer_runtime.cpp` (`runtime` control, step/capture, camera, raycast, overlay, diagnostics, playtest, visibility, renderdoc),
    - `command_layer_scene.cpp` (`scene` authoring commands: open/close/status/tree/get/set/create/destroy/reparent/reorder/apply/save/undo/redo/recovery/prefab/save-as/environment),
    - `command_layer_asset.cpp` (`asset` catalog/scan/preview/import/texture/material/rebuild/rename/move/remove/static-group commands).
  - Update `src/cli/CMakeLists.txt` (`atlantis_cli`) with zero change to link dependencies (`Atlantis::Connection` only).
  - Every `src/cli/src/*.cpp` file must be **<= 1,400 lines** (enforced in `tests/cli/cli_boundary_tests.cpp`).

- **R3 — Schema-Derived Assertions Replacing Hardcoded Drift Tests (8 Tests):**
  - Update the 8 failing schema tests so their total leaf/field/type expectations are computed directly from `worldSchema()` / `sceneSchema()` (C++) or `world.Schema` (C#), while keeping explicit assertions on canonical core fields/types so schema coverage is preserved or strengthened:
    - `tests/connection/connection_text_tests.cpp`
    - `tests/cli/cli_command_tests.cpp`
    - `tests/cli/cli_tree_tests.cpp`
    - `tests/cli/cli_scene_tests.cpp`
    - `tests/gameplay_sdk/reflective_tests.cpp`
    - `tests/gameplay_sdk/typed_tests.cpp`
    - `tests/remote/remote_authoring_tests.cpp`
    - `tests/csharp/Atlantis.Gameplay.Tests/LiveReflectiveSuite.cs`

- **R4 — RHI Layout & Shared PBR Shader Test Health Restoration (3 Tests):**
  - Update `tests/rhi/instrumentation_layout_tests.cpp` to assert the real post-`AllocationLimit*` trailing-metadata contract (`debugName` followed only by optional `AllocationLimit* allocation` on the 5 budget-tracked `CreateParams` structs; `debugName` strictly last on the remaining structs) and exact configuration-invariant `sizeof` values across profiling OFF/ON/TRACY.
  - Update `tests/renderer/cofactor_normal_tests.cpp` to verify that `shaders/common/pbr_surface.slang` contains the canonical normal-mapping and roughness-clamping expressions matching `normal_roughness_diagnostic`, AND that each production PBR shader (`pbr_direct_lit*`, `pbr_ibl*`) invokes `evaluatePbrNormal` / `evaluatePbrFactors` with the exact inputs.

- **R5 — Byte-Identical Wire Conformance & 100% Non-GPU CTest Pass:**
  - `csharp: codec`, `csharp: live.*`, `atlantis_remote_tests`, `atlantis_cli_tests`, `atlantis_cli_e2e_tests`, `atlantis_connection_tests`, `atlantis_gameplay_sdk_tests`, `atlantis_rhi_tests`, `atlantis_renderer_tests`, and `atlantis_shader_system_tests` all pass 100% (`0` failures across the full `ctest -LE gpu` suite).

### Non-functional

- **Build & Maintainability:** Peak source file size in `src/remote/src/` and `src/cli/src/` drops from **4,012 lines** to **<= 1,400 lines** (-65%+), improving incremental rebuild speed and review isolation.
- **Portability:** Pure C++20 and C# (.NET 10); identical behavior on Windows and Android builds (note: `atlantis_cli_app` stays Windows-only as in `src/cli/CMakeLists.txt`).
- **Performance:** Zero runtime or wire-format overhead; `atlantis_runtime --gate --applies` is unaffected (no rendering/Vulkan/shader runtime code changes).

## Proposed Design

1. **Private Domain Headers (`codec_detail.h`, `remote_client_detail.h`, `command_layer_detail.h`):**
   - Place shared internal JSON/formatting helpers used across split `.cpp` files into module-private headers under `src/remote/src/` and `src/cli/src/` (never under `include/`).
   - Keep `codec.h`, `remote_client.h`, and `command_layer.h` public/module interfaces untouched so zero caller outside `src/remote/` or `src/cli/` requires changes.
2. **Schema-Derived Test Helpers:**
   - In C++ tests, use existing `atlantis::world::access::worldSchema()` / `atlantis::connection::authoring::sceneSchema()` and `leavesOf(...)` to compute expected leaf counts, field counts, and `"schema list"` formatting dynamically, paired with explicit checks for canonical core types (`Transform`, `Camera`, `Light`, `Renderable`, `WorldMatrix`) and fields (`meshAsset`, `materialAsset`, `fovYRadians`, `fog.density`, etc.).
   - In C# `LiveReflectiveSuite.cs`, compute `Camera`'s expected expanded leaf count from `world.Schema` while asserting core leaf paths are present.
3. **File-Size Boundary Guards:**
   - Extend `tests/remote/remote_boundary_tests.cpp` and `tests/cli/cli_boundary_tests.cpp` (which already scan `src/remote/` and `src/cli/` sources) with a check that every `.cpp` file under `src/remote/src/` and `src/cli/src/` has **<= 1,400 lines** and that monolithic `codec.cpp` stays retired.

## Architectural Impact

Yes — establishes domain translation-unit partitioning and file-size governance for `Atlantis Remote` and `Atlantis CLI`, and establishes the schema-derived assertion rule for schema-consuming tests across C++ and C#. Recorded in [ADR 0241](../adr/0241-remote-cli-domain-split-and-schema-derived-test-assertions.md) (`Proposed`).

## Alternatives Considered

See [ADR 0241](../adr/0241-remote-cli-domain-split-and-schema-derived-test-assertions.md#alternatives-considered):
- Building a full cross-language IDL code generator for `atlantis.remote/1` in this spec — rejected as excessive scope for a refactor/health PR; clean domain TUs are a prerequisite regardless.
- Updating the 8 schema tests by bumping hardcoded constants (`24 → 32`, `11 → 19`, `2 → 3`) — rejected because the next camera/material/renderable field addition would immediately break all 8 tests again.
- Reordering `debugName` after `allocation` in `src/rhi/include/atlantis/rhi/types.h` — rejected to avoid churning existing C++20 designated initializers across the entire engine.

## Testing & Verification Plan

- **Remote & CLI unit + boundary + e2e tests:** `atlantis_remote_tests`, `atlantis_cli_tests`, `atlantis_cli_e2e_tests`, `remote_boundary_tests`, `cli_boundary_tests`.
- **C++ & C# SDK / Conformance tests:** `atlantis_connection_tests`, `atlantis_gameplay_sdk_tests`, `csharp: codec`, `csharp: generated`, `csharp: live.*` (including `csharp: live.reflective`).
- **RHI & Renderer unit tests:** `atlantis_rhi_tests` (specifically `instrumentation_layout_tests.cpp`), `atlantis_renderer_tests` (specifically `cofactor_normal_tests.cpp`).
- **Full non-GPU CTest regression:** `ctest --test-dir build-editor -C Debug -LE gpu --output-on-failure` — verify **100% pass** (0 failures out of 2,280+ tests).

## Risks & Open Questions

- **Hidden internal helper coupling inside `codec.cpp` and `command_layer.cpp`:** Anonymous-namespace helpers shared across domains will be promoted cleanly into private `codec_detail.h` / `command_layer_detail.h` under `atlantis::remote::codec::detail` / `atlantis::cli::detail` without polluting public headers.
- **`catalog_fragment_tests` parallel temp-dir flake:** During the `--parallel 8` baseline scan, `#1912` failed once under parallel load and passed `47/47` standalone; verify whether `Scratch` uses a unique directory per process/test and ensure full `ctest -LE gpu` runs reliably clean.
- **No open design questions remain** beyond joint human approval of Spec 0200, ADR 0241, and Plan 0200 (J1–J5).

## Out of Scope / Future Work

- Cross-language `atlantis.remote/1` protocol IDL / code generation extending `atlantis_sdk_codegen` to generate C++ and C# codec/DTO boilerplate from one schema definition.
- Splitting `RuntimeControl` (26 virtual methods) into domain sub-interfaces (`ViewportControl`, `DiagnosticsControl`, `PlaytestControl`, `LifecycleControl`) in a future protocol v2 / SDK v2 spec.
