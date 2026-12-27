# ADR 0378: Jolt Physics 3D Module Boundary, Standalone C ABI v1.33 & Linux Stage 1 Dependency Amendment

- **Status:** Accepted
- **Date:** 2026-12-28
- **Deciders:** slmao
- **Acceptance:** Accepted by human reviewer (slmao, 2026-12-28, merged [PR #771](https://github.com/slmao/Atlantis/pull/771))
- **Related Spec:** [Spec 0344](../specs/0344-physics3d-jolt-p0-foundation.md)
- **Related Plan:** [Plan 0344](../plans/0344-physics3d-jolt-p0-foundation.md)
- **Amends / Partially Supersedes:** [ADR 0361](0361-linux-headless-platform-policy-and-wsi-free-runtime.md) (D5 zero-new-dependency clause narrowly amended for Jolt CPU static library only); coexists with [ADR 0249](0249-component-source-generator-and-deterministic-physics-boundary.md) and [ADR 0262](0262-builtin-scene-physics-components-and-transform-sync.md)

Record one directional architecture decision set and its rationale. Follow the [ADR lifecycle](README.md); keep approval discussion and execution evidence in PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

Atlantis's existing physics layer ([ADR 0249](0249-component-source-generator-and-deterministic-physics-boundary.md), [ADR 0262](0262-builtin-scene-physics-components-and-transform-sync.md)) is pure-managed static AABB collision plus a kinematic capsule controller in `Atlantis.Engine`. Moving to general 3D rigid-body simulation requires introducing a third-party native physics kernel while respecting five existing repository invariants:

1. **Strict module isolation** (`AGENTS.md`): rendering, RHI, Platform, World, and AssetSystem must not be polluted by third-party physics types.
2. **Zero-GPU replay parity** (`ADR 0248`, `ADR 0249`): `ReplayRunner.RunHeadless` runs deterministic fixed-step game logic without initializing Vulkan, and must execute the exact same native physics solver as Live `GameHost.Run`.
3. **Zero-NuGet & native interop quarantine** (`ADR-0113`, `ADR 0246`): managed assemblies cannot add NuGet packages, and P/Invoke stays inside `src/csharp/Atlantis.Engine/Native/`.
4. **Pinned `FetchContent` dependency policy** (`ADR 0367` D2): Phase 1 native third-party dependencies use pinned SHA-256 `cmake/Atlantis*.cmake` modules cached via `FETCHCONTENT_BASE_DIR`.
5. **Linux Stage 1 scope discipline** (`ADR 0361` D5): Stage 1 Linux headless builds currently forbid adding new third-party dependencies without an explicit architectural decision.

## Decision

1. **D1 — Adopt Jolt Physics `v5.7.0` (MIT) via Pinned CPU-Only `FetchContent` (`cmake/AtlantisJolt.cmake`):**
   - Pin Jolt Physics `v5.7.0` (`cf16769bb0ede9c45d57d06068ff0689e9702f5c`) via SHA-256-verified `FetchContent` (`SOURCE_SUBDIR Build`), gated by `ATLANTIS_ENABLE_PHYSICS_JOLT` (default `ON` on Windows x64, Linux x64, and Android `arm64-v8a`).
   - Disable all Jolt GPU/compute backends (`JPH_USE_DX12/VK/MTL/CPU_COMPUTE=OFF`), shared library builds, examples/tests, LTO, flag overrides, debug renderer/profiler/object-stream in P0, and static MSVC CRT (`USE_STATIC_MSVC_RUNTIME_LIBRARY=OFF`).
   - Enable `CROSS_PLATFORM_DETERMINISTIC=ON` with `JobSystemSingleThreaded` as the P0 stepping default, and lock x86_64 SIMD to portable `SSE4.1+SSE4.2` (disabling AVX/AVX2/F16C/FMADD) matching [AtlantisTextureCodecs.cmake](../../cmake/AtlantisTextureCodecs.cmake) so precompiled SDK bundles remain portable.
   - Stage Jolt's MIT `LICENSE` in Windows and Linux SDK distributions.

2. **D2 — Dedicated Core-Only Top-Level Module `src/physics/` (`Atlantis::Physics`):**
   - Introduce `Atlantis::Physics` (`src/physics/`) depending publicly on `Atlantis::Core` only and linking `Jolt::Jolt` privately.
   - Public headers under `src/physics/include/atlantis/physics/` expose only Atlantis POD/value/handle types and never include `<Jolt/...>`, Vulkan, RHI, Renderer, Platform, World, or Editor headers (enforced by `tests/physics/module_boundary_tests.cpp`).
   - `Atlantis::Physics` owns ref-counted process-level Jolt allocator/Factory registration, independent per-world `PhysicsSystem`/slot-generation handles, pre-validated batch commands, sleep-transition pose tracking, and `EntityRef` associations (never truncating `EntityGuid` into Jolt `BodyID`).

3. **D3 — Standalone Opaque `AtlantisPhysicsWorld*` in `atlantis_runtime_capi` `v1.33`:**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `33u` (`1.33.0`) while leaving `NativeMethods.ExpectedAbiMinor = 11u` unchanged for legacy non-physics callers.
   - Export `AtlantisPhysicsWorld*` creation, batched command application, fixed-step stepping, and caller-buffered change readback inside `atlantis_runtime_capi` with **no** `AtlantisRuntime*` dependency, allowing zero-GPU `ReplayRunner` to drive native Jolt without initializing Vulkan.
   - `atlantis_runtime_capi` links `Atlantis::Physics` privately; `Atlantis::RuntimeHost` and `atlantis_runtime` remain decoupled from Jolt in P0.

4. **D4 — Opt-In Coexistence & Unified Fixed-Step Driver in `Atlantis.Engine`:**
   - Retain pure-managed `PhysicsWorld`, `CharacterController`, `BoxCollider`, and `TriggerBox` ([ADR 0249](0249-component-source-generator-and-deterministic-physics-boundary.md), [ADR 0262](0262-builtin-scene-physics-components-and-transform-sync.md)) untouched so existing samples (`RuinsPrototype`, `RuinsAdventure`, `TimedRacing`, `Tidefront`) and zero-native unit tests stay 100% green and require no Jolt library load.
   - Opt new 3D physics games in via `IPhysics3DModule` / `IGameContext.Physics3D`, stepped once per fixed tick inside one shared fixed-step driver (`FixedPrePhysics -> FixedSimulation -> Physics3D.Step -> FixedPostPhysics`) across Live, offscreen `--headless`, and zero-GPU `ReplayRunner` (covering both normal and Profiler paths of `SystemScheduler.RunFixedTick`).
   - Keep authoritative 3D pose in native quaternion `(x, y, z, w)`; convert quaternion to ADR-0050 `Ry * Rx * Rz` Euler strictly on Dynamic transform writeback to `IWorldView`, never feeding Euler round-trips back into Jolt.

5. **D5 — Narrow Stage 1 Linux Amendment to ADR 0361 D5:**
   - Narrowly amend [ADR 0361](0361-linux-headless-platform-policy-and-wsi-free-runtime.md) D5 solely to allow static linkage of the CPU-only **Jolt Physics** library on Stage 1 Linux (`linux-x64`) via `cmake/AtlantisJolt.cmake`.
   - All other Stage 1 Linux invariants remain unchanged: zero X11/Wayland/display-server dependencies, zero hardware audio libraries, zero GPU compute physics backends, Linux `Atlantis.Editor` remains deferred, and Linux CI caches the Jolt archive under `FETCHCONTENT_BASE_DIR` via [ADR 0367](0367-linux-headless-ci-pipeline-and-fetchcontent-caching.md) D2.

## Consequences

### Positive

- Establishes clean, reusable native 3D physics isolation (`src/physics/`) testable without Vulkan, Platform, or C# and ready for P1–P4 extensions (queries, cooking, `CharacterVirtual`, joints).
- Delivers identical native Jolt simulation in Live Vulkan and zero-GPU `ReplayRunner` without duplicating physics logic or forcing Vulkan startup in headless tests.
- Preserves 100% backward compatibility with legacy samples, locked replay baselines, zero-NuGet rules, and `Native/` interop quarantine.
- Enables immediate Linux CI Tier 1/Tier 3 and Android `arm64-v8a` build coverage under the existing `FetchContent` caching model.

### Negative / Trade-offs

- Adds Jolt Physics source compilation to clean C++ builds (mitigated by `ccache` + `FETCHCONTENT_BASE_DIR` caching in CI and disabling Jolt's samples/tests/compute/debug-renderer targets).
- `atlantis_runtime_capi` shared library grows by the statically linked Jolt CPU subset on Windows, Linux, and Android.
- Two physics APIs (`PhysicsWorld` legacy static AABB vs `IGameContext.Physics3D` Jolt) coexist until P3 (`CharacterVirtual`) enables optional migration of legacy samples.
- Locking x86_64 SIMD to `SSE4.1+SSE4.2` and `CROSS_PLATFORM_DETERMINISTIC=ON` trades a modest fraction of peak AVX2 throughput for SDK portability and deterministic replay.

## Alternatives Considered

- **Replace legacy `PhysicsWorld` directly in P0:** Rejected — breaks existing locked replay goldens, string-tagged `TriggerEvent`s, and zero-native pure-managed test suites before `CharacterVirtual` exists.
- **Embed Jolt privately inside `src/runtime/physics_host.*`:** Rejected — couples physics unit tests and future offline collision cooking tools to `RuntimeHost`'s full Vulkan/Platform/Renderer dependency graph.
- **Separate `atlantis_physics_capi` shared library instead of `atlantis_runtime_capi`:** Rejected — doubles SDK DLL/SO staging, Android APK `jniLibs` packaging, `atlantis_doctor` probing, and `NativeLibrary` resolver complexity with no isolation benefit once `AtlantisPhysicsWorld*` is decoupled from `AtlantisRuntime*`.
- **Keep Stage 1 Linux Jolt-free (Windows/Android only):** Rejected — leaves Linux CI (`linux-ci.yml`) unable to regress native physics, C ABI `v1.33`, or zero-GPU `PhysicsPlayground` replays on every PR.
