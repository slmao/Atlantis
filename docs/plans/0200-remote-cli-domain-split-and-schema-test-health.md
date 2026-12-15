# Plan 0200 — Remote/CLI Domain Translation-Unit Split and Schema/Drift Test Health Restoration

- **Spec:** [Spec 0200](../specs/0200-remote-cli-domain-split-and-schema-test-health.md)
- **Status:** Draft
- **Author:** Antigravity, at the maintainer's direction (2026-12-15)
- **Joint Human Review:** pending

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Describe ordered changes, file scope, and verification. Keep complete source
files, function implementations, candidate diffs, and exhaustive test inventories
in code/PRs; use small pseudocode or normative layouts only to resolve ambiguity.
Link Spec requirements and ADR decisions instead of restating them.

## Objective

Implement [Spec 0200](../specs/0200-remote-cli-domain-split-and-schema-test-health.md) R1–R5 and [ADR 0241](../adr/0241-remote-cli-domain-split-and-schema-derived-test-assertions.md) D1–D4 across four ordered milestones: split `src/remote/src/codec.cpp` and `src/remote/src/remote_client.cpp` into bounded domain translation units; split `src/cli/src/command_layer.cpp` into bounded domain translation units with automated size guards in both boundary test suites; update all 11 pre-existing schema, RHI layout, and PBR shader-equivalence drift tests; and verify a clean 100% pass across all non-GPU CTest suites (`ctest -LE gpu`).

## Joint Review Decisions (J1–J5)

- **J1 — `Atlantis Remote` Domain TU Split (`<= 1,400` lines/TU) (R1, ADR 0241 D1):** Retire `src/remote/src/codec.cpp` into `codec_{common,assets,control,viewport,authoring}.cpp` + private `codec_detail.h`, and split `src/remote/src/remote_client.cpp` into `remote_client{,_control,_authoring}.cpp` + private `remote_client_detail.h`, preserving `codec.h`, public headers, link dependencies, and byte-identical `atlantis.remote/1` wire output.
- **J2 — `Atlantis CLI` Domain TU Split (`<= 1,400` lines/TU) (R2, ADR 0241 D1):** Split `src/cli/src/command_layer.cpp` into `command_layer{,_world,_runtime,_scene,_asset}.cpp` + private `command_layer_detail.h`, preserving `command_layer.h`, `Atlantis::Connection`-only linking, and exact CLI text/JSON output.
- **J3 — Automated File-Size Guards in Boundary Tests (R1, R2, ADR 0241 D1):** Enforce `<= 1,400` lines per `.cpp` file under `src/remote/src/` and `src/cli/src/` (and retirement of `codec.cpp`) inside `tests/remote/remote_boundary_tests.cpp` and `tests/cli/cli_boundary_tests.cpp`.
- **J4 — Schema-Derived Assertions for All 8 Schema-Drift Tests (R3, ADR 0241 D2):** Replace magic total leaf/field/type literals in `connection_text_tests.cpp`, `cli_command_tests.cpp`, `cli_tree_tests.cpp`, `cli_scene_tests.cpp`, `reflective_tests.cpp`, `typed_tests.cpp`, `remote_authoring_tests.cpp`, and `LiveReflectiveSuite.cs` with dynamic derivation from `worldSchema()` / `sceneSchema()` / `world.Schema` plus explicit core-field/type checks.
- **J5 — RHI Layout & PBR Shader-Equivalence Test Alignment (R4, R5, ADR 0241 D3):** Align `tests/rhi/instrumentation_layout_tests.cpp` with the current `AllocationLimit*` trailing-metadata layout (no `types.h` field reordering) and align `tests/renderer/cofactor_normal_tests.cpp` with `shaders/common/pbr_surface.slang` + production shader calls; verify **100%** pass across `ctest -LE gpu`.

## Milestones / Task Breakdown

1. **M0 — Joint Design Review.**
   - Review Spec 0200, ADR 0241, and Plan 0200 together and resolve J1–J5 in one decision. Implementation starts from `main` after ADR 0241 is `Accepted` and the design PR is merged.

