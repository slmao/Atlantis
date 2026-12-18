# Spec 0212 — Unified Height-Correlated GGX PBR BRDF, Energy-Conserving IBL DFG, and Specular Occlusion

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-18
- **Related Plan(s):** [Plan 0212](../plans/0212-unified-pbr-brdf-ibl-and-specular-ao.md)
- **Approval:** Approved in joint human review, 2026-12-18 (session authorization for implementation)
- **Related ADR(s):** [ADR 0253](../adr/0253-unified-correlated-ggx-brdf-dfg-and-specular-ao.md), Accepted

## Summary

Unify Atlantis's standard metallic-roughness PBR lighting around a single
physically consistent microfacet model — height-correlated Smith-GGX with
multi-scattering energy compensation — shared across direct lighting, the
offline environment DFG baker, Forward and Deferred IBL shading, Deferred SSGI
diffuse recomposition, and Screen-Space Ambient Occlusion specular occlusion.

## Motivation / Problem Statement

Offline P5.21 and P5.22 audits of the P5.20 baseline (`796f1dd4`, Windows
Deferred, RX 7900 XT) exposed three structural physical defects in Atlantis's
current PBR stack:

1. **Direct and IBL microfacet mismatch.** Direct lighting
   (`shaders/common/pbr_surface.slang`) uses uncorrelated Schlick-GGX with
   legacy direct remapping `k = (roughness + 1)^2 / 8`, whereas the offline
   DFG baker (`src/asset_system/src/environment_processing.cpp`) uses
   uncorrelated Schlick-GGX with `k = alpha / 2`. At grazing angles
   (`N·V = 0.085`, `N·L = 0.65`), current direct specular visibility is
   2.06×–2.97× lower than height-correlated Smith-GGX.
2. **White-furnace energy loss.** Diffuse IBL (`diffuse_lighting.slang` and
   `pbr_ibl*.slang`) approximates `kD` via `1 - F_roughness(N·V)` rather than
   the complement of the integrated specular directional albedo. On dielectrics
   (`F0 = 0.04`), total white-furnace reflectance drops to `0.8066` (−19.3%)
   at `(r = 0.553, N·V = 0.085)` and `0.7208` (−27.9%) at `(r = 0.30, N·V = 0.05)`.
   On rough conductors (`F0 = 1.0, r = 0.95`), single-scatter Schlick DFG drops
   to `0.3565` (−64.4% energy loss).
3. **Horizon reflection bias and unoccluded specular crevices.** Specular IBL
   samples along mirror `reflect(-V, N)` instead of the GGX off-specular
   dominant direction, pulling grazing rough surfaces toward the horizon band;
   Screen AO modulates diffuse IBL only and leaves specular IBL unoccluded in
   crevices.

In P5.22 offline RenderDoc ablations across all five locked Bistro Unity views
(90/90 restored replacements) plus a 14-sphere GPU metal/dielectric roughness
sweep (`r ∈ [0.05, 0.95]`), coupling all five physical fixes outperformed the
sum of isolated fixes and improved all five views simultaneously:

| Variant | 01 | 02 | 03 | 04 | 05 | 5-View RGB8 (TAA) | 5-View (NoTAA) | 02 Road HDR ×1000 |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| P5.20 baseline (`identity`) | 21.4189 | 24.6561 | 22.4863 | 21.9902 | 23.0997 | 22.7303 | 22.6432 | 2.893 |
| `specao` only | 21.2378 | 24.6399 | 22.4558 | 21.8254 | 23.0484 | 22.6415 | 22.5002 | 2.797 |
| `brdf_coupled` | 21.3373 | 24.3525 | 21.8767 | 21.6704 | 22.6478 | 22.3770 | 22.4032 | 1.440 |
| `brdf_coupled_kd_ms` (proposed) | 21.3839 | 24.3677 | 21.8007 | 21.6706 | 22.6136 | 22.3673 | 22.4765 | 1.110 |

Component-level ground-truth audits against Unity HDRP DX11 confirmed
`smith_direct` reduced `A_direct` lit error by 10.3%–26.4% (grazing lit
19.8%–34.5%) and coupled specular reduced `A_sky` error by 15.1%–18.6% across
all three exterior views, while recovering +32.5% / +73.7% / +139.6% lost
energy on rough metals (`r = 0.553 / 0.75 / 0.95`) with zero NaN or negative
radiance.

## Goals

- Establish one energy-conserving, height-correlated Smith-GGX BRDF contract
  across direct lighting, offline DFG baking, Forward IBL, Deferred Resolve,
  and Deferred SSGI composition.
- Eliminate white-furnace energy loss across all roughnesses (`[0, 1]`),
  metallic values (`[0, 1]`), and viewing angles (`N·V ∈ (0, 1]`).
- Apply general roughness- and angle-aware specular occlusion from Screen AO
  consistently on Forward and Deferred AO-eligible receivers.
- Prevent silent mixing of legacy Schlick `.aenv` DFG artifacts with the
  upgraded shaders via explicit environment artifact schema versioning.

