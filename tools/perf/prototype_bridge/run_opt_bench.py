#!/usr/bin/env python3
"""Reproducible BR-P2 O1-O5 micro-probe & real-showcase benchmark runner (Spec 0378 R3)."""
import argparse
import json
import pathlib
import statistics
import subprocess
import sys


def run_cli(cli_dll: str, args: list[str]) -> dict:
    proc = subprocess.run(["dotnet", cli_dll, *args, "--json"], capture_output=True, text=True, check=False)
    if proc.returncode != 0:
        raise RuntimeError(f"CLI failed ({proc.returncode}): {proc.stdout}\n{proc.stderr}")
    return json.loads(proc.stdout)


def bench_tier(cli_dll: str, project: str, processes: int, warmup: int, runs: int, extra: list[str]) -> dict:
    n0_p50s, n1_p50s, n1_allocs = [], [], []
    n0_digest, n1_digest = None, None
    for _ in range(processes):
        r0 = run_cli(cli_dll, ["optimize-bench-o1", "--project", project, "--kernel", "n0", "--warmup", str(warmup), "--runs", str(runs), *extra])["data"]
        r1 = run_cli(cli_dll, ["optimize-bench-o1", "--project", project, "--kernel", "n1", "--warmup", str(warmup), "--runs", str(runs), *extra])["data"]
        n0_p50s.append(r0["p50Ms"])
        n1_p50s.append(r1["p50Ms"])
        n1_allocs.append(r1["maxAllocBytes"])
        n0_digest, n1_digest = r0["score"], r1["score"]
    med0 = statistics.median(n0_p50s)
    med1 = statistics.median(n1_p50s)
    reduction_pct = ((med0 - med1) / med0 * 100.0) if med0 > 0 else 0.0
    return {
        "n0ProcessP50Ms": n0_p50s,
        "n1ProcessP50Ms": n1_p50s,
        "n0MedianP50Ms": round(med0, 4),
        "n1MedianP50Ms": round(med1, 4),
        "deltaMs": round(med0 - med1, 4),
        "reductionPct": round(reduction_pct, 2),
        "n1MaxSteadyAllocBytes": max(n1_allocs),
        "scoreEqual": n0_digest == n1_digest,
    }


def main() -> int:
    ap = argparse.ArgumentParser(description="Run Spec 0378 O1 micro-probes and HarborRush real-game benchmarks separately.")
    ap.add_argument("--cli-dll", required=True)
    ap.add_argument("--pulse-project", required=True)
    ap.add_argument("--harbor-project", required=True)
    ap.add_argument("--processes", type=int, default=3)
    ap.add_argument("--warmup", type=int, default=10)
    ap.add_argument("--runs", type=int, default=21)
    ap.add_argument("--out", default="")
    args = ap.parse_args()

    # Micro-probes (11 / 1620 / 6480 cumulative spawns on PulseCorridor IR) reported separately from real games.
    micro = {
        "spawns_11": bench_tier(args.cli_dll, args.pulse_project, args.processes, args.warmup, args.runs, ["--spawns", "11", "--policy", "SweepAlt"]),
        "spawns_1620": bench_tier(args.cli_dll, args.pulse_project, args.processes, args.warmup, args.runs, ["--spawns", "1620", "--policy", "SweepAlt"]),
        "spawns_6480": bench_tier(args.cli_dll, args.pulse_project, args.processes, args.warmup, args.runs, ["--spawns", "6480", "--policy", "SweepAlt"]),
    }
    real_games = {
        "HR_Play": bench_tier(args.cli_dll, args.harbor_project, args.processes, 5, 11, ["--policy", "SweepAlt"]),
        "HR_1K": bench_tier(args.cli_dll, args.harbor_project, args.processes, 5, 11, ["--workload", "hr_1k", "--policy", "SweepAlt"]),
    }

    gates = {
        "o1_6480_reduction_ge_25pct": micro["spawns_6480"]["reductionPct"] >= 25.0,
        "o1_1620_no_regression_gt_5pct": micro["spawns_1620"]["reductionPct"] >= -5.0,
        "o1_zero_steady_state_alloc": micro["spawns_6480"]["n1MaxSteadyAllocBytes"] == 0,
        "all_scores_equal": all(v["scoreEqual"] for v in (*micro.values(), *real_games.values())),
    }
    report = {
        "schema": "atlantis.optimization_bench_report/1",
        "protocol": {"processes": args.processes, "warmup": args.warmup, "runs": args.runs},
        "microProbes": micro,
        "realGames": real_games,
        "gates": gates,
        "ok": all(gates.values()),
    }
    text = json.dumps(report, indent=2) + "\n"
    if args.out:
        p = pathlib.Path(args.out)
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_text(text, encoding="utf-8")
    print(text)
    return 0 if report["ok"] else 1


if __name__ == "__main__":
    sys.exit(main())