2. **M1 — `Atlantis Remote` Domain TU Split & Boundary Guard (R1; ADR 0241 D1).**
   - Extract shared internal JSON/helper utilities from `src/remote/src/codec.cpp` into `src/remote/src/codec_detail.h`.
   - Split `codec.cpp` into `codec_common.cpp`, `codec_assets.cpp`, `codec_control.cpp`, `codec_viewport.cpp`, and `codec_authoring.cpp`, and delete `codec.cpp`.
   - Extract shared `RemoteClient` internal state/RPC declarations into `src/remote/src/remote_client_detail.h` and split `remote_client.cpp` into `remote_client.cpp`, `remote_client_control.cpp`, and `remote_client_authoring.cpp`.
   - Update `src/remote/CMakeLists.txt` and add the `<= 1,400`-line & retired-`codec.cpp` guard to `tests/remote/remote_boundary_tests.cpp`.
   - Build and run `atlantis_remote_tests`, `csharp: codec`, and `csharp: live.*`.

3. **M2 — `Atlantis CLI` Domain TU Split & Boundary Guard (R2; ADR 0241 D1).**
   - Extract shared internal `CommandLayer` formatting/parsing helpers into `src/cli/src/command_layer_detail.h`.
   - Split `src/cli/src/command_layer.cpp` into `command_layer.cpp`, `command_layer_world.cpp`, `command_layer_runtime.cpp`, `command_layer_scene.cpp`, and `command_layer_asset.cpp`.
   - Update `src/cli/CMakeLists.txt` and add the `<= 1,400`-line guard to `tests/cli/cli_boundary_tests.cpp`.
   - Build and run `atlantis_cli_tests`, `atlantis_cli_app`, and `atlantis_cli_e2e_tests`.

4. **M3 — Restore All 11 Pre-Existing Schema, RHI Layout, and Shader Drift Tests (R3, R4; ADR 0241 D2, D3).**
   - Update the 8 schema-drift tests to derive totals dynamically from `worldSchema()` / `sceneSchema()` / `world.Schema` while asserting core fields/types:
     - `tests/connection/connection_text_tests.cpp`
     - `tests/cli/cli_command_tests.cpp`
     - `tests/cli/cli_tree_tests.cpp`
     - `tests/cli/cli_scene_tests.cpp`
     - `tests/gameplay_sdk/reflective_tests.cpp`
     - `tests/gameplay_sdk/typed_tests.cpp`
     - `tests/remote/remote_authoring_tests.cpp`
     - `tests/csharp/Atlantis.Gameplay.Tests/LiveReflectiveSuite.cs`
   - Update `tests/rhi/instrumentation_layout_tests.cpp` to verify trailing `debugName` + optional `AllocationLimit* allocation` placement and current build-configuration-invariant `sizeof` values.
   - Update `tests/renderer/cofactor_normal_tests.cpp` to verify `shaders/common/pbr_surface.slang` expressions and production PBR shader calls (`evaluatePbrNormal`, `evaluatePbrFactors`).
   - Check `tests/tools/asset_cooker/catalog_fragment_tests.cpp` scratch directory uniqueness under parallel CTest execution and fix if parallel collision exists.

5. **M4 — Full Non-GPU CTest & Conformance Verification (R5).**
   - Clean-build all non-GPU test executables (including `atlantis_shader_system_tests`, `atlantis_remote_tests`, `atlantis_cli_tests`, `atlantis_connection_tests`, `atlantis_gameplay_sdk_tests`, `atlantis_rhi_tests`, `atlantis_renderer_tests`, `atlantis_csharp_tests`, `atlantis_editor_app_tests`).
   - Run full `ctest --test-dir build-editor -C Debug -LE gpu --output-on-failure` and confirm **100% pass (0 failures)**, including all C++/C# wire conformance tests and boundary tests.

## Files / Modules Touched (expected)

