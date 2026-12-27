#!/usr/bin/env bash
set -euo pipefail

# Tier 3 Linux CI: Relocated Linux SDK, atlantis_doctor, RuinsAdventure/TimedRacing replays, zero-SDK publish (Spec 0333 R2).
RELEASE_BUILD_DIR="${1:?usage: run_tier3.sh <release-build-dir> [artifact-dir]}"
ARTIFACT_DIR="${2:-${RELEASE_BUILD_DIR}/ci-artifacts/tier3}"
REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"

unset DISPLAY WAYLAND_DISPLAY ATLANTIS_SDK_ROOT
export ATLANTIS_VVL_FATAL=1

WORK_ROOT="$(mktemp -d "${TMPDIR:-/tmp}/atlantis-tier3.XXXXXX")"
mkdir -p "${ARTIFACT_DIR}"
cleanup() {
  rm -rf "${WORK_ROOT}"
}
trap cleanup EXIT

SDK_SRC="${RELEASE_BUILD_DIR}/dist/atlantis-sdk-linux-x64"
SDK_REL="${WORK_ROOT}/relocated-sdk"
WORK="${WORK_ROOT}/projects"
ZERO_BLANK="${WORK_ROOT}/zero-sdk-blank"
ZERO_RUINS="${WORK_ROOT}/zero-sdk-ruins"

if [[ ! -f "${SDK_SRC}/sdk_manifest.json" ]]; then
  echo "ERROR: staged Linux SDK not found at ${SDK_SRC}" >&2
  exit 1
fi

# Pin .NET 10.0.1xx for temp projects outside the repo when newer major SDKs (e.g. .NET 11) are co-installed.
cp -f "${REPO_ROOT}/global.json" "${WORK_ROOT}/global.json"

echo "=== 1. Relocate dist/atlantis-sdk-linux-x64 -> ${SDK_REL} ==="
cp -a "${SDK_SRC}" "${SDK_REL}"

echo "=== 2. Relocated atlantis_doctor --json ==="
"${SDK_REL}/bin/atlantis_doctor" --json | tee "${ARTIFACT_DIR}/doctor.json"

echo "=== 3. Blank template: create / build / test (--trace-json + --profile-json) / publish ==="
mkdir -p "${WORK}"
"${SDK_REL}/bin/atlantis_project" create LinuxBlank --out "${WORK}/blank_app" --sdk "${SDK_REL}"
"${SDK_REL}/bin/atlantis_project" build --project "${WORK}/blank_app" --sdk "${SDK_REL}"
"${SDK_REL}/bin/atlantis_project" test --project "${WORK}/blank_app" --sdk "${SDK_REL}" \
  --frames 5 \
  --trace-json "${ARTIFACT_DIR}/blank_trace.json" \
  --profile-json "${ARTIFACT_DIR}/blank_profile.json" \
  --json
test -s "${ARTIFACT_DIR}/blank_trace.json"
test -s "${ARTIFACT_DIR}/blank_profile.json"
"${SDK_REL}/bin/atlantis_project" publish --project "${WORK}/blank_app" --sdk "${SDK_REL}" \
  --out "${WORK}/blank_pub"

echo "=== 4. RuinsAdventure: build, deterministic full_clear replay & publish ==="
cp -a "${REPO_ROOT}/examples/csharp/RuinsAdventure" "${WORK}/RuinsAdventure"
rm -rf "${WORK}/RuinsAdventure/.atlantis" "${WORK}/RuinsAdventure/build" \
  "${WORK}/RuinsAdventure/src"/*/bin "${WORK}/RuinsAdventure/src"/*/obj
"${SDK_REL}/bin/atlantis_project" build --project "${WORK}/RuinsAdventure" --sdk "${SDK_REL}"
"${SDK_REL}/bin/atlantis_project" test --project "${WORK}/RuinsAdventure" --sdk "${SDK_REL}" \
  --replay "${WORK}/RuinsAdventure/replays/full_clear.atlantis-replay.jsonl" \
  --timing-json "${ARTIFACT_DIR}/ruins_timing.json" \
  --json
"${SDK_REL}/bin/atlantis_project" publish --project "${WORK}/RuinsAdventure" --sdk "${SDK_REL}" \
  --out "${WORK}/ruins_pub"

echo "=== 5. TimedRacing: build & deterministic complete_lap replay ==="
cp -a "${REPO_ROOT}/examples/csharp/TimedRacing" "${WORK}/TimedRacing"
rm -rf "${WORK}/TimedRacing/.atlantis" "${WORK}/TimedRacing/build" \
  "${WORK}/TimedRacing/src"/*/bin "${WORK}/TimedRacing/src"/*/obj
"${SDK_REL}/bin/atlantis_project" build --project "${WORK}/TimedRacing" --sdk "${SDK_REL}"
"${SDK_REL}/bin/atlantis_project" test --project "${WORK}/TimedRacing" --sdk "${SDK_REL}" \
  --replay "${WORK}/TimedRacing/replays/complete_lap.atlantis-replay.jsonl" \
  --timing-json "${ARTIFACT_DIR}/racing_timing.json" \
  --json

echo "=== 6. Zero-SDK published Linux execution (relocated SDK deleted first) ==="
cp -a "${WORK}/blank_pub" "${ZERO_BLANK}"
cp -a "${WORK}/ruins_pub" "${ZERO_RUINS}"
rm -rf "${SDK_REL}"

(cd "${ZERO_BLANK}" && ./LinuxBlank --max-frames 5 \
  --trace-json "${ARTIFACT_DIR}/zero_sdk_trace.json" \
  --profile-json "${ARTIFACT_DIR}/zero_sdk_profile.json")
test -s "${ARTIFACT_DIR}/zero_sdk_trace.json"
test -s "${ARTIFACT_DIR}/zero_sdk_profile.json"
(cd "${ZERO_RUINS}" && ./RuinsAdventure --max-frames 5)

echo "=== Tier 3 passed (VVL = 0) ==="
