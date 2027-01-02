# GI Algorithm Reference — Known Limitations

Limitations of the GI Algorithm Reference comparison that are understood, measured and intentionally neither gated nor baselined away ([Spec 0379](../specs/0379-gi-reference-bom-resolution-bias-annotation.md)). `summary.md`/`summary.json`/`report.html` cite them when a run contains an affected variant.

## KL-1 — Conservative voxel shell inflates BOM-DDA / ROMA hits on curved sparse geometry

**Affects:** `S-*` variants with the cosine supplement (`surfel_cosine_supplement = true`, e.g. `S-ADAPT`) and `pbr_material_demo` `W-ROMA`/`W-DDA`/`S-ROMA` under Spec 0382's uniform Fibonacci 16-axis lattice (`pbr_material_demo` is the measured case).

**Mechanism.** The BOM marks every cell the surface touches, so occupied cell centers reach up to `h·√3/2` outside the surface and outer occupied voxel corners reach `< h·√3` (`h` = voxel size). A ray clipping a shell corner registers a hit the analytic surface would miss: the hit solid angle grows and hits get closer, raising irradiance from lit neighbours. Prior to [Spec 0382](../specs/0382-diffuse-gi-safe-origin-area-shadow-and-roma-axes.md), `S-ROMA`/`S-DDA` (`−17.5%` / `−14%` at `320×240`) and `W-ROMA` (`−1.2%` at `80×60`) appeared lower on `pbr_material_demo` because the legacy `xorshift32(20261220)` 16-axis draw under-read relative to 512-direction GPU W-DDA (`−22.56%` at `80×60`), partially cancelling positive bias. With Spec 0382's uniform Fibonacci 16-axis lattice (`−2.82%` mean / `17.01%` RGB NRMSE vs 512-direction GPU W-DDA), `pbr_material_demo` reads high across variants (`80×60`: `S-ROMA` `+13.1%–+13.5%`, `W-ROMA` `+27.7%`, `W-DDA` `+29.4%`) from the combined effect of conservative voxel occupancy, surface-cache shading, and `0.56 m` probe-grid interpolation (not isolated to a single additive term). `compare.py` KL-1 report annotations cover both `surfel_cosine_supplement` rows and `pbr_material_demo` `W-ROMA`/`W-DDA`/`S-ROMA` rows ([Spec 0383](../specs/0383-gi-reference-gate-hardening-headless-ci-and-seam-bounds.md)) without altering exit codes or waiving regressions.

**Evidence.** [`tools/perf/gi_reference/voxel_shell_model.py`](../../tools/perf/gi_reference/voxel_shell_model.py): cosine rays from surfels on the two upper spheres (safe origin as in `computeSurfelSafeOrigin`), analytic spheres as truth, voxel hits carrying the radiance at the surface point nearest the cell centre, `nz`-weighted, `half_extent = 3.08 m` (300 surfels × 1,000 rays, seed 123):

| BOM resolution | voxel `h` | `E_vox/E_ana` sid0 | sid1 |
|---|---|---|---|
| `48³` | 0.128 m | 1.35 | 1.44 |
| `96³` (shipped) | 0.064 m | 1.18 | 1.18 |
| `192³` | 0.032 m | 1.08 | 1.12 |

The bias falls with `h` and at `96³` matches the GPU `S-ADAPT / Ref` ratios per facing bin (`1.13–1.48`; residual `+22%` at `320×240` under legacy `xorshift32` axes in [Spec 0377](../specs/0377-diffuse-gi-directional-roma-continuation.md), `+28.0%–+35.8%` (`7.76 pp` spread) under [Spec 0382](../specs/0382-diffuse-gi-safe-origin-area-shadow-and-roma-axes.md) before `surfel_spawn` `256/256` cycling and `surfelStableKey`, and deterministic `+18.25%` (`0.00 pp` 5-run spread, matching the `96³` CPU model `1.18×`) under [Spec 0385](../specs/0385-diffuse-gi-shader-hardening-determinism-and-frozen-diag.md)). Other checks: `maxSteps = 512` gives the same mean as the shipped continuation; disabling the temporal clamps or `ddaKnee` moves it by `<= 4%`; own-shell self-hits `<= 0.2%`. Sample noise of the model is roughly `±0.05`; treat the table as a trend, not a calibration.

**Low-resolution curved-sphere smoothing (`80×60`):** At `80×60` on `pbr_material_demo`, a `0.60 m` radius surfel near the front pole of `sid=1` (`N ≈ (0, 0, 1)`, where `sid=0` lies behind the hemisphere so valid GI is `0.0`) covers pixels `~35°` onto the sphere flank (`dot(N_pix, N_surfel) > 0.70`) with `ws = 1.0`, creating isolated dark flank pixels (`(45,18)`, `(44,19)`, `(45,19)`) without buried-origin failure; this vanishes as screen-space `worldRadius` shrinks at `320×240` and `1080p` ([Spec 0385](../specs/0385-diffuse-gi-shader-hardening-determinism-and-frozen-diag.md)).

**Mitigations evaluated and rejected** (CPU model, `96³`):

| Acceptance rule | Bias `sid0 / sid1` | Leak through thin geometry |
|---|---|---|
| Inset voxel box `ε = 0.15 / 0.25` | `0.97 / 1.30`, `0.70 / 1.15` | `13%` / `42%` of cosine rays through a flat wall |
| Centre-plane clip | `0.99 / 1.11` | up to `6.6%` on tilted thin planes |
| Plane band `κ = 0.25 / 0.5 / 0.75` | `1.10/1.16`, `1.14/1.21`, `1.16/1.27` | `1.2%` / `0.1%` / `0` (benefit `<= 0.07`) |

**Remaining options** (each needs its own Spec): finer BOM per tier (e.g. `128³`, VRAM/voxelization cost), storing the exact surface offset in `SurfaceVoxelStatic` (layout change, ADR), or keeping the documented bias.

**Scope of the claim.** Numbers come from one curved-sphere scene; they are not a universal bound. Reports retain `nominal_voxel_m = probe_dims[0] · probe_spacing / roma_resolution` for backward compatibility and also export exact `volume_half_extents` and `voxel_size_xyz = 2 · volume_half_extents / roma_resolution` ([Spec 0383](../specs/0383-gi-reference-gate-hardening-headless-ci-and-seam-bounds.md)).

**Reproduce:** `python tools/perf/gi_reference/voxel_shell_model.py --resolution 96 --surfels 300 --rays 1000 --seed 123`.
