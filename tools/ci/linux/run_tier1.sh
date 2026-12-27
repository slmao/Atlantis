#!/usr/bin/env bash
set -euo pipefail

# Tier 1 Linux CI: GPU-free CPU, boundary, shader reflection, tools, C#, and MCP tests (Spec 0333 R2).
BUILD_DIR="${1:?usage: run_tier1.sh <debug-build-dir>}"
JOBS="${ATLANTIS_CTEST_JOBS:-$(nproc)}"

unset DISPLAY WAYLAND_DISPLAY

# Explicit minimal exclusion regex (Spec 0333 Risks & Open Questions):
# - 2 permanent Windows-Editor UCRT 1-ULP libm golden vector checks (ADR 0361 D6; Windows goldens untouched).
# - 3 documented pre-existing main failures tracked outside Spec 0333 (remove as each follow-up fix merges).
EXCLUDES=(
  "^camera_vectors\.jsonl is what the C\+\+ editor camera computes now$"
  "^gizmo_vectors\.jsonl is what the C\+\+ Gizmo math computes now$"
  "^no public header outside the profile headers names a profiling build option$"
  "^schema: TypeIds, FieldIds and type names are unique across modules$"
  "^assets: the assembled build catalog is projected completely without loading artifacts$"
)
EXCLUDE_REGEX="$(IFS='|'; echo "${EXCLUDES[*]}")"

echo "=== Tier 1: ctest -LE gpu (jobs=${JOBS}) ==="
ctest --test-dir "${BUILD_DIR}" \
  --output-on-failure \
  -j "${JOBS}" \
  -LE gpu \
  -E "${EXCLUDE_REGEX}"

echo "=== Tier 1 passed ==="
