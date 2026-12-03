# ADR 0206 — Scene-Owned Point Shadow Selection

- **Status:** Accepted
- **Date:** 2026-12-03
- **Deciders:** Atlantis maintainers
- **Acceptance:** Design merged in [PR #492](https://github.com/slmao/Atlantis/pull/492). The maintainer authorized implementation and explicitly selected the existing `Off`/`On` reflection enum on 2026-12-03.
- **Related Spec:** [Spec 0164](../specs/0164-single-point-light-shadows.md)

## Context

The existing scene schema and Windows Editor light Inspector already support reflective light properties, atomic editing and Apply. The renderer needs a unique eligible light identity even when the runtime point-light array is rebuilt, a light is removed or a new scene replaces the current World. Existing imports and saved shots use the current scene readers. Existing gameplay light edits control the live lighting values.

## Decision

Add authored `Light.castLocalShadow` to the Asset System's scene schema. Validate it as a point-only boolean with cardinality zero or one per complete document. The shared final-state validator and the cooker enforce the same rule. Existing reflective authoring transports carry the field and existing transaction/revision semantics. The Editor presents a single-selection point-light Inspector toggle and the existing refusal information. No new Runtime World verb or component field is introduced.

The semantic property uses a closed `Off`/`On` enum over the existing reflective transport. The Inspector presents a checkbox and the source and cooked projections store only the selected mark.

Use a new scene source revision and cooked scene schema when the mark is present. For the current baseline these are source 12 and cooked 9. Source 12 appends `local_shadow=1` to the selected point-light record and accommodates both present and absent environment references. Cooked 9 carries the selected node in a versioned optional scene field, validated against the node table with the same type and uniqueness guarantees. Invalid values and references are refused during decode. The writer and cooker retain their existing version selection and legacy output when no mark is present. Older readers explicitly refuse a new marked scene format. Clearing the mark and saving with the new tool restores the existing format path. Bump the relevant schema and cache identities under the current compatibility rules.

At bootstrap and scene reload, Runtime resolves the selected node against the validated scene and its new bake. Publish the resolved generation-scoped entity together with that bake. During extraction match that entity's full identity to the emitted point-light slot after existing filtering and order rules. The selected slot is frame data. Removal, kind change, zero radiance or an invalid range make that frame unshadowed. A stale entity index cannot transfer shadowing to a replacement. Runtime transform and ordinary Light mutations continue to be read live. Runtime logs an actionable capability/allocation fallback without changing the authored mark.

## Consequences

### Positive

The existing Inspector, undo/redo and workflows remain sufficient. Shadow eligibility stays deterministic when nodes are reordered and when a scene generation changes. Existing scenes keep their selected output format and rendering behavior.

### Negative / Trade-offs

The Asset System gains a reflected field, format revision and whole-document rule. Authoring transactions that duplicate or propagate an active mark may need to clear it in the same edit. Older builds must use an unmarked source or cooked scene to reopen it.

## Alternatives considered

A scene-global target GUID would make uniqueness structural, but would need its own scene-level authoring operation and UI. A World Light flag would add a new live mutation contract and duplicate enforcement in the World layer. A renderer turn-key such as selecting the nearest point light would change the result with navigation and would be difficult to persist or review.
