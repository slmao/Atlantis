# Plan 0392: Three.js Prototype-to-Atlantis Native Agent Skill

- **Spec:** [Spec 0392](../specs/0392-threejs-prototype-to-atlantis-native-agent-skill.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** Approved (2027-01-02; renumbered `0391 -> 0392` after PR #839 merged `Spec 0391`)

## Milestones & Sequencing

1. **M1 (`Spec R1–R4`):** Author `.agents/skills/atlantis-threejs-prototype/SKILL.md`, add non-breaking cross-link to `templates/threejs_prototype/AI_PROMPT_TEMPLATE.md`, write Spec 0392 / Plan 0392, and append row `0392` to `docs/specs/README.md`.
2. **M2 (Verification & PR):** Validate YAML frontmatter, relative Markdown links (`BROKEN_LINKS = 0`), source parity of all CLI flags and `SDK_*`/`BIR_*` error codes, `git diff --check`, and exact 5-file scope; open PR.

## Files / Modules Touched

- `.agents/skills/atlantis-threejs-prototype/SKILL.md` (new)
- `templates/threejs_prototype/AI_PROMPT_TEMPLATE.md`
- `docs/specs/0392-threejs-prototype-to-atlantis-native-agent-skill.md` (new)
- `docs/plans/0392-threejs-prototype-to-atlantis-native-agent-skill.md` (new)
- `docs/specs/README.md`

## Verification Checklist

- [ ] YAML frontmatter in `.agents/skills/atlantis-threejs-prototype/SKILL.md` is valid (`name` lowercase hyphenated, third-person `description` states what & when).
- [ ] Relative Markdown link checker reports `BROKEN_LINKS = 0` across all 5 touched files.
- [ ] Every command, CLI flag, and `SDK_*`/`BIR_*` error code in `SKILL.md` matches repository source verbatim.
- [ ] `git diff --check` clean; strictly 5 files touched; zero engine/shader/C#/CMake/CI changes (no unrelated engine rebuild required per `AGENTS.md`).

## Rollback & Definition of Done

Revert PR cleanly (self-contained skill and docs). Follows [definition-of-done.md](../process/definition-of-done.md).
