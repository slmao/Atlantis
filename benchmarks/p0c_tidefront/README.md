# P0-C: Paired 30-Round AI Iteration Benchmark (`Tidefront`)

Implements [Spec 0334](../../docs/specs/0334-p0c-30-round-ai-iteration-benchmark-protocol-and-harness.md) and [ADR 0368](../../docs/adr/0368-p0c-paired-30-round-benchmark-and-shared-oracle-protocol.md) completely outside Atlantis's CMake engine build and repo `NuGet.config`.

## Layout

- `threejs_baseline/` — Pinned Three.js + TypeScript equivalent `Tidefront` (`0/4500t` divergence vs. Atlantis across all 4 policies) + trusted read-only `observer/export_bundle.ts`.
- `tasks/` — 3-round calibration deck (`calibration_3_rounds.json`) and SHA-256-sealed 30-round stratified deck (`official_30_rounds.json` + `.sha256`) with deterministic R5/R12/R20 human-edit injections.
- `harness/` — Paired orchestrator supporting Arm A (`atlantis_structured`), Arm B (`threejs_equivalent`), optional Arm C (`atlantis_unrestricted`), R10/R20/R30 checkpoints, pre-registered `LateVerifiedCost` metrics, and zero-LLM self-tests (`P0C-01`–`P0C-04`).

## Quick Start (Zero-LLM Verification, M1–M4)

```powershell
# 1. Build Release shared oracle and P0-B experiment CLI
dotnet build tests/csharp/TidefrontOracle/TidefrontOracle.csproj -c Release
dotnet build src/csharp/Atlantis.Experiment.Cli/Atlantis.Experiment.Cli.csproj -c Release

# 2. Install pinned Three.js baseline packages once (gitignored node_modules)
pushd benchmarks/p0c_tidefront/threejs_baseline; npm.cmd ci; popd

# 3. Run full zero-LLM self-test suite (P0C-01..P0C-04)
python benchmarks/p0c_tidefront/harness/self_test.py --sdk-root build/dist/atlantis-sdk-win-x64

# 4. Run scripted mock paired benchmark report
python benchmarks/p0c_tidefront/harness/orchestrator.py --adapter mock --trajectories 1 --include-unrestricted
```

## Live LLM Execution (M5 — Gated)

Live runs require explicit human confirmation of model snapshot, trajectory count (`N >= 3` for P1 Go/No-Go; `N < 3` labeled exploratory), optional Arm C toggle, and API budget:

```powershell
$env:OPENAI_API_KEY = "<key>"
python benchmarks/p0c_tidefront/harness/orchestrator.py --adapter live --model <exact-snapshot> --trajectories 3 --sdk-root build/dist/atlantis-sdk-win-x64
```
