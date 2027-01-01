# ADR 0408: Offline Auto-Optimization Pipeline & O1 Zero-Alloc Gameplay Kernel

- **Status:** Accepted
- **Date:** 2027-01-01
- **Deciders:** slmao
- **Acceptance:** Accepted by slmao alongside Spec 0378 and Plan 0378
- **Related Spec:** [Spec 0378](../specs/0378-prototype-bridge-auto-optimization-pipeline.md)
- **Extends:** [ADR 0403](0403-shared-runtime-data-packaging-multi-primitive-ingest-and-parity-trace-v2.md), [ADR 0406](0406-harbor-rush-workload-telemetry-and-generic-actor-rendering.md)

## Context

`HarborRush` (`HR-1K` / `HR-3K`) established a realistic unoptimized `N0` baseline whose `BehaviorIrEngine` scans all schedule items and inactive actors per tick while naive glTF imports retain duplicate mesh/material/texture assets. Optimizing automatically requires strict semantic equivalence, explainable plans, content-addressed cache invalidation, and clean rollback without pulling authoring tooling into runtime assemblies.

## Decision

- **D1 — Tooling-Only Staging Pipeline (`Atlantis.PrototypeBridge/Optimization/`):** Keep `Analyze → Plan → Apply → Verify → Select` strictly in tooling (`Atlantis.PrototypeBridge` + `Atlantis.Experiment.Cli`); `Apply` emits `N1` only into isolated staging outputs while `N0`, custom code, and golden traces stay read-only. Composite cache keys hash exact content, converter version, platform, profile, and switches (detecting same-mtime edits) and separate cross-platform keys from device/driver keys.
- **D2 — Dual-Mode `O1` Kernel & Content-Driven `O2–O5`:** Optimize `BehaviorIrEngine` in place behind an opt-in `useOptimizedKernel` switch (pre-sorted schedule cursor, compact active-actor index table preserving exact deterministic tie-break order, integer var/action slots, 0 B/tick steady-state timing mode) so `N0` and `N1` are directly cross-verifiable. `O2` deduplicates `.mesh.txt`/`.material.txt` by canonical content preserving entity GUIDs/winding/transparency; `O3` prunes unreachable/duplicate assets; `O4`/`O5` audit packaging, report unsupported passes honestly, and support per-pass toggles & rollback.

## Consequences

- **Positive:** Measurable CPU/memory/payload wins proven separately on micro-probes and real games (`HarborRush`) with zero runtime-quarantine violations and zero C++/C ABI/NuGet churn; prepares clean `N1` candidates for M5 (`W1/A1`) paired benchmarks.
- **Trade-offs:** Keeping `useOptimizedKernel` switchable adds a small branch in `BehaviorIrEngine`, offset by direct bit-exact `N0` vs `N1` differential testing across 32 seeds.

## Alternatives Considered

- *Mutating `N0` project directories in place:* rejected (breaks read-only baseline provenance and safe rollback).
- *Rewriting `BehaviorIrEngine` without keeping `N0` reference path:* rejected (loses apples-to-apples `N0` vs `N1` micro-benchmark comparability).
