# ADR 0308 — Animation V1 A0: Clock Determinism, Interrupt Snapshot, and Pure-Managed Authoring Boundary

- **Status:** Accepted
- **Date:** 2026-12-22
- **Deciders:** slmao, Antigravity
- **Acceptance:** User directive, 2026-12-22 (Animation V1 Plan A0)
- **Related Spec:** [Spec 0271](../specs/0271-animation-v1-a0-clock-events-and-authoring-core.md)

## Context

Animation V1 requires deterministic, bug-free playback semantics across Headless, Preview, and Live Vulkan paths while enabling Human artists and AI Agents to co-author the same controller assets without coupling editor/authoring dependencies into `Atlantis.Engine` or user game builds (ADR 0251, ADR 0278).

## Decision

1. **D1 — Pure-managed `Atlantis.Animation.Authoring` assembly boundary.**
   - Create `src/csharp/Atlantis.Animation.Authoring/` with **zero NuGet packages**, **zero Avalonia/UI dependencies**, **zero native/unsafe interop**, and **zero reference to `Atlantis.Engine`**.
   - Runtime and game projects (`Atlantis.Engine`, `Atlantis.Android`, `examples/csharp/`, `templates/blank_csharp/`) are forbidden from referencing `Atlantis.Animation.Authoring` (enforced by `tests/csharp/check_csharp_rules.cmake`), while `Atlantis.Editor.Model`, future `Atlantis.Animation.Cli`, and `Atlantis.Mcp` share it directly.
   - Controller documents (`atlantis.anim_controller/1`) store stable string IDs, fixed units (`seconds`, normalized `[0, 1]`), and layout separate from semantic data so moving nodes never changes runtime hashes.

2. **D2 — Fixed-tick single-step ownership with non-breaking `OnUpdate` compatibility.**
   - `SystemScheduler.AddAnimators` assigns unique deterministic names for multiple hosts and executes at most one deduplicated `IAnimationView.Step` after all `AnimatorHost`s in `FixedPostPhysics`.
   - `GameHost` and `ReplayRunner` bracket `OnFixedTick` with a fixed-tick step scope on `IAnimationView`; duplicate `Step()` calls within the same fixed tick are suppressed (preventing 2× speed) and recorded as `AnimationStepDiagnostic`, while standalone and `OnUpdate` callers stay backward-compatible.

3. **D3 — Zero-alloc active-entity predicate & single-snapshot cross-fade interrupt in `AnimationHost`.**
   - `AnimationHost::stepAnimations` takes an optional function-pointer active predicate (`RuntimeApplication` supplies `!isEntityInactive(id)`), keeping `AnimationHost` decoupled from `RuntimeApplication` with zero allocations.
   - `EntityAnimator` stores `prevSpeed` and at most one frozen local pose snapshot (`frozenFromPose` / `frozenFromNode`) captured only when a new cross-fade interrupts an active cross-fade (`A → B → C`), eliminating interrupt pops with bounded `O(1)` memory and zero C ABI changes.

4. **D4 — Total-normalized exit progress & opt-in trace recorder.**
   - `AnimatorHost` tracks `(CompletedLoops, StateTimeSeconds)` so multi-wrap events and `ExitTime` boundaries (`CompletedLoops + Phase >= ExitTimeNormalized`) behave identically across arbitrary step sizes.
   - Per-tick decision/event/candidate tracing (`AnimatorTraceRecorder`) is strictly opt-in (`null` by default), preserving `0 B/tick` steady-state allocations.

## Consequences

- **Positive:** Eliminates all five animation runtime edge-case defects, guarantees zero-pop interrupt blending, establishes A6's diagnostic schema upfront without runtime cost, and lays the exact UI-proven co-authoring boundary for A1–A6 with zero C ABI or NuGet changes.
- **Negative / Trade-offs:** Interrupting `A → B` into `C` freezes the blended `A/B` snapshot rather than advancing a recursive pose tree (deliberate V1 cost bound); `Atlantis.Animation.Authoring` does not directly compile `Atlantis.Engine.AnimationGraph` inside the same assembly (a thin adapter in Editor/CLI/tests bridges document → graph, preserving ADR 0251's zero-`Atlantis.Engine` model rule).

## Alternatives Considered

- **Recursive N-deep blend stack in `AnimationHost`:** Rejected — unbounded CPU/memory cost under rapid interrupts; a single frozen pose snapshot eliminates pops at `O(1)` cost.
- **Put authoring classes inside `Atlantis.Engine`:** Rejected — bloats game/Android builds and violates ADR 0251 / ADR 0278 separation between runtime and authoring.
- **Global singleton step guard across all frames:** Rejected — breaks intentional sequential `Step()` calls in `OnUpdate` and standalone unit tests; fixed-tick scoping protects gameplay ticks cleanly.
