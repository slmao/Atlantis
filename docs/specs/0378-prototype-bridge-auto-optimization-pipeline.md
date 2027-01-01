# Spec 0378: Explainable & Rollbackable Offline Auto-Optimization Pipeline (O1–O5)

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2027-01-01
- **Related Plan(s):** [Plan 0378](../plans/0378-prototype-bridge-auto-optimization-pipeline.md)
- **Approval:** Approved by slmao (joint review of Spec 0378, Plan 0378, ADR 0408)
- **Related ADR(s):** [ADR 0408](../adr/0408-offline-auto-optimization-pipeline-and-o1-zero-alloc-kernel.md) (Accepted; extends [ADR 0403](../adr/0403-shared-runtime-data-packaging-multi-primitive-ingest-and-parity-trace-v2.md) & [ADR 0406](../adr/0406-harbor-rush-workload-telemetry-and-generic-actor-rendering.md))

## Summary

Deliver **BR-P2**: an explainable, deterministic, rollbackable offline optimization pipeline (`Analyze → Plan → Apply → Verify → Select`) under `src/csharp/Atlantis.PrototypeBridge/Optimization/` exposed via `Atlantis.Experiment.Cli`, plus concrete first-edition passes **`O1`–`O5`** (pre-sorted cursor + compact active-slot 0 B/tick gameplay kernel, geometry/material content deduplication, asset/texture closure pruning, packaging/cold-start audit, cache invalidation, and explainable reporting) verified against pre-registered micro-probe and real-game (`HR-Play`, `HR-1K`) exit gates.

## Non-Goals

- Paired Windows W1 / Android A1 multi-round `T/N0/N1` benchmark campaigns and 30-min soak orchestration (M5 / BR-P3).
- Adding new C++ mesh simplifiers, shader compilers, occlusion-culling algorithms, or public C ABI exports (any unsupported engine-level pass must be reported honestly as `unsupported`, never faked).
- Any edits to C++ `src/`, `shaders/`, C ABI, `src/editor_app/`, or `NuGet.config`.

## Requirements

- **R1 — Offline `Analyze → Plan → Apply → Verify → Select` Pipeline (`ADR 0408 D1`):**
  - Add `src/csharp/Atlantis.PrototypeBridge/Optimization/` + CLI commands `optimize-analyze`, `optimize-plan`, `optimize-apply`, `optimize-verify`, `optimize-select` (uniform exit codes `0/1/2`, `--json`, `--dry-run`, per-pass `--enable`/`--disable`/`--disable-all`).
  - `Analyze` builds the logical-GUID → renderable/mesh/material/texture/schedule dependency graph, flags protected/writable/transparent/trigger constraints, and emits `atlantis.optimization_analysis/1`.
  - `Plan` emits a deterministic ordered `atlantis.optimization_plan/1` (`targetId`, `passId`, `inputDigest`, preconditions, risk, rollback, acceptance metric).
  - `Apply` writes `N1` **only** into an isolated staging output directory (`N0`, source prototype, custom code, and golden traces remain read-only), guarantees idempotence on re-execution, records full `input → output` ID remaps and byte deltas, and tracks composite content-addressed cache keys (separating cross-platform intermediate keys from device/driver keys; detects same-mtime content edits).
  - `Verify` & `Select` enforce strict zero-divergence semantic parity, asset-closure/protection integrity, and budget gates; reject/revert bad candidates while preserving failure evidence and retaining `N0` when unimproved (bounded candidate cap default `6`).
- **R2 — First-Edition Optimization Passes (`O1–O5`, `ADR 0408 D2`):**
  - **`O1` (Gameplay Kernel, `BehaviorIrEngine.cs`):** opt-in `useOptimizedKernel` mode (default `true`; toggleable for `N0` vs `N1` apples-to-apples comparison) using pre-sorted schedule cursor (`O(S)` vs `O(T×S)`), compact active-actor index table (preserving exact `"preferred lane → fallback → earliest-spawned equal-distance"` tie-break), pre-bound integer var/action indices, reusable scratch buffers, and **0 B/tick managed allocation** in steady-state timing mode (`recordTickDigests: false` after warmup/capacity reserve).
  - **`O2` (Geometry & Material Deduplication):** content-hash deduplication of `.mesh.txt` and `.material.txt` preserving exact vertex layout, bounds, negative-scale winding, transparent ordering, logical entity GUIDs, and protected anchors.
  - **`O3` (Asset & Texture Closure Pruning):** reachability closure from `.scene.txt`, `behavior_ir.json`, `runtimeData`, and materials pruning duplicate textures and unreferenced meshes/materials/textures without touching UI/fonts/protected assets; reports real texture format policy (`BC7`/`ASTC`/`rgba8` fallback honestly).
  - **`O4` (Packaging & Variant Audit):** audits `runtimeData`/asset closure for cold-start minimalism and explicitly marks unsupported shader/LOD/simplifier passes as `unsupported`.
  - **`O5` (Report, Toggles & Rollback):** emits `atlantis.optimization_report/1` with per-pass toggles, `--disable-all` `N0` identity, and single-pass revert verification.
- **R3 — Quantitative Exit Gates & Verification (`PB-45`–`PB-52` + `tools/perf/prototype_bridge/run_opt_bench.py`):**
  - **Semantic:** `BeaconRelay`, `PulseCorridor`, `HarborRush` (12/12 policies), `HR-Play` KBM/touch, `HR-1K`, and **32 deterministic random seeds** (ties, multi-lane, pool reuse, boundaries, re-entry, clamping) show **0 divergent ticks** (`N0` vs `N1`).
  - **Probes (reported separately from real-game `HR-Play`/`HR-1K`):** `O1` `6480`-spawn probe reduces median-of-P50 (3 processes, 10 warmup + 21 measured) by **≥ 25%** (`1620` regress ≤ 5%, `11` absolute delta reported, steady-state **0 B/tick alloc**); `O2` 1,000-duplicate probe cuts unique mesh/material resources by **≥ 80%**; `O3` duplicate/orphan probe cuts exclusive asset payload by **≥ 25%**.
  - **Resilience:** cold/warm cache digest identity, same-mtime invalidation, `--disable-all` == `N0`, and fault-injected bad candidate (missing material, tie-break tamper, metric regression) cleanly rejected & rolled back to `N0`.

## Architectural Impact

**Yes** — see [ADR 0408](../adr/0408-offline-auto-optimization-pipeline-and-o1-zero-alloc-kernel.md) (Accepted).
