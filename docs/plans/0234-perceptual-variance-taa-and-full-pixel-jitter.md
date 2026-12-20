# Plan 0234 — Exposure-Normalized Perceptual Variance TAA and Full-Pixel Halton Jitter

- **Status:** Approved (PR #640, `452ae789`)
- **Spec:** [Spec 0234](../specs/0234-perceptual-variance-taa-and-full-pixel-jitter.md)
- **ADR:** [ADR 0275](../adr/0275-perceptual-variance-taa-resolve-and-full-pixel-jitter.md)
- **Author:** Antigravity
- **Created:** 2026-12-20

## File Scope

| File | Change | Maps to |
|---|---|---|
| `src/renderer/include/atlantis/renderer/temporal_reprojection.h` | Raise `kTemporalJitterAmplitude` `0.22f → 1.0f` | R1 |
| `src/renderer/include/atlantis/renderer/renderer.h` | Replace `TemporalResolveConstants::padding[0]` with `float exposureScale = 1.0f;` (`sizeof == 112`) | R2 |
| `src/renderer/include/atlantis/renderer/scene_render_pipeline.h` | Add optional `float exposureScale = 1.0f` parameter to `temporalInput(...)` | R2 |
| `src/renderer/src/view_effects.cpp` | Populate `TemporalResolveConstants::exposureScale` (clamped `[1e-4f, 1e6f]`) in `temporalInput(...)` | R2, R5 |
| `src/renderer/src/scene_render_pipeline.cpp` | Pass `std::exp2(input.effects.exposureCompensationEv)` at both `temporalInput(...)` call sites | R2 |
| `src/runtime/src/frame_capture.cpp` | Pass `std::exp2(activeEffects.exposureCompensationEv)` at both `temporalInput(...)` call sites | R2 |
| `shaders/temporal_antialiasing/taa_resolve.slang` | Cross depth dilation before sky bypass, 5-tap Catmull-Rom bicubic history with anti-ringing, exposure-normalized Karis YCoCg perceptual space, 3×3 variance AABB + anti-flicker + Playdead `directClipToAabb`, `HistoryContrast` blend, remove linear unsharp mask | R3, R5 |
| `tests/runtime/deferred_probe_math_tests.cpp` | Assert `kTemporalJitterAmplitude == 1.0F`, all 8 phases inside `(-0.5, +0.5)` px, frustum enclosure, and `sizeof(TemporalResolveConstants) == 112` | R1, R2 |
| `tests/runtime/runtime_smoke_gpu_tests.cpp` | Add Spec 0234 Fatal-VVL GPU test verifying finite/non-negative convergence across `0 EV`, `+7 EV`, `-2 EV`, open-sky passthrough, and history preservation | R3, R4, R5 |

## Ordered Tasks

1. **T1 — Jitter & push constant plumbing (R1, R2):** Update `temporal_reprojection.h`, `renderer.h`, `scene_render_pipeline.{h,cpp}`, `view_effects.cpp`, and `frame_capture.cpp`; verify clean compilation with zero ABI/struct-size change (`sizeof(TemporalResolveConstants) == 112`).
2. **T2 — Upgrade `taa_resolve.slang` (R3, R5):** Implement cross depth dilation before sky bypass, 5-tap bicubic history with anti-ringing, exposure-normalized Karis perceptual space, 3×3 variance AABB + anti-flicker + `directClipToAabb`, and `HistoryContrast` blend; compile and validate SPIR-V (`spirv-val`).
3. **T3 — Unit & GPU tests (R1–R5):** Update `deferred_probe_math_tests.cpp` and add the Spec 0234 Fatal-VVL GPU test in `runtime_smoke_gpu_tests.cpp`.
4. **T4 — Verification & Bistro 5-view delivery (R4, R5):**
   - Run `deferred_probe_math_tests`, full `runtime_smoke_gpu_tests` (Fatal VVL, including Spec 0212/0214/0228/0230/TAA/DoF/SSGI coexistence), and full `image_regression` suite (`161/161` goldens unchanged).
   - Capture live 5-view Bistro comparison (`01`–`05`, `1920×1080`, `dEV = 0`, `0` badHDR), verify `gradRMS`, edge/flat MAE, `shift1`, and visually inspect 5-view and 1:1 crop plates against Unity 6.3 HDRP and P5.29 baseline (`9.7305`).

## Verification Checklist

- [x] `R1`: `deferred_probe_math_tests` passes (`146/146` assertions) with `kTemporalJitterAmplitude == 1.0F`, all 8 Halton phases strictly within `(-0.5, +0.5)` px, and `temporalFrustumClip` enclosing all 8 phases.
- [x] `R2`: `static_assert(sizeof(TemporalResolveConstants) == 112)` holds; `exposureScale` passed and clamped `[1e-4, 1e6]` on live and capture paths.
- [x] `R3`: `taa_resolve.frag.spv` passes `spirv-val`; Spec 0234 GPU test passes (`58/58` assertions) under Fatal VVL across `0 / +7 / -2 EV` with zero non-finite/negative pixels and clean open-sky passthrough (`openSkyMaxDiff <= 1`).
- [x] `R4`: Full `tests/runtime -L gpu` (`103/103`, Fatal VVL), `atlantis_renderer_tests` (`67/67`), `atlantis_shader_system_tests` (`49/49`), and full `tests/image_regression` (`221/221`, `162` GPU golden tests, `0` refresh) pass cleanly.
- [x] `R5`: Bistro 5-view live verification (`P5.30`) confirms `0` badHDR, `taa_resolve` `0.123–0.189 ms` at 1080p, 5/5 visual inspection clean, 5-view MAE `9.7305 → 9.1118` (`−0.6187`, 5/5 improved), and `gradRMS` `14.65 → 11.65` (Unity `11.56`), archived under `content/bistro-unity/Alignment/P5.30/`.