## Non-Goals

- No change to specialized material lobe equations (`pbr_clearcoat_ibl*`,
  `pbr_sheen_ibl*`, `pbr_anisotropic_ibl*`); they consume the upgraded `.aenv`
  DFG LUT unchanged per [ADR 0221](../adr/0221-shared-standard-pbr-surface-evaluation.md).
- No change to equirectangular cubemap prefilter mip spacing (`roughness = mip / 8.0`),
  SH projection, or environment metadata sidecar format (`version: 2`).
- No scene-source schema change, authoring property, runtime CLI flag, or
  per-material opt-in toggle — this upgrades the engine's canonical standard
  PBR physical model.
- No SSGI trace reach/weight tuning, sky-visibility probe, reflection probe,
  or diffuse SH occlusion change (deferred to P5.23).
- No standalone engine-wide DFG LUT deduplication out of `.aenv`.

## Requirements

### Functional

**R1. Shared height-correlated Smith-GGX direct and IBL evaluation.**
Upgrade `shaders/common/pbr_surface.slang` with pure-value helpers (no sampler
bindings) implementing the formulas in [ADR 0253](../adr/0253-unified-correlated-ggx-brdf-dfg-and-specular-ao.md):
height-correlated Smith-GGX direct visibility `V_SmithGGXCorrelated`,
Turquin multi-scattering compensation `energyComp`, GGX off-specular dominant
reflection direction, energy-conserving diffuse IBL weight `kD`, and Lagarde
specular occlusion. Consume these helpers identically in Forward
(`pbr_direct_lit*`, `pbr_ibl*`) and Deferred (`deferred_opaque_probe/resolve.slang`
and `diffuse_lighting.slang`). When no DFG LUT is bound (`pbr_direct_lit*`,
`deferred_resolve_{0,2}`), apply `V_SmithGGXCorrelated` with neutral
`energyComp = float3(1.0)`.

**R2. Offline height-correlated Smith-GGX DFG baking and artifact v2.**
Upgrade `integrateDfg()` in `src/asset_system/src/environment_processing.cpp`
to height-correlated Smith-GGX using the existing `128×128 RG16F` layout and
`1024` Hammersley samples. Advance `kEnvironmentArtifactSchemaVersion` from
`1` to `2` in `environment_artifact.h` while keeping the 60-byte header and
payload layout unchanged; decoders reject v1 `.aenv` with
`UnsupportedSchemaVersion`. Re-cook repository environment artifacts through
existing tooling.

**R3. Forward, Deferred, SSGI, and diagnostic parity.**
Bind the existing realized `environmentLighting->dfgLut` and `dfgSampler` to
`deferred/ssgi_compose` (sampler count `6 → 7`) and `deferred/ssgi_compose_ao`
(sampler count `7 → 8`) so Deferred SSGI computes the exact same energy-conserving
`kD` as `DeferredResolve` (binding an already-read GBuffer image at the unread
slot when `environmentLighting == nullptr` and `materialClass == 1.0`). In
Forward `pbr_ibl*`, sample `dfg` and evaluate `kD` / `diffuseIbl` before
`if (!kOmitEnvironmentSpecular)` so [ADR 0199](../adr/0199-isolated-environment-specular-diagnostic.md)
specular isolation stays strictly additive, and apply the shared `specAo`
formula on `ATLANTIS_SCREEN_AO` pixels identically to Deferred `payload.a == 2.0`.

### Non-functional

**R4. Physical invariants and image quality.**
- White-furnace CPU unit tests on baked v2 DFG + shader formulas must hold
  within `±0.005` of `1.000` for conductors (`F0 = 1.0`) and dielectrics
  (`F0 = 0.04`) across `roughness ∈ [0.05, 0.95]` and `N·V ∈ [0.05, 1.0]`.
- Forward and Deferred rendering of standard PBR IBL + AO scenes must match
  within existing Forward/Deferred parity tolerances (no divergent math).
- Zero NaN, Inf, or negative linear HDR radiance across all standard and
  showcase scenes (including `roughness = 0.0`, `N·V → 0`, `metallic ∈ {0, 1}`).
- All affected image regression goldens are regenerated and human-reviewed
  under [ADR 0042](../adr/0042-image-regression-testing-comparison-methodology-and-test-ownership-boundary.md)
  (intentional physically-based shading improvement); unaffected unlit,
  lit-textured, sky-only, and shadow-caster tests remain unchanged.

**R5. Cost, portability, and validation.**
- Zero new GPU image/buffer allocations, zero new shader permutations, zero
  new RHI/RenderGraph APIs, and zero new external dependencies.
- All modified shaders remain core Vulkan 1.0 / SPIR-V 1.0 and build cleanly
  on both Windows and Android (Deferred remains Windows-only per existing policy).
- Vulkan Validation Layers must run clean (zero warnings/errors).
- Run `atlantis_runtime --gate --applies` and the selected Windows performance
  gate per [docs/process/performance-contract.md](../process/performance-contract.md)
  with no unapproved baseline refresh.

