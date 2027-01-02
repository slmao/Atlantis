#!/usr/bin/env bash
set -euo pipefail

# Tier 2 Linux CI: Headless Vulkan + Fatal VVL on Mesa lavapipe, DISPLAY unset (Spec 0333 R2).
BUILD_DIR="${1:?usage: run_tier2.sh <debug-build-dir> [artifact-dir]}"
ARTIFACT_DIR="${2:-${BUILD_DIR}/ci-artifacts/tier2}"
REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"

unset DISPLAY WAYLAND_DISPLAY
export ATLANTIS_VVL_FATAL=1

mkdir -p "${ARTIFACT_DIR}"

echo "=== 0. Headless Vulkan summary ==="
vulkaninfo --summary | head -n 40 || true

echo "=== 1. vulkan_backend_gpu_tests (WSI-free, compute, deferred, attachment_load, gi_baseline, surfel) ==="
(cd "${BUILD_DIR}/tests/vulkan_backend" && \
  ./atlantis_vulkan_backend_gpu_tests "*WSI-free*,[compute],[deferred],[attachment_load],[gi_baseline],[diffuse_gi][surfel]")

echo "=== 2. runtime_gpu_tests (headless + deferred/terrain/animation/light/wind) ==="
"${BUILD_DIR}/tests/runtime/atlantis_runtime_gpu_tests" \
  "[headless],[spec0288_deferred],[spec0320_deferred],[spec0289],[a1],[a2]"

echo "=== 3. runtime_capi_tests (12/12 v1.1-v1.26) ==="
"${BUILD_DIR}/tests/runtime/capi/atlantis_runtime_capi_tests"

echo "=== 4. Live atlantis_runtime --headless --listen + CLI PNG capture & self-replay parity ==="
capture_headless_png() {
  local run_tag="$1"
  local sess="${ARTIFACT_DIR}/sess_${run_tag}.json"
  local png="${ARTIFACT_DIR}/capture_${run_tag}.png"
  local log="${ARTIFACT_DIR}/runtime_${run_tag}.log"
  rm -f "${sess}" "${png}" "${log}"

  (cd "${BUILD_DIR}" && \
    ./src/runtime/atlantis_runtime --headless --listen 0 --session-file "${sess}") >"${log}" 2>&1 &
  local pid=$!

  local waited=0
  while [[ ! -s "${sess}" ]] && (( waited < 150 )); do
    if ! kill -0 "${pid}" 2>/dev/null; then
      echo "ERROR: atlantis_runtime exited early during ${run_tag}:" >&2
      cat "${log}" >&2
      return 1
    fi
    sleep 0.1
    waited=$((waited + 1))
  done
  if [[ ! -s "${sess}" ]]; then
    kill -TERM "${pid}" 2>/dev/null || true
    wait "${pid}" 2>/dev/null || true
    echo "ERROR: session file not created (${run_tag}):" >&2
    cat "${log}" >&2
    return 1
  fi

  "${BUILD_DIR}/src/cli/atlantis" --session "${sess}" runtime pause
  "${BUILD_DIR}/src/cli/atlantis" --session "${sess}" runtime step --frames 2 --capture "${png}"

  kill -TERM "${pid}"
  wait "${pid}"

  python3 - "${png}" <<'PY'
import pathlib, sys
p = pathlib.Path(sys.argv[1])
data = p.read_bytes()
assert len(data) > 1000 and data[:8] == b"\x89PNG\r\n\x1a\n", f"invalid PNG: {p} ({len(data)} bytes)"
print(f"Verified PNG {p.name}: {len(data)} bytes")
PY
}

capture_headless_png run1
capture_headless_png run2
HASH1="$(sha256sum "${ARTIFACT_DIR}/capture_run1.png" | awk '{print $1}')"
HASH2="$(sha256sum "${ARTIFACT_DIR}/capture_run2.png" | awk '{print $1}')"
echo "Self-replay SHA-256: run1=${HASH1} run2=${HASH2}"
if [[ "${HASH1}" != "${HASH2}" ]]; then
  echo "ERROR: headless CLI PNG self-replay mismatch!" >&2
  exit 1
fi

echo "=== 5. Live atlantis_runtime --headless --vfx-preview capture ==="
VFX_AVFX="$(find "${BUILD_DIR}" -name 'firework_burst.avfx' -print -quit)"
if [[ -z "${VFX_AVFX}" ]]; then
  echo "ERROR: firework_burst.avfx not found under ${BUILD_DIR}" >&2
  exit 1
fi
VFX_DIR="${ARTIFACT_DIR}/vfx_preview"
rm -rf "${VFX_DIR}"
mkdir -p "${VFX_DIR}"
(cd "${BUILD_DIR}" && \
  ./src/runtime/atlantis_runtime --headless --vfx-preview "${VFX_AVFX}" \
    --vfx-capture-dir "${VFX_DIR}" --vfx-ticks 0,12)
for tick_png in "${VFX_DIR}/tick_0000.png" "${VFX_DIR}/tick_0012.png"; do
  python3 - "${tick_png}" <<'PY'
import pathlib, sys
p = pathlib.Path(sys.argv[1])
data = p.read_bytes()
assert len(data) > 1000 and data[:8] == b"\x89PNG\r\n\x1a\n", f"invalid VFX PNG: {p}"
print(f"Verified VFX PNG {p.name}: {len(data)} bytes")
PY
done

echo "=== 6. image_regression_gpu_tests self-replay parity (*byte-identical*, 16/16) ==="
(cd "${BUILD_DIR}/tests/image_regression" && \
  ./atlantis_image_regression_gpu_tests "*byte-identical*")

echo "=== 7. C# Engine live Vulkan tests (8/8) ==="
ctest --test-dir "${BUILD_DIR}" --output-on-failure \
  -R "^csharp: engine (live-clean|live-hud-audio|live-ui-batches|live-render-diagnostics|live-lights-and-wind|live-entity-lifecycle|m2a-prototype-live|ruins-adventure-live)$"

echo "=== 8. Atlantis.Mcp live integration on integrated_showcase_demo ==="
ctest --test-dir "${BUILD_DIR}" --output-on-failure \
  -R "^mcp: live integration on integrated_showcase_demo$"

echo "=== 9. GI Algorithm Reference smoke (Fatal VVL on lavapipe, Spec 0371/0383/0389) ==="
GI_REF_DIR="$(mktemp -d "${ARTIFACT_DIR}/gi-reference.XXXXXX")"
python3 "${REPO_ROOT}/tools/perf/gi_reference/run.py" \
  --build-dir "${BUILD_DIR}" --config "" --profile smoke \
  --out "${GI_REF_DIR}"

echo "=== Tier 2 passed (VVL = 0) ==="
