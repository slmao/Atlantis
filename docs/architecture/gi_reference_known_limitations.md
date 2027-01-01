# GI Algorithm Reference — Known Limitations

Limitations of the GI Algorithm Reference comparison that are understood, measured and intentionally neither gated nor baselined away ([Spec 0379](../specs/0379-gi-reference-bom-resolution-bias-annotation.md)). `summary.md`/`summary.json`/`report.html` cite them when a run contains an affected variant.

## KL-1 — Conservative voxel shell inflates surfel cosine BOM-DDA hits

**Affects:** `S-*` variants with the cosine supplement (`surfel_cosine_supplement = true`, e.g. `S-ADAPT`) on curved, sparsely lit geometry (`pbr_material_demo` is the measured case).

**Mechanism.** The BOM marks every cell the surface touches, so the occupied shell reaches up to `h·√3/2` outside the true surface (`h` = voxel size). A cosine ray clipping a shell corner registers a hit the analytic surface would miss: the hit solid angle grows and hits get closer, so the estimate of light arriving from a lit neighbour rises. Prior to [Spec 0382](../specs/0382-diffuse-gi-safe-origin-area-shadow-and-roma-axes.md), `S-ROMA`/`S-DDA` (`−17.5%` / `−14%` at `320×240`) and `W-ROMA` (`−1.3%` at `80×60`) appeared unaffected on `pbr_material_demo` because the legacy `xorshift32(20261220)` 16-axis draw had a `−25.4%` angular-hole under-estimation that accidentally cancelled the conservative shell inflation. With Spec 0382's uniform Fibonacci 16-axis lattice (matching 512-ray voxel-shell integration within `+0.6%`), the same conservative shell + `0.56 m` probe-grid over-estimation is exposed on `pbr_material_demo` (`80×60`: `S-ROMA` `+13.5%`, `W-ROMA` `+27.7%`, `W-DDA` `+29.4%`); `compare.py` KL-1 report-annotation rules (`surfel_cosine_supplement == true`) remain unchanged.

**Evidence.** [`tools/perf/gi_reference/voxel_shell_model.py`](../../tools/perf/gi_reference/voxel_shell_model.py): cosine rays from surfels on the two upper spheres (safe origin as in `computeSurfelSafeOrigin`), analytic spheres as truth, voxel hits carrying the radiance at the surface point nearest the cell centre, `nz`-weighted, `half_extent = 3.08 m` (300 surfels × 1,000 rays, seed 123):

| BOM resolution | voxel `h` | `E_vox/E_ana` sid0 | sid1 |
|---|---|---|---|
| `48³` | 0.128 m | 1.35 | 1.44 |
| `96³` (shipped) | 0.064 m | 1.18 | 1.18 |
| `192³` | 0.032 m | 1.08 | 1.12 |

The bias falls with `h` and at `96³` matches the GPU `S-ADAPT / Ref` ratios per facing bin (`1.13–1.48`, residual `+22%` at `320×240` after [Spec 0377](../specs/0377-diffuse-gi-directional-roma-continuation.md) removed the `kTraceMaxSteps` double count). Other checks: `maxSteps = 512` gives the same mean as the shipped continuation; disabling the temporal clamps or `ddaKnee` moves it by `<= 4%`; own-shell self-hits `<= 0.2%`. Sample noise of the model is roughly `±0.05`; treat the table as a trend, not a calibration.

**Mitigations evaluated and rejected** (CPU model, `96³`):

| Acceptance rule | Bias `sid0 / sid1` | Leak through thin geometry |
|---|---|---|
| Inset voxel box `ε = 0.15 / 0.25` | `0.97 / 1.30`, `0.70 / 1.15` | `13%` / `42%` of cosine rays through a flat wall |
| Centre-plane clip | `0.99 / 1.11` | up to `6.6%` on tilted thin planes |
| Plane band `κ = 0.25 / 0.5 / 0.75` | `1.10/1.16`, `1.14/1.21`, `1.16/1.27` | `1.2%` / `0.1%` / `0` (benefit `<= 0.07`) |

**Remaining options** (each needs its own Spec): finer BOM per tier (e.g. `128³`, VRAM/voxelization cost), storing the exact surface offset in `SurfaceVoxelStatic` (layout change, ADR), or keeping the documented bias.

**Scope of the claim.** Numbers come from one curved-sphere scene; they are not a universal bound. `nominal_voxel_m` in reports is `probe_dims[0] · probe_spacing / roma_resolution` and ignores anisotropic extents.

**Reproduce:** `python tools/perf/gi_reference/voxel_shell_model.py --resolution 96 --surfels 300 --rays 1000 --seed 123`.
