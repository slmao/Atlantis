# ADR 0401: GI Algorithm Reference Capture Schema (`atlantis.gi_capture/1`) and Test-Layer Dependency Boundary

- **Status:** Accepted
- **Date:** 2027-01-01
- **Deciders:** Maintainer
- **Acceptance:** Maintainer joint Spec 0369 + ADR 0401 + Plan 0369 sign-off (2027-01-01)
- **Related Spec:** [Spec 0369](../specs/0369-gi-algorithm-reference-wave21a-cornell-surfel-ablation.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Context

Waves 1–20 delivered real-time ROMA-2Z Surface Cache, World Probe, and Surfel GI ([Spec 0257](../specs/0257-cornell-box-analytical-gi-reference-and-roma-geometry-oracle.md)–[Spec 0366](../specs/0366-specular-gi-midrough-dda-and-seam-smoothing.md)), while the repository's only ground-truth oracle (`tests/renderer/diffuse_gi_oracle/`) evaluates the legacy analytic-rect Cornell atlas rather than production `voxelizeStaticScene()` Surface Cache + Surfel pipelines. Establishing a repeatable, quantitative GI metrology program across Wave 21A (Cornell real-path ablation), Wave 21B (CPU triangle BVH + catalog scenes), Wave 21C (batch runner, offline HTML report, Linux Tier 2 CI smoke), and future Wave 22+ GPU ray-query backends requires:

1. A stable, backend-agnostic capture and manifest contract preventing silent semantic/projection/exposure mismatches.
2. Strict isolation from production libraries, C ABI, shader permutation ceilings (`67/279/21` Desktop, `89/3` Android), Resolve fragment SSBOs (`4`), and runtime VRAM budgets (`kDeferredGiBudget = 26 MiB`).
3. Zero new third-party C++ or Python dependencies to preserve Linux Stage 1 ([ADR 0361](0361-linux-headless-platform-policy-and-wsi-free-runtime.md)) and CI portability ([ADR 0367](0367-linux-headless-ci-pipeline-and-fetchcontent-caching.md)).

## Decision

### D1 — Test-Only Targets and Dependency Boundary

- Keep all GI algorithm reference code outside production binaries and SDKs:
  - `atlantis_gi_reference_core` (static test library in `tests/renderer/diffuse_gi_oracle/`): pure C++20 stdlib + `atlantis_cornell_gi_oracle` only; zero Vulkan, Renderer, or Runtime dependency.
  - `atlantis_gi_reference` (CPU-only CLI in `tests/runtime/gi_reference/`): links CPU asset/world/core adapters only; MUST never create a Vulkan instance, device, or window.
  - `atlantis_gi_capture` (headless GPU CLI in `tests/runtime/gi_reference/`): privately links `Atlantis::RuntimeHost`, renderer/backend test targets, and `atlantis_gi_reference_core`; reuses `atlantis_runtime_shaders` and `hdr_linear_readback_shaders`.
  - Both CLIs are gated under `ATLANTIS_BUILD_TESTS=ON` and `ATLANTIS_HOST_DESKTOP` (excluded from Android `arm64-v8a`), built by default in desktop test builds so Tier 2 CI can invoke them directly. Legacy `atlantis_cornell_gi_reference` remains `EXCLUDE_FROM_ALL` unchanged.
- Comparison and reporting scripts live in `tools/perf/gi_reference/` using Python 3 standard library only (zero NumPy, OpenCV, Pillow, or browser dependencies).
- Production `src/` and `shaders/` incur `+0` code edits, `+0 B` VRAM, `+0` shader permutations, `+0` C ABI/CVar additions, and `+0` Android symbols. Test-layer GPU overrides use `ProbeWorldGiResources` post-`prepareLiveView()` parameter writes matching `surfel_gi_gpu_tests.cpp`.

### D2 — `atlantis.gi_capture/1` Linear Physical Quantity & Binary Layout

- **Primary comparison quantity:** Linear RGB outgoing single-bounce diffuse indirect radiance $L_{\text{ind}}(x) = \rho(x) \cdot E_{\text{ind}}(x) / \pi$ (excluding direct light, primary emitters, and self-emission; unhit/occluded samples count toward sample count $N$). Reference may additionally record $E_{\text{ind}}$; GPU captures read linear FP32 RGB from `HdrColorTarget` via `hdr_linear_readback.comp.slang` (never tonemapped RGBA8 or preview PNGs), explicitly stripping alpha.
- **Directory layout (under caller-supplied `--out <root>`):**
  - `<case>/<camera>/ref/<seed>/`: `gi.f32.bin`, `direct.f32.bin`, `depth.f32.bin`, `normal.f32.bin`, `surface_id.i32.bin`, `mask.u8.bin`, `manifest.json`.
  - `<case>/<camera>/gpu/<variant>/fNNNN/`: `gi.f32.bin`, optional diagnostic `ws.f32.bin`, `ww.f32.bin`, `surfel_gi.f32.bin`, `manifest.json`.
  - `<case>/<camera>/alignment/`: independent unlit surface-ID replay (`surface_id.i32.bin`, mismatch stats, `manifest.json`) decoupled from GI temporal history.
- **Array convention:** Top-left origin, tightly-packed row-major little-endian, pixel center $(x+0.5, y+0.5)$, linear view-axis forward depth in meters (never hardware depth or ray length), background `surface_id = -1` with zeroed depth/normal/radiance. `mask.u8.bin` encodes `bit0 = solidHit`, `bit1 = emitter`, `bit2 = validDiffuseReceiver`; primary scoring mask $M = \text{bit0} \land \text{bit2} \land \neg\text{bit1}$.
- **Manifest (`schema = "atlantis.gi_capture/1"`):** Written atomically last after all binary files flush/close. Contains three groups: (1) canonical **input identity** hashed by deterministic FNV-1a 64 (`input_id`, never hashing memory addresses, pointers, absolute paths, or unordered iteration), (2) **generation provenance** (Git SHA, build config, platform, compiler, backend, seed/spp or GPU/driver/variant/frame/effective `ProbeWorldGiResources` config, explicit image semantic `diffuse_indirect_outgoing` vs `surfel_weighted_contribution`), and (3) **file ledger** (type, channels, byte length, digest, complete flag). Comparators MUST reject incomplete, non-finite, schema-unknown, `input_id`-mismatched, or semantically swapped captures without silent flipping, resizing, or mean-normalization.

### D3 — Alignment & Dual-Seed Reference Uncertainty Metrology

- Primary geometric parity between CPU reference and GPU rasterizer MUST be verified per camera via the independent `alignment/` surface-ID replay (`>= 99.5%` interior match after excluding 1 px ID-boundary band; full-frame mismatches always reported).
- Full-accuracy reference comparisons MUST use two independent seeds $A, B$, forming mean reference $R = (A + B) / 2$ and reporting relative Monte Carlo uncertainty $U = \|A - B\|_2 / (2 \|R\|_2)$ alongside region luminance deltas so algorithm differences are never judged below reference noise.

## Consequences

### Positive

- Unblocks Waves 21A, 21B, and 21C with zero production risk, zero third-party dependencies, and full compatibility with Linux headless Mesa `lavapipe` Tier 2 CI + Fatal VVL.
- Future Wave 22+ GPU hardware ray-query (`VK_KHR_ray_query`) multi-bounce/specular/Bistro backends can emit the exact same `atlantis.gi_capture/1` bundles and reuse the comparator and report pipeline unchanged.

### Negative / Trade-offs

- Wave 21A–21C scope is intentionally limited to single-bounce ($\beta = 0$), black-sky diffuse algorithm reference; multi-bounce, specular GI, sky/IBL, and high-resolution Bistro visual ground truth require follow-up specs.
- GPU capture depends on test-layer visibility of `ProbeWorldGiResources` fields inside `SceneRenderView`; any future refactoring of `ProbeWorldGiResources` must keep test harness overrides synchronized.

## Alternatives Considered

1. **Embed GI reference capture or new debug CVars into `atlantis_runtime` / C ABI:** Rejected — violates zero-production-impact discipline and couples diagnostic metrology to runtime ABI stability.
2. **Compare tonemapped sRGB PNGs from existing capture scripts:** Rejected — exposure/filmic tonemapping/clamping obscures linear energy conservation, $\pi$/albedo scaling bugs, and dark-region bias.
3. **Implement Vulkan `VK_KHR_ray_query` first without a CPU reference or comparison schema:** Rejected — cannot execute in Linux `lavapipe` CI and lacks an independent non-GPU oracle to cross-check ray-tracing integration bugs.
