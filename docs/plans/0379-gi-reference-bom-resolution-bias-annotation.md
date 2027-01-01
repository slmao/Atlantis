# Plan 0379: GI Reference BOM-Resolution Bias Annotation

- **Status:** Approved
- **Spec:** [Spec 0379](../specs/0379-gi-reference-bom-resolution-bias-annotation.md)
- **ADR:** None
- **Created:** 2027-01-01

## Ordered Implementation Steps

1. **Model tool:** add `tools/perf/gi_reference/voxel_shell_model.py` (R4), a cleaned stdlib port of the scratch model (plain shell only; no rejected-mitigation modes).
2. **`compare.py`:** add `bom` to rows (R1), `known_limitations` to `summary.json` and the `BOM` column / `## Known Limitations` section to `summary.md` (R1, R2). Shared KL-1 text lives in one constant.
3. **`report.py`:** render `known_limitations` and the BOM value from `summary.json` (R2).
4. **Docs:** `docs/architecture/gi_reference_known_limitations.md` (R3); Spec index row.
5. **Tests:** extend `test_compare.py` (R5); run the suite.

## Files Touched (Hard Scope Ceiling)

- `tools/perf/gi_reference/compare.py`, `report.py`, `test_compare.py`, `voxel_shell_model.py` (new)
- `docs/architecture/gi_reference_known_limitations.md` (new)
- `docs/specs/0379-gi-reference-bom-resolution-bias-annotation.md`, `docs/plans/0379-gi-reference-bom-resolution-bias-annotation.md`, `docs/specs/README.md`

## Verification Checklist

| Spec Req | Check | Pass Criterion |
|---|---|---|
| R1, R2, R5 | `python tools/perf/gi_reference/test_compare.py` | all existing tests + new cases pass; exit-code/baseline cases unchanged |
| R1, R2 | `run.py --profile full` on Windows Release | `summary.md` shows `BOM` column + KL-1; `summary.json` valid; exit `0`; pre-existing row fields unchanged in name/type and metrics within run-to-run GPU variation of the pre-change run |
| R2 | `report.py` on that `summary.json` | `report.html` contains KL-1 and BOM; no JS console errors in offline open (static check) |
| R4, R5 | `python tools/perf/gi_reference/voxel_shell_model.py --resolution 96` | `E_vox/E_ana` within `[1.0, 1.5]`; `48³` value larger than `96³` |
| CI | GitHub Actions | all jobs green |
