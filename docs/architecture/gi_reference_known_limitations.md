# GI Algorithm Reference — Known Limitations

Limitations of the GI Algorithm Reference comparison that are understood, measured and intentionally neither gated nor baselined away ([Spec 0379](../specs/0379-gi-reference-bom-resolution-bias-annotation.md), [Spec 0393](../specs/0393-gi-wave23-hardware-qualification-and-kl1.md)). `summary.json`, `summary.md`, and `report.html` render the identical `known_limitations()` list from `compare.py` when a run contains an affected row, with zero effect on exit codes or numeric metrics.

## KL-1 — Conservative voxel shell & coupled curved-geometry bias

**Affects:** `S-*` variants with `surfel_cosine_supplement = true` (e.g. `S-ADAPT`) and `pbr_material_demo` `W-DDA`/`W-ROMA`/`S-ROMA` under uniform Fibonacci 16-axis ROMA (`pbr_material_demo` is the measured case). **Non-PBR `W-only` counterexample:** flat/room scenes without cosine supplement (e.g. `cornell/front W-ROMA`, `+0.47%` bias on committed AMD `6a339126`) are outside KL-1; a run containing only non-PBR `W-*` rows emits no KL-1 entry in JSON/MD/HTML.

**Mechanism (coupled, not single-factor).** The BOM marks every cell a surface touches, so occupied cell centers reach up to `h·√3/2` outside the surface and outer voxel corners reach `< h·√3` (`h` = voxel size). Rays clipping shell corners register earlier/wider hits than the analytic sphere, raising irradiance from lit neighbours. Prior to [Spec 0382](../specs/0382-diffuse-gi-safe-origin-area-shadow-and-roma-axes.md), `S-ROMA`/`S-DDA` (`−17.5%`/`−14%` at `320×240`) and `W-ROMA` (`−1.2%` at `80×60`) appeared lower on `pbr_material_demo` because the legacy `xorshift32(20261220)` 16-axis draw under-read relative to 512-direction GPU W-DDA (`−22.56%` at `80×60`), partially cancelling positive bias. With Spec 0382's uniform Fibonacci 16-axis lattice (`−2.82%` mean / `17.01%` RGB NRMSE vs 512-direction GPU W-DDA), observed `pbr_material_demo` bias reflects the coupled interaction of conservative voxel occupancy, surface-cache shading, `0.56 m` probe-grid interpolation, 16-axis angular sampling, and low-resolution surfel-radius smoothing — leaving an unattributed residual that cannot be decomposed into one additive term without paired single-variable controls:
- **Legacy pre-Spec-0385/0387 observation (`80×60`):** `S-ROMA` `+13.1%–+13.5%`, `W-ROMA` `+27.7%`, `W-DDA` `+29.4%`.
- **Prior AMD RX 7900 XT baseline (`6a339126`, pre-Wave-23, `80×60`):** `W-DDA` `+29.30%`, `W-ROMA` `+27.64%`, `S-ROMA` `−9.67%`, `S-ADAPT` `+16.56%` (surfel-path changes in Spec 0385 shifted `S-ROMA` negative while `W-*` stayed high).
- **Current committed AMD RX 7900 XT baseline (`85391916`, post-Wave-23, [Spec 0395](../specs/0395-gi-reference-amd-baseline-refresh-post-wave23.md), `80×60`):** `W-DDA` `+29.30%`, `W-ROMA` `+27.64%`, `S-ROMA` `−9.67%`, `S-ADAPT` `+14.34%` (now inside the historical `±15%` `80×60` target; `320×240` `+20.15%`, `1920×1080` `+14.58%` / NRMSE `25.11%`).

**Relative gating vs historical absolute targets.** `compare.py` gates *relative* regression against an approved hardware baseline (`|ΔBias| <= 2 pp`, `ΔNRMSE <= max(1 pp, 5% · base)`, etc.) and never waives breaches via KL-1. Historical absolute targets ([Spec 0377](../specs/0377-diffuse-gi-directional-roma-continuation.md), [Spec 0382](../specs/0382-diffuse-gi-safe-origin-area-shadow-and-roma-axes.md): `±15%` for `80×60` `S-ADAPT`, `+25%` ceiling for `320×240`) are tracked separately rather than absorbed into relative `pass` (pre-Wave-23 `6a339126` `+16.56%` exceeded `±15%` by `+1.56 pp`; post-Wave-23 `85391916` `+14.34%` is within `±15%`).

**Evidence (model `3.08 m` vs shipped PBR `2.8 m`).** [`tools/perf/gi_reference/voxel_shell_model.py`](../../tools/perf/gi_reference/voxel_shell_model.py) models cosine rays from surfels on the two upper spheres using `half_extent = 3.08 m` (`96³` nominal `h = 0.0642 m`, matching `nominal_voxel_m = probe_dims[0]·probe_spacing/96`), whereas the shipped `pbr_material_demo` BOM uses exact `volume_half_extents = [2.8, 2.8, 2.8] m` (`96³` `voxel_size_xyz = 0.05833 m`). Model trend (`300` surfels × `1,000` rays, seed `123`, sample noise `±0.05` — trend only, not a calibration):

| BOM resolution | CPU model `h` (`3.08 m` half-extent) | Shipped PBR `h` (`2.8 m` half-extent) | Model `E_vox/E_ana` sid0 | sid1 |
|---|---|---|---|---|
| `48³` | `0.1283 m` | `0.1167 m` | `1.35` | `1.44` |
| `96³` (shipped) | `0.0642 m` | `0.05833 m` | `1.18` | `1.18` |
| `192³` | `0.0321 m` | `0.02917 m` | `1.08` | `1.12` |

The model bias falls with `h` and at `96³` tracks the GPU `S-ADAPT / Ref` ratio range per facing bin (`1.13–1.48`; `320×240` progression: `+22%` under legacy `xorshift32` axes in [Spec 0377](../specs/0377-diffuse-gi-directional-roma-continuation.md), `+28.0%–+35.8%` (`7.76 pp` spread) under [Spec 0382](../specs/0382-diffuse-gi-safe-origin-area-shadow-and-roma-axes.md), and deterministic `+18.25%` (`0.00 pp` 5-run spread) under [Spec 0385](../specs/0385-diffuse-gi-shader-hardening-determinism-and-frozen-diag.md)). Other paired checks: `maxSteps = 512` matches the shipped continuation mean within `<= 5%`; disabling temporal clamps or `ddaKnee` moves it by `<= 4%`; own-shell self-hits `<= 0.2%`.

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
