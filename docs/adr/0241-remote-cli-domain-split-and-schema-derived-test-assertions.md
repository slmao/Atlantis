# ADR 0241: Domain Translation-Unit Split for `Atlantis Remote` / `Atlantis CLI` and Schema-Derived Test Assertions

- **Status:** Proposed
- **Date:** 2026-12-15
- **Deciders:** slmao
- **Acceptance:** pending
- **Related Spec:** [Spec 0200](../specs/0200-remote-cli-domain-split-and-schema-test-health.md) (`Draft`)
- **Related ADR(s):**
  - Preserves [ADR-0105](0105-runtime-connection-and-cli-client.md) (`Atlantis CLI` links `Atlantis::Connection` only; no Runtime/ECS/GPU headers)
  - Preserves [ADR-0106](0106-attachable-runtime-transport-and-control.md) (`atlantis.remote/1` wire format, C++/C# conformance, and `Atlantis Remote` `Atlantis::Connection`-only boundary remain unchanged)
  - Preserves [ADR-0130](0130-authoring-access-interface-and-module-boundary.md) and [ADR-0143](0143-shared-cooked-asset-catalog-queries.md) (`AuthoringConnection` and `AssetConnection` semantics unchanged)
  - Clarifies [ADR-0115](0115-rhi-instrumentation-boundary.md) D5 test verification (`instrumentation_layout_tests.cpp` verifies `debugName` + optional `AllocationLimit* allocation` trailing diagnostic/budget layout across build configurations)

Record one decision and its rationale. Follow the
[ADR lifecycle](README.md); keep approval discussion and execution evidence in
PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

- On `origin/main` (`55804111`), the C# SDK (`src/csharp/Atlantis.Gameplay/Remote/`) already splits its wire codecs cleanly by domain, whereas C++ `Atlantis Remote` and `Atlantis CLI` remain concentrated in three monolithic translation units: `src/cli/src/command_layer.cpp` (**4,012 lines**), `src/remote/src/codec.cpp` (**4,009 lines**), and `src/remote/src/remote_client.cpp` (**2,107 lines**).
- Simultaneously, a full non-GPU CTest sweep (`2,280` tests) reveals **11 pre-existing test failures** on `origin/main` caused by fragile hardcoded assertions drifting behind legitimate feature additions:
  - 8 tests hardcode old `worldSchema()` / `sceneSchema()` leaf, field, or type counts (`24` vs `32` total leaves, `11` vs `19` `Camera` leaves, `2` vs `3` `Renderable` fields, and a literal `schema list` string missing `CameraDepthOfField` / `CameraShadowGrade`).
  - 2 RHI tests (`instrumentation_layout_tests.cpp`) assert `debugName` is the last field and old `sizeof` values from before `AllocationLimit* allocation = nullptr` was appended to 5 `CreateParams` structs.
  - 1 Renderer test (`cofactor_normal_tests.cpp`) searches production `.slang` files for inline expressions that commit `77eb1a9b` refactored into `shaders/common/pbr_surface.slang`.

## Decision

1. **D1 — Partition `Atlantis Remote` and `Atlantis CLI` C++ Implementations Into Domain Translation Units With <= 1,400-Line Ceilings.**
   - Split `src/remote/src/codec.cpp` into 5 domain `.cpp` files (`codec_common.cpp`, `codec_assets.cpp`, `codec_control.cpp`, `codec_viewport.cpp`, `codec_authoring.cpp`) plus private `codec_detail.h`.
   - Split `src/remote/src/remote_client.cpp` into 3 domain `.cpp` files (`remote_client.cpp`, `remote_client_control.cpp`, `remote_client_authoring.cpp`) plus private `remote_client_detail.h`.
   - Split `src/cli/src/command_layer.cpp` into 5 domain `.cpp` files (`command_layer.cpp`, `command_layer_world.cpp`, `command_layer_runtime.cpp`, `command_layer_scene.cpp`, `command_layer_asset.cpp`) plus private `command_layer_detail.h`.
   - Enforce `<= 1,400` lines per `.cpp` file under `src/remote/src/` and `src/cli/src/` inside `tests/remote/remote_boundary_tests.cpp` and `tests/cli/cli_boundary_tests.cpp`.
   - Preserve every public header, module link closure, and `atlantis.remote/1` wire byte unchanged.

2. **D2 — Schema-Consuming Tests Must Derive Total Counts From `worldSchema()` / `sceneSchema()`, Not Magic Literals.**
   - Update all 8 schema-drift tests across `tests/connection/`, `tests/cli/`, `tests/gameplay_sdk/`, `tests/remote/`, and `tests/csharp/Atlantis.Gameplay.Tests/` to derive expected leaf counts, field counts, and `"schema list"` lines from the live schema descriptor while asserting presence of core canonical types/fields.
   - Future schema additions (`Camera`, `Renderable`, `Light`, etc.) will automatically stay green in schema-consumer tests without weakening round-trip or batch-read guarantees.

3. **D3 — Align RHI Layout and PBR Shader-Equivalence Tests With Current Production Contracts Without Unnecessary API Churn.**
   - Update `tests/rhi/instrumentation_layout_tests.cpp` to verify that `debugName` and optional `AllocationLimit* allocation` remain trailing non-identity members with build-configuration-invariant sizes across profiling OFF/ON/TRACY, without reordering `src/rhi/include/atlantis/rhi/types.h` fields.
   - Update `tests/renderer/cofactor_normal_tests.cpp` to verify both `shaders/common/pbr_surface.slang`'s canonical expressions and each production PBR shader's call to `evaluatePbrNormal` / `evaluatePbrFactors`.

4. **D4 — Defer Protocol Codegen and `RuntimeControl` Interface Splitting to Future Specs.**
   - Keep `atlantis.remote/1` and `RuntimeControl` binary/source compatible in this spec; protocol IDL codegen and `RuntimeControl` decomposition remain explicit future work.

## Consequences

### Positive

- Cuts maximum translation-unit size in `src/remote/src/` and `src/cli/src/` from `4,012` lines to `<= 1,400` lines (-65%+), improving incremental compile times and review clarity.
- Restores the full non-GPU CTest suite (`2,280+` tests across C++ and C#) to **100% green** and prevents future schema additions from breaking 8 unrelated consumer tests.
- Zero wire-protocol, public-API, or module-boundary churn.

### Negative / Trade-offs

- Adds 3 module-private helper headers (`codec_detail.h`, `remote_client_detail.h`, `command_layer_detail.h`) and 10 new `.cpp` files registered in `src/remote/CMakeLists.txt` and `src/cli/CMakeLists.txt`.
- Schema-consumer tests no longer fail merely because a new field was legitimately added to `Camera` or `Renderable`; schema-definition tests in `tests/world/` and `tests/asset_system/` remain the authoritative place to pin individual component schemas.

## Alternatives Considered

1. **Bump magic literals (`24 → 32`, `11 → 19`, `2 → 3`) in the 8 schema tests:** Rejected. Repeating the same brittle pattern guarantees all 8 tests break again on the very next camera or renderable property addition.
2. **Reorder `AllocationLimit* allocation` before `debugName` in `src/rhi/include/atlantis/rhi/types.h`:** Rejected. Reordering public struct fields risks breaking C++20 designated initializers across tests and runtime code for zero behavioral benefit.
3. **Introduce a cross-language `atlantis.remote/1` IDL code generator now:** Rejected as out of scope for this maintainability/test-health milestone; clean domain TUs are a prerequisite either way.
