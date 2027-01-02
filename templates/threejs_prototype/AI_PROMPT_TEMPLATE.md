# AI Prototype Authoring Prompt Template (`atlantis.behavior_ir/2` & `/3`)

> For AI coding agents running inside the Atlantis repository, prefer the full workflow skill at [`.agents/skills/atlantis-threejs-prototype/SKILL.md`](../../.agents/skills/atlantis-threejs-prototype/SKILL.md) (adds pre-coding Path B/A triage, `O1–O5` optimization, native publishing, and error-code remediation). This file remains standalone-copyable for external LLM sessions.

## Allowed APIs
- `definePrototype({ name, tickRateHz, totalTicks, activeCameraNode, entrySceneGuid })` from `./sdk/define_prototype.js`.
- `.bind(nodeName, object3D, { entityGuid, role })` (`role`: `"protected" | "writable" | "marker" | "camera" | "light"`).
- `.useRules({ schedule, protection, behavior, presentation?, input?, workloads?, inputStreams? })`:
  - **Lane / Crowd (`atlantis.behavior_ir/2`)**: `breachMode: "goalX" | "enterZone"`, `rng: { algorithm: "xorshift64star", seed }`, `actorTypes`, `emitters`, `actions`, `policies`, `triggerZones`, `observedEntities`.
  - **Top-Down 2D Grid-Action (`atlantis.behavior_ir/3`, `mode: "gridAction"`)**: `buildGridSceneNodes` + `GridActionRuntime` from `./sdk/grid_action_v3.js`; integer fixed-point `grid` (`cols`, `rows`, `unitsPerCell` even, `hardRects`, `destructibleWalls`, `lowBarriers`, `core`, `playerSpawn`, `entries`), `player` (`GridTankMotor`), `projectiles` (swept-segment two-phase), `enemyTypes`, `waveDirector` (event-driven waves + dirty-only reverse BFS), `lifecycle`, `touchStick`, `hud`, `eventFeedback` (`preset:*` `.avfx`/`.wav` or relative asset paths), `ruleAssertions`, and multi-key `inputStreams` (`phase: "press" | "hold" | "release" | "pulse"`).
- Standard Three.js `MeshStandardMaterial`, `BufferGeometry`, `PerspectiveCamera`, `DirectionalLight`, and TRS hierarchy nodes.

## Forbidden Patterns
- **Never** embed arbitrary JS/TS functions or script expressions inside IR rules (rejected with `SDK_FORBIDDEN_SCRIPT`).
- **Never** use `ShaderMaterial` / `RawShaderMaterial` on exported meshes (rejected with `SDK_UNSUPPORTED_SHADER_MATERIAL`).
- **Never** read wall-clock time, frame rate, or `Math.random()` inside rules; use declared `rng` (`xorshift64star`) and fixed-point integer units in `v3`.
- **Never** maintain duplicate wall coordinates between Three.js scene meshes and `gridAction.grid`; synthesize terrain directly via `buildGridSceneNodes`.
- **Never** use singular/zero-scale transforms on active `triggerZones` (rejected with `BIR_SINGULAR_TRANSFORM`).
- **Never** edit generated C# files or hand-edit `.scene.txt` for Path B prototypes.

## Required Workflow & Acceptance Commands
```bash
npm ci
npm run typecheck
npm run validate
npm run export-bundle -- --out dist/bundle
dotnet <Atlantis.Experiment.Cli.dll> import-prototype --prototype dist/bundle --out dist/native --overwrite --json
dotnet build dist/native/src/Launcher/<Name>.Launcher.csproj -c Release
dotnet dist/native/src/Launcher/bin/Release/net10.0/<Name>.dll --headless-run --policy all --trace-out dist/cand --trace-json dist/playtest.json --fail-on-assertion
dotnet <Atlantis.Experiment.Cli.dll> verify-parity --prototype dist/bundle --candidate-dir dist/cand --strict --import-record dist/native/gameplay/parity/import_record.json --json
```

## Diagnostic Output Format
`validate` and `export-bundle` emit JSON reports (`ok`, `errors[]`, `warnings[]`, `unsupportedFeatures[]`, `files[]` with relative paths and SHA-256 digests). Non-zero exit codes block migration until resolved.
