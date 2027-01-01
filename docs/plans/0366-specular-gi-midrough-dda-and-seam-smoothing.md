# Plan 0366: Specular GI Mid-Roughness BOM-DDA, SSR↔ROMA Seam Smoothing & Chroma-Aware SVGF Convergence (Wave 20)

- **Spec:** [Spec 0366](../specs/0366-specular-gi-midrough-dda-and-seam-smoothing.md)
- **ADR:** None (no architectural, boundary, ABI, shader-count, descriptor, or VRAM change; refines ADR 0343 / ADR 0369 shaders in place)
- **Status:** Approved
- **Author:** AI Agent (Wave 20 proposal)
- **Joint Human Review:** Maintainer joint sign-off on Spec 0366 + Plan 0366 (2027-01-01), authorizing implementation through verification and PR

## Objective

Implement Spec 0366 (R1–R3) inside `shaders/diffuse_gi/specular_gi_trace.comp.slang` and `shaders/diffuse_gi/specular_gi_filter.comp.slang`, add targeted CPU and Fatal-VVL GPU verification tests, and verify zero shader/VRAM/Bistro performance regression.

## Milestones / Task Breakdown

1. **M1 — `specular_gi_trace.comp.slang` Mid-Roughness BOM-DDA, Seam Smoothing & Variance Clamp (R1–R3):**
   - Extend bounded BOM-DDA to `roughness < 0.46` (`96` steps for `< 0.26` with self-shell retry; `40` steps for `[0.26, 0.46)` falling back cleanly to 16-axis ROMA on `kTraceMaxSteps`) and extend 4-tap coplanar tangent prefiltering to `0.12 <= roughness < 0.46`.
   - Widen `specEdgeFade` to `smoothstep(0.01, 0.09, ...)`, add smooth camera-facing glossy fade `camFade` (`viewDir.z in [0.12, 0.55]`), and pass `currHitSrc` to `fetchSpecHistorySample` for seam-tolerant `0.08..0.14` SSR↔ROMA transitions.
   - Tighten steady-state firefly soft-knee ceiling using `sqrt(max(prevVar, 0.0))` for static converged glossy pixels (`roughness >= 0.14, prev.age >= 6`).

2. **M2 — `specular_gi_filter.comp.slang` Chroma-Aware SVGF Edge Stopping (R3):**
   - Upgrade `lW` photometric distance to `max(abs(nbLum - selfLum), 0.45 * length(nb.radiance - self.radiance))` so equal-luminance opposite-hue reflections preserve crisp color boundaries without cross-bleeding.

3. **M3 — CPU & Fatal-VVL GPU Verification Tests:**
   - `tests/renderer/diffuse_gi_tests.cpp`: add unit tests covering R1 adaptive BOM-DDA step caps, R2 edge/camera fade curves, R3 variance-adaptive firefly ceiling bounds, and chroma-aware SVGF edge separation.
   - `tests/vulkan_backend/specular_gi_gpu_tests.cpp`: add Fatal-VVL GPU verification for mid-roughness (`0.34`) off-screen glossy BOM-DDA smoothness and equal-luminance red/green split chroma preservation without cross-bleed.

4. **M4 — Build, Regression Gate, Hardware Benchmark & Visual Check:**
   - Build Release targets (`build` & `build-prof`) and verify SPIR-V compilation clean.
   - Run `atlantis_renderer_tests`, `atlantis_shader_system_tests` (`67/279/21` Desktop, `89/3` Android), `atlantis_vulkan_backend_gpu_tests "[specular_gi],[surfel],[gi_baseline],[diffuse_gi]"`, and `tools/perf/run_gi_regression.py --mode full` (`6/6 PASS`).
   - Profile Bistro 1080p High `specular_gi_trace` P50 parity (`<= 106%`), run `atlantis_runtime --gate --applies`, and capture Cornell Box (brushed gold sphere + glossy floor) & Bistro Interior visual before/after verification.

## Files / Modules Touched (expected)

- `shaders/diffuse_gi/specular_gi_trace.comp.slang`
- `shaders/diffuse_gi/specular_gi_filter.comp.slang`
- `tests/renderer/diffuse_gi_tests.cpp`
- `tests/vulkan_backend/specular_gi_gpu_tests.cpp`
- `docs/specs/0366-specular-gi-midrough-dda-and-seam-smoothing.md` *(status update upon approval)*
- `docs/plans/0366-specular-gi-midrough-dda-and-seam-smoothing.md` *(status update upon approval)*
- `docs/specs/README.md` *(index entry upon approval)*

## Sequencing & Dependencies

- Prerequisite: Wave 19 ([Spec 0365](../specs/0365-analytic-area-light-occlusion-and-soft-shadows.md) / PR #811, merged at `2f4c3ef0`) — already on `main`.
- Order: Maintainer joint sign-off on Spec 0366 + Plan 0366 → M1 → M2 → M3 → M4 → PR → Human merge.

## Verification Checklist

- [x] Unit tests: `atlantis_renderer_tests` (`6,168` assertions / `85` test cases) and `atlantis_shader_system_tests` (`2,932` assertions / `53` test cases; `67/279/21` Desktop, `89/3` Android) pass.
- [x] Headless GPU tests: `atlantis_vulkan_backend_gpu_tests "[specular_gi],[surfel],[gi_baseline],[diffuse_gi]"` (`556,275` assertions / `11` test cases, incl. Section 15 mid-roughness `0.35` BOM-DDA + equal-luminance red/green chroma SVGF separation) pass with Fatal VVL `0` errors.
- [x] Hardware regression & timing: `tools/perf/run_gi_regression.py --mode full` passes (`6/6 PASS`: `bistro_gpu_span_p50 = 9.142 ms <= 9.234 ms`, `Diffuse = 19,519,232 B`, `Specular = 31,327,488 B`, `+0 B` VRAM, `upload_bytes p50 = 0.0`). Spec 0366's documented fallback (`roughness < 0.40`, `32` steps) was engaged after initial `0.46 / 40` measured `106.6%` `specular_gi_trace` P50, yielding clock-normalized `specular_gi_trace = 97.1%–97.3% <= 106%`.
- [x] Visual check: Cornell Box (`w20_cornell_c2_final.png`, `spec_only`, `spec_src`) and Bistro Interior (`w20_bistro_int_final.png`, `spec_only`) inspected via headless C ABI captures — smooth mid-roughness reflections, clean SSR↔ROMA camera-facing handoff, preserved red/green hue separation, and zero mirror/GreenWall (`HP95 = 0.0078`) regression.
- [x] Performance gate: `(git diff --name-only origin/main) | atlantis_runtime --gate --applies` -> `{"applies":true,"matched":["shaders/diffuse_gi/specular_gi_filter.comp.slang","shaders/diffuse_gi/specular_gi_trace.comp.slang"]}`; verified via `run_gi_regression.py --mode full` (`6/6 PASS`).
- [ ] CI: Linux Headless CI green on PR.

## Rollback Plan

Revert the single Wave 20 commit/PR cleanly (`git revert <sha>`); Wave 19 and all Specular GI resources/ABI remain completely untouched.

## Definition of Done

Standard [docs/process/definition-of-done.md](../process/definition-of-done.md); no deltas.
