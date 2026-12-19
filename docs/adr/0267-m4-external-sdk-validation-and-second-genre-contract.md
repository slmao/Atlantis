# ADR 0267: M4 External SDK Validation and Frozen-Engine Second-Genre Contract

- **Status:** Proposed
- **Date:** 2026-12-19
- **Spec / Plan:** [Spec 0226](../specs/0226-m4-external-timed-racing-validation.md), [Plan 0226](../plans/0226-m4-external-timed-racing-validation.md)
- **Supersedes / Amends:** None

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Context

All M1–M4 capabilities (`atlantis_project`, `Atlantis.Engine`, `[AtlantisComponent]` source generator, scene component sidecars, entity lifecycle, scene-driven physics, Editor Inspector authoring, fast incremental iteration & diagnostics, and scale benchmarks) have so far been exercised on a single platformer vertical slice (`RuinsPrototype` / `RuinsAdventure`). Closing M4 requires independent validation that an external developer can build, data-tune, asset-swap, diagnose, and ship a distinct second game genre using strictly the published SDK and docs.

## Decision

1. **Freeze `src/` during M4-7 external validation:** All C++ engine/runtime/rendering/tools/editor code and managed `src/csharp/` SDK assemblies remain strictly unmodified during Spec 0226 implementation. `examples/csharp/TimedRacing/` must compile and ship exclusively against `ATLANTIS_SDK_ROOT/sdk/dotnet/Atlantis.Sdk.props` and public SDK APIs, with zero repository-relative imports or engine special cases.
2. **Require three-artifact M4 Exit Gate evidence:** Completion of M4 requires: (a) a timed clean-SDK walkthrough (`< 10 min` from relocated SDK check through data-only sidecar tuning, glTF import/reimport, fault diagnosis, and verification), (b) reproducible three-path replay parity (`Headless` == `Live Vulkan` == `Zero-SDK Published Package` with SDK & source deleted, `VVL_HITS=0`), and (c) an explicit Friction & Gap Log recording any rough edges or missing public capabilities as M5 inputs.
3. **Publish one standalone Public SDK Quickstart (`docs/sdk-quickstart.md`):** Consolidate external-developer workflows into a single concise guide tested verbatim against the relocated Release SDK rather than scattering instructions across internal architecture specs.

## Consequences

- **Positive:** Guarantees the M4 Exit Gate honestly exercises the real public contract without hidden maintainer backdoors; produces both a second regression-tested game genre (`TimedRacing`) and a concrete M5 backlog grounded in real usage + M4-6 measurements.
- **Trade-offs:** Any non-blocking SDK ergonomics rough edge discovered during M4-7 is logged for M5 rather than patched opportunistically inside the validation PR; a genuine hard blocker halts M4-7 and requires a separately scoped fix PR first.

## Alternatives Considered

- **Allow opportunistic SDK patches inside the M4-7 PR:** Rejected — blurs the boundary between SDK development and independent external validation.
- **Validate only via temporary throwaway scripts without committing `TimedRacing`:** Rejected — committing `examples/csharp/TimedRacing/` plus local `timed-racing-headless`/`timed-racing-live` CTests preserves continuous multi-genre regression protection throughout M5.
