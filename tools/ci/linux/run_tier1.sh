#!/usr/bin/env bash
set -euo pipefail

# Tier 1 Linux CI: GPU-free CPU, boundary, shader reflection, tools, C#, and MCP tests (Spec 0333 R2).
BUILD_DIR="${1:?usage: run_tier1.sh <debug-build-dir>}"
REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
JOBS="${ATLANTIS_CTEST_JOBS:-$(nproc)}"

unset DISPLAY WAYLAND_DISPLAY

# Zero pre-existing main exclusions: only the 2 permanent Windows-Editor UCRT 1-ULP libm golden vector checks remain (ADR 0361 D6).
EXCLUDES=(
  "^camera_vectors\.jsonl is what the C\+\+ editor camera computes now$"
  "^gizmo_vectors\.jsonl is what the C\+\+ Gizmo math computes now$"
)
EXCLUDE_REGEX="$(IFS='|'; echo "${EXCLUDES[*]}")"

echo "=== Tier 1: ctest -LE gpu (jobs=${JOBS}) ==="
ctest --test-dir "${BUILD_DIR}" \
  --output-on-failure \
  -j "${JOBS}" \
  -LE gpu \
  -E "${EXCLUDE_REGEX}"

echo "=== Tier 1: GI Algorithm Reference Python synthetic suite (Spec 0371) ==="
python3 -m unittest discover -s "${REPO_ROOT}/tools/perf/gi_reference" -p 'test_*.py' -v

echo "=== Tier 1 passed ==="
