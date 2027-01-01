# Spec 0379: GI Algorithm Reference — BOM-Resolution Bias Annotation (Known Limitation KL-1)

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2027-01-01
- **Approval:** Maintainer joint Spec 0379 + Plan 0379 sign-off (2027-01-01)
- **Related Plan(s):** [Plan 0379](../plans/0379-gi-reference-bom-resolution-bias-annotation.md)
- **Related ADR(s):** None — see Architectural Impact (extends [Spec 0371](0371-gi-algorithm-reference-wave21c-automation-report-ci.md) / [Spec 0374](0374-gi-algorithm-reference-wave21d-audit-hardening.md) output only)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Since [Spec 0377](0377-diffuse-gi-directional-roma-continuation.md) the only remaining `pbr_material_demo` `S-ADAPT` over-brightening (`+22%` at `320×240`) is a **measured, resolution-dependent property of conservative voxelization**, not a regression or a fixable traversal bug (a traversal-side clip was evaluated and rejected: centre-plane clip leaks up to `6.6%` of cosine rays through tilted thin planes). This Spec makes the harness state that plainly: every comparison row records its BOM resolution, and reports carry a Known Limitations section (KL-1) with the evidence, so the bias is neither mistaken for a defect nor silently baselined.

## Motivation / Problem Statement

The shell inflation bias (`E_vox/E_ana` `sid0/sid1`: `48³ 1.35/1.44`, `96³ 1.18/1.18`, `192³ 1.08/1.12` (300 surfels × 1,000 rays, seed 123) in a CPU model that reproduces the GPU facing-bin ratios) is invisible in `summary.md`/`report.html`: a reader sees `S-ADAPT +X%` with no hint that `X` scales with voxel size and with scene geometry curvature. Without context, the next investigator repeats the Wave 21E–0377 search, or a hardware baseline gets frozen around a number that changes when BOM resolution changes.

## Goals

- Every row in `summary.md`/`summary.json`/`report.html` shows the BOM resolution and nominal voxel size.
- Reports that contain surfel cosine-DDA variants (`S-*`) carry KL-1 with quantified evidence and a link to a reproducible model.
- No change to metrics, thresholds, exit codes, baseline schema semantics, capture tools, shaders or C++.

## Non-Goals

- Gating, thresholding or correcting the bias; changing BOM resolution or traversal (separate Specs, e.g. per-tier BOM `128³`).
- Attributing `S-ROMA` / `S-DDA` under-estimation (observed `−17.5%` / `−14%`, cause not established; not listed as a limitation).

## Requirements

### Functional

- **R1 — BOM annotation (`tools/perf/gi_reference/compare.py`):** each row gains `bom = {"roma_resolution": N, "nominal_voxel_m": round(probe_dims[0] * probe_spacing / N, 4)}` derived from `effective_config`; missing/invalid values yield `null` (never a data error; the existing `roma_resolution == 96` invariant is unchanged). `summary.md` adds a `BOM` column (`96³ / 0.064 m`). `nominal` = probe-grid extent / resolution; documented as such.
- **R2 — Known limitations:** `summary.json` gains top-level `known_limitations: [{"id": "KL-1", "applies_to": ["S-ADAPT", ...variants present], "doc": "docs/architecture/gi_reference_known_limitations.md"}]` when any `S-*` row exists, else `[]`. `summary.md` appends `## Known Limitations` with one KL-1 paragraph (cause, scaling, numbers, doc link) in that case; `report.py` renders the same text from `summary.json` in `report.html`. Purely informational: no effect on `tool_status`, `quality_status`, exit code, or baseline comparison.
- **R3 — Evidence doc (`docs/architecture/gi_reference_known_limitations.md`):** KL-1 statement, derivation, the resolution table above, the rejected mitigations (inset box `13–42%` leak, centre-plane clip `6.6%` leak, band `κ>=0.5` `<= 0.07` benefit) and how to reproduce.
- **R4 — Reproducible model (`tools/perf/gi_reference/voxel_shell_model.py`):** stdlib-only CPU model (spheres, shader safe-origin rule, conservative voxel shell, cosine rays); `--resolution`, `--rays`, `--surfels`, deterministic seed; prints `E_vox/E_ana`.
- **R5 — Tests (`tools/perf/gi_reference/test_compare.py`):** summary with an `S-ADAPT` row contains the `BOM` column, KL-1 section and `known_limitations`; a `W-ROMA`-only summary contains the column but no KL-1; exit codes, pre-existing row fields and baseline comparison unchanged for the same inputs; model test: `E_vox/E_ana(48³) > E_vox/E_ana(96³) > 1.0` on fixed seed in `< 15 s`.

### Non-functional

- No new dependency (stdlib Python only); `summary.json` change is additive (`COMPARE_SCHEMA` string unchanged; existing baseline files still load).
- `CI`: `Docs & Script Hygiene` and Linux jobs unchanged in scope.

## Architectural Impact

**None.** Reporting-only change inside `tools/perf/gi_reference/` and docs; no module boundary, ABI, shader, dependency or capture-schema change.

## Alternatives Considered

1. **Gate `S-ADAPT` bias with a resolution-aware tolerance:** encodes an unproven tolerance model into a hardware gate before any approved baseline exists. Rejected for now.
2. **Document only (no harness output):** easy to lose; bias would again be misread from `summary.md` alone. Rejected.
3. **Raise BOM to `128³` on Desktop High:** real mitigation, but a VRAM/voxelization-cost decision needing its own Spec.

## Risks & Open Questions

- `nominal_voxel_m` ignores non-cubic `effectiveHalfExtents`; labelled nominal and cross-checked against the manifest in R5. If a scene uses anisotropic extents the column shows the grid-based approximation.
- KL-1 text quantifies only the measured `pbr_material_demo` geometry (curved, sparse emitters); it must not be read as a universal bias bound.