## Proposed Design

Extend `shaders/common/pbr_surface.slang` with pure-value PBR helpers shared by
all standard Forward and Deferred shaders, keeping bindings local to each entry
shader per ADR 0221. Replace `geometrySchlickGgx` in `environment_processing.cpp`
with the height-correlated Smith-GGX visibility weight and advance `.aenv`
schema version `1 → 2`. Thread `environmentLighting->dfgLut` into the existing
Deferred SSGI compose RenderGraph pass (`src/renderer/src/renderer.cpp` and
`deferred_frame.cpp`) so `diffuse_lighting.slang` computes identical `kD` in
both `resolve.slang` and `ssgi_compose.slang`. Exact equations and bindings are
fixed in [ADR 0253](../adr/0253-unified-correlated-ggx-brdf-dfg-and-specular-ao.md).

## Architectural Impact

[ADR 0253](../adr/0253-unified-correlated-ggx-brdf-dfg-and-specular-ao.md)
records the unified BRDF, DFG, diffuse complement, specular occlusion, and
`.aenv` v2 contract, amending:
- [ADR 0067](../adr/0067-pbr-direct-lighting-brdf-and-push-constant-contract.md) D-1/D-2 (direct BRDF formula),
- [ADR 0069](../adr/0069-environment-asset-preprocessing-and-ownership.md) (`.aenv` DFG kernel and schema v2),
- [ADR 0211](../adr/0211-camera-owned-forward-screen-space-ao.md) Decision 4 and
  [ADR 0226](../adr/0226-deferred-ambient-occlusion-depth-and-composition.md) Decision 3 (AO specular occlusion),
- [ADR 0229](../adr/0229-deferred-ssgi-inputs-and-lifetime.md) (Deferred SSGI compose DFG sampler binding).

No module dependency edge, RHI interface, RenderGraph capability, scene schema,
or transport protocol changes.

## Alternatives Considered

- **Split the five changes into separate Specs/PRs.** Rejected: P5.22 proved
  strong negative interference when shipped piecemeal (`domdir` alone worsened
  `02/main_road` RGB8 `30.6 → 34.9`; `smith_dfg` alone worsened 5-view NoTAA
  by `+0.313` and `02/main_road` HDR `2.89 → 4.65`). Shipping all five
  together is required for physical energy conservation and visual convergence.
- **Keep `.aenv` artifact schema at v1.** Rejected: silent loading of legacy
  Schlick DFG LUTs under the new energy-conserving shaders would corrupt
  multi-scatter compensation and produce subtle platform/cache divergence.
- **Analytic DFG approximation inside `ssgi_compose.slang`.** Rejected:
  binding the already-resident `dfgLut` costs zero GPU memory and guarantees
  exact bit-identical `kD` between Resolve and SSGI composition.

## Testing & Verification Plan

Execute the [R1–R5 verification checklist](../plans/0212-unified-pbr-brdf-ibl-and-specular-ao.md#verification-checklist)
covering CPU white-furnace & `.aenv` v2 unit tests, shader reflection/contract
tests, Forward/Deferred parity and GPU smoke tests, human-reviewed image
regression golden updates, Bistro 5-view verification, Android build check,
Vulkan Validation Layers, and the applicable Windows performance gate.

## Risks & Open Questions

- **Broad golden image refresh.** Because standard PBR direct/IBL and `.aenv`
  DFG change globally, all PBR/IBL/showcase image regression goldens (including
  specialized clearcoat/sheen/anisotropy demos reading `.aenv` v2) will shift
  and require explicit human visual review before merge.
- **Local Bistro `.aenv` re-cook.** External local Bistro packages (such as
  P5.20's `bistro_unity_day.aenv` / `bistro_unity_interior.aenv`) will need
  re-cooking to `.aenv` v2 when promoted onto a post-0212 binary; P5.20
  delivered packages remain untouched during implementation.
- **Host Vulkan driver duplicate AMD layer.** On dual-AMD-GPU Windows hosts
  whose iGPU and dGPU register duplicate `VK_LAYER_AMD_switchable_graphics`
  manifests, live `atlantis_runtime` runs abort in `validation.cpp:33` until
  the host aligns its AMD drivers; GPU verification requires a validation-clean
  host environment.
- **NoTAA shadow exposure before P5.23.** Fixing the 19% grazing dielectric
  energy loss slightly increases brightness on shadowed grazing walls where
  unoccluded SH is already too bright (+20%..+71%), which P5.23 will address
  separately.

## Out of Scope / Future Work

- P5.23 indirect diffuse lighting (SH sky visibility / bent normals / long-range
  SSGI / shadow sky specular occlusion).
- Upgrading specialized `pbr_clearcoat_ibl*`, `pbr_sheen_ibl*`, and
  `pbr_anisotropic_ibl*` base/coat lobe equations to match standard PBR.
- Deduplicating the shared DFG LUT out of per-environment `.aenv` artifacts.
