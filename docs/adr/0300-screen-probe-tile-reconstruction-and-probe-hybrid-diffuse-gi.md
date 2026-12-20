# ADR 0300 — Screen Probe Tile Reconstruction and ProbeHybrid Diffuse GI Fusion

- **Status:** Accepted
- **Date:** 2026-12-21
- **Spec:** [Spec 0263](../specs/0263-screen-probe-hybrid-diffuse-gi.md)
- **Approval:** Accepted (slmao, 2026-12-21; joint Spec 0263 + Plan 0263 + ADR 0300 review)

## Context

[Spec 0260](../specs/0260-gpu-roma-and-world-probe-single-bounce-diffuse-gi.md) ([ADR 0297](0297-gpu-roma-world-probe-diffuse-gi-and-deferred-composition.md)) established GPU ROMA-2Z rotation, World Probe single-bounce diffuse GI (`11³` slots @ `0.5 m`), and mutually-exclusive Deferred composition. While World Probes deliver view-independent off-screen color bleed, a `0.5 m` world grid cannot resolve sharp contact shadows, box corners, or thin partitions (`0.5h–2.0h`).

Wave 3 adds a screen-space `16×16`-tile Screen Probe layer traced against the same GPU ROMA volume and blended with World Probes under `DiffuseGiMode::ProbeHybrid`, strictly preserving the existing `26 MiB` `kDeferredGiBudget`, `Legacy`/`ProbeWorld` zero-overhead paths, core Vulkan 1.0 shader compliance, and `Renderer` module boundaries.

## Decision

1. **D1 — Extend `DiffuseGiMode` with `ProbeHybrid` (keeping `Legacy` & `ProbeWorld` untouched).**
   - `enum class DiffuseGiMode : std::uint8_t { Legacy, ProbeWorld, ProbeHybrid }` (default `Legacy`; CLI `--diffuse-gi legacy|probe-world|probe-hybrid`).
   - `Legacy` allocates `0 B`; `ProbeWorld` allocates `0 B` of Screen Probe resources; `ProbeHybrid` allocates both World + Screen Probe buffers inside `kDeferredGiBudget = 26 MiB` and remains mutually exclusive with legacy SSGI.

2. **D2 — `48 B` double-buffered Screen Probe anchor layout (`0.747 MiB` @ 1080p).**
   - Tile grid `ceil(width / 16) × ceil(height / 16)` (`120 × 68 = 8,160` anchors @ 1080p).
   - `ScreenProbeAnchorGpu` (`48 B`, `static_assert`): `worldPosAndDepth` (`16 B`), `normalAndSurface` (`8 B`: octahedral normal + tile-local pixel offset + material class/valid bits), `irradianceAndConf` (`8 B`: pure-32-bit-`uint` packed `RGBA16F` linear `Escreen` + `Cs`), `lumMoments` (`8 B`: packed `RG16F` luminance mean/variance + ray coverage), `ageAndVersion` (`8 B`: history age + lighting version).
   - Two `DeviceLocal` `StorageReadWrite` ping-pong SSBOs (`~0.747 MiB` @ 1080p), keeping full 1080p `ProbeHybrid` logical VRAM at `~22.43 MiB` (`< 26 MiB` `kDeferredGiBudget`).

3. **D3 — Single-workgroup-per-tile `screen_probe_update.comp.slang` (`[numthreads(16, 1, 1)]`).**
   - Selects a real G-buffer pixel inside each `16×16` tile (nearest valid GI receiver to tile center; never averages foreground/background depth) via `ComputeShaderSampledRead` on depth + `records[1..2]`.
   - Traces `8` staggered (default, `inclusionProbability = 0.5`) or `16` full (`inclusionProbability = 1.0`) outward-hemisphere ROMA rays from `worldPos + 1.5h·worldNormal`, evaluating the shared `traceRomaAxis` + `evaluateCornellHitRadiance` contract and reducing $E(n) = \pi \sum a_i L_i / \max(\sum a_i, \varepsilon)$ in FP32 shared memory.
   - Reprojects into the prior view's `2×2` screen anchors with strict normal (`dot > 0.85`), plane (`<= max(0.025 m, 0.01·depth)`), world-displacement, and lighting-version checks; camera cuts or light-version bumps reset Screen history immediately without discarding World Probe history.

4. **D4 — Same-plane spatial reconstruction & energy-conserving fusion via fragment RO SSBO `bindings 12..13`.**
   - `world_probe_compose.frag.slang` gains `#if WORLD_PROBE_HYBRID` variants (`deferred/hybrid_probe_compose` and `deferred/hybrid_probe_compose_ao`, reusing `ambient_occlusion/ao` vertex shader, `FRAGMENT_STORAGE_BUFFER_COUNT = 4`), binding `ScreenProbeParams` at `binding 12` and active `ScreenProbeAnchor` SSBO at `binding 13` alongside World Probe slots `10..11` (consuming all 4 [Spec 0256](../specs/0256-compute-pipeline-device-local-ssbo-and-rendergraph-buffer-sync.md) slots with zero RHI changes).
   - Reconstructs `Escreen` over neighboring `2×2` tiles (expanding to `3×3` when weight is low) with normal (`dot > 0.85`), plane (`< max(0.025 m, 0.01·depth)`), and relative-depth (`< 10%`) bilateral rejection.
   - Blends strictly by confidence: `ws = Cs`, `ww = (1 - Cs)·Cw`, `wb = 1 - ws - ww`, `Dnew = ws·Response(Escreen) + ww·Response(Eworld) + wb·Dbase`, `HDRout = HDRbase + fogTransmittance·(Dnew - Dbase)`.

5. **D5 — Additive shader registry ceilings (0 Android / 0 vertex impact).**
   - Adds `+1` Windows-only compute shader (`diffuse_gi/screen_probe_update`) → `uniqueCompute <= 4`.
   - Adds `+2` Windows-deferred fragment variants (`deferred/hybrid_probe_compose`, `deferred/hybrid_probe_compose_ao`) → `uniqueVertex+Fragment <= 211`; `uniqueVertex <= 54` and `android == 56` unchanged.

## Consequences

- **Positive:** Resolves thin-wall occlusion, box corners, and contact GI while preserving off-screen color bleed via World Probes and fitting cleanly inside the 26 MiB GI budget without changing RHI or Vulkan Backend.
- **Negative / Trade-offs:** First-cut `ProbeHybrid` evaluates World 8-neighbor lookup alongside Screen reconstruction for every pixel so fallback is smooth; early-out skipping when `Cs >= 0.99` is straightforward to benchmark in Wave 4 once real Bistro timings exist.
- **Zero regression:** `Legacy`, `ProbeWorld`, Forward, Android, and all 163 image-regression goldens stay untouched.

## Alternatives Considered

- **Split Screen Probe into a separate full-screen resolve target before composition:** Rejected — adds a second 15.8 MiB 1080p HDR target, blowing past the 26 MiB GI budget.
- **Add adaptive second anchor per high-variance tile in Wave 3:** Deferred — adds atomic allocation/compaction complexity; baseline 1 anchor per 16×16 tile with 2×2/3×3 plane-aware fallback must be measured first.