- **Atlantis Remote (`src/remote/`):**
  - `CMakeLists.txt`
  - `src/codec.cpp` (removed)
  - `src/codec_detail.h` (new)
  - `src/codec_common.cpp` (new)
  - `src/codec_assets.cpp` (new)
  - `src/codec_control.cpp` (new)
  - `src/codec_viewport.cpp` (new)
  - `src/codec_authoring.cpp` (new)
  - `src/remote_client_detail.h` (new)
  - `src/remote_client.cpp` (slimmed)
  - `src/remote_client_control.cpp` (new)
  - `src/remote_client_authoring.cpp` (new)
- **Atlantis CLI (`src/cli/`):**
  - `CMakeLists.txt`
  - `src/command_layer_detail.h` (new)
  - `src/command_layer.cpp` (slimmed)
  - `src/command_layer_world.cpp` (new)
  - `src/command_layer_runtime.cpp` (new)
  - `src/command_layer_scene.cpp` (new)
  - `src/command_layer_asset.cpp` (new)
- **Tests:**
  - `tests/remote/remote_boundary_tests.cpp`
  - `tests/remote/remote_authoring_tests.cpp`
  - `tests/cli/cli_boundary_tests.cpp`
  - `tests/cli/cli_command_tests.cpp`
  - `tests/cli/cli_tree_tests.cpp`
  - `tests/cli/cli_scene_tests.cpp`
  - `tests/connection/connection_text_tests.cpp`
  - `tests/gameplay_sdk/reflective_tests.cpp`
  - `tests/gameplay_sdk/typed_tests.cpp`
  - `tests/csharp/Atlantis.Gameplay.Tests/LiveReflectiveSuite.cs`
  - `tests/rhi/instrumentation_layout_tests.cpp`
  - `tests/renderer/cofactor_normal_tests.cpp`
  - `tests/tools/asset_cooker/catalog_fragment_tests.cpp` (only if parallel scratch-path collision is confirmed)

## Sequencing & Dependencies

1. **M0** (Joint Review & merge) gates all code changes.
2. **M1** (`Atlantis Remote` split) and **M2** (`Atlantis CLI` split) are independent and each verified against its own boundary/unit/conformance suite immediately.
3. **M3** (11 drift test fixes) lands cleanly on top of M1/M2 so all suites are exercised together.
4. **M4** runs the full 2,280+ non-GPU CTest suite end-to-end to prove 100% green.

## Verification Checklist

- [ ] **Remote split & boundary (R1):** Every `src/remote/src/*.cpp` <= 1,400 lines; `codec.cpp` retired; `remote_boundary_tests`, `atlantis_remote_tests`, `csharp: codec`, and `csharp: live.*` pass 100%.
- [ ] **CLI split & boundary (R2):** Every `src/cli/src/*.cpp` <= 1,400 lines; `cli_boundary_tests`, `atlantis_cli_tests`, and `atlantis_cli_e2e_tests` pass 100%.
- [ ] **Schema drift tests (R3):** All 8 updated C++ and C# schema tests pass with dynamic schema-derived counts + core field/type assertions.
- [ ] **RHI layout & PBR shader tests (R4):** `atlantis_rhi_tests` (including `instrumentation_layout_tests.cpp`) and `atlantis_renderer_tests` (including `cofactor_normal_tests.cpp`) pass 100%.
- [ ] **Full non-GPU CTest suite (R5):** `ctest --test-dir build-editor -C Debug -LE gpu --output-on-failure` passes **100% (0 failures)**.
- [ ] **GPU / Performance gate:** N/A (zero rendering, Vulkan, shader binary, or runtime hot-path changes).

## Rollback Plan

Revert the single implementation PR. Because no wire format, public header, shader binary, or asset schema changes, rollback is a clean git revert with zero migration cost.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md).
Deltas specific to this plan: GPU image-regression and Bistro performance gate are N/A because all changes are strictly internal Remote/CLI translation-unit refactors and non-GPU unit/conformance tests; full `ctest -LE gpu` (100% pass) is mandatory.
