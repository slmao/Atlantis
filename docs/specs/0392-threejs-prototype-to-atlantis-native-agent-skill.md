# Spec 0392: Three.js Prototype-to-Atlantis Native Agent Skill

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2027-01-02
- **Related Plan(s):** [Plan 0392](../plans/0392-threejs-prototype-to-atlantis-native-agent-skill.md)
- **Related ADR(s):** None — pure developer-workflow skill metadata under `.agents/skills/`; zero changes to engine C++/C# code, shaders, runtime, build system, CI, or module boundaries (operates within [AGENTS.md](../../AGENTS.md) and [ADR 0405](../adr/0405-threejs-prototype-sdk-template-and-behavior-ir-v2.md) / [ADR 0408](../adr/0408-offline-auto-optimization-pipeline-and-o1-zero-alloc-kernel.md) / [ADR 0409](../adr/0409-p3-three-verdict-benchmark-visual-gate-and-closed-loop.md)).

## Summary

Add a repository-level, progressively disclosed workspace skill at [`.agents/skills/atlantis-threejs-prototype/SKILL.md`](../../.agents/skills/atlantis-threejs-prototype/SKILL.md) so AI coding agents automatically guide Three.js game prototype creation and migration onto native Atlantis Windows/Android builds without manual prompt copying, schema guessing, or unmigratable code drift.

## Non-Goals

- Modifying any C++, C#, TypeScript template runtime code, shaders, CMake, CI workflows, or `AGENTS.md` operating rules.
- Duplicating the full TypeScript SDK schema or `AGENTS.md` rules inside `SKILL.md`.

## Requirements

- **R1 — Valid Frontmatter & Single Source of Truth:** `.agents/skills/atlantis-threejs-prototype/SKILL.md` starts with valid YAML frontmatter (`name: atlantis-threejs-prototype`, third-person `description` specifying what it does and when to activate) and links to `templates/threejs_prototype/`, `examples/threejs_prototypes/HarborRush/`, `docs/sdk-quickstart.md`, and `AGENTS.md` instead of copying mutable schemas.
- **R2 — Pre-Coding Path B vs. Path A Triage:** Instruct agents to evaluate requested gameplay against `atlantis.behavior_ir/2` capabilities before authoring code, surfacing unsupported mechanics (complex physics chains, custom shaders, networking) up front.
- **R3 — End-to-End Verified Command Pipeline:** Cover template copy, authoring, `npm run typecheck`/`validate`/`export-bundle`, `import-prototype`, generated Launcher `--headless-run`, `verify-parity --strict`, `optimize-apply`/`optimize-verify`, and `atlantis_project publish` (Windows & Android) using exact source-verified flags and JSON `"ok": true` pass gates.
- **R4 — Source-Verified Error Remediation & Non-Breaking Cross-Link:** Map real `SDK_*` / `BIR_*` / parity failures to concrete fixes, and add a one-line cross-link at the top of `templates/threejs_prototype/AI_PROMPT_TEMPLATE.md` while keeping it standalone-copyable.

## Architectural Impact

**No** — pure developer-workflow documentation and skill metadata under `.agents/skills/`; zero engine, ABI, build, or runtime impact.
