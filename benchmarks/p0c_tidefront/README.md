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

Live runs require explicit human confirmation of model snapshot, trajectory count (`N >= 3` for P1 Go/No-Go; `N < 3` labeled exploratory), optional Arm C toggle, and a positive `--max-tokens` hard cap. Both `orchestrator.py` and `run_ablation.py` print a `[PREFLIGHT]` banner (mode, preflight parity, budget cap, and formal eligibility) before the first model call:

```powershell
$env:OPENAI_API_KEY = "<key>"

# Official formal run (runs mandatory 4-policy preflight parity; eligible for formal P1_GO at N>=3)
python benchmarks/p0c_tidefront/harness/orchestrator.py --mode official --adapter live --model <exact-snapshot> --trajectories 3 --max-tokens 250000 --sdk-root build/dist/atlantis-sdk-win-x64

# Exploratory / debug live run (still billed to OPENAI_API_KEY, skips preflight parity, always labeled DRY_RUN_ONLY)
python benchmarks/p0c_tidefront/harness/orchestrator.py --mode debug --adapter live --model <exact-snapshot> --trajectories 1 --max-tokens 50000 --sdk-root build/dist/atlantis-sdk-win-x64
```

## P2-C Controlled 3-Arm Ablation (Diagnostics Gain & TS Rule Builder, Spec 0357 / ADR 0391)

Evaluates `Arm A0` (`atlantis_structured`) vs `Arm A1` (`atlantis_diagnostics`: `diagnose` + `playtest` + `auto-repair`) vs `Arm A2` (`atlantis_ts_builder`: sandboxed pure-data `ts_rule_builder/`) against the pre-registered ADR 0362 D5 gate (`>= 15%` net full-trajectory wall-cost or token reduction per verified task with zero quality regression; late-block cost is reported separately with zero fallback):

```powershell
# Zero-LLM deterministic ablation verification (AB-01..AB-06)
python benchmarks/p0c_tidefront/harness/ablation_self_test.py

# Zero-LLM 3-arm smoke report (always labeled DRY_RUN_ONLY)
python benchmarks/p0c_tidefront/harness/run_ablation.py --adapter mock --trajectories 1

# Official budget-capped live LLM 3-arm ablation (explicit --model and positive --max-tokens required)
$env:OPENAI_API_KEY = "<key>"
python benchmarks/p0c_tidefront/harness/run_ablation.py --mode official --adapter live --model <exact-snapshot> --trajectories 3 --max-tokens 250000
```
