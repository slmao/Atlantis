# Plan 0333: Linux Headless CI Pipeline & Phase 1 Dependency Caching

- **Spec:** [Spec 0333](../specs/0333-linux-headless-ci-pipeline.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** Approved by human reviewer (2026-12-27), approving Spec 0333 and Plan 0333, accepting [ADR 0367](../adr/0367-linux-headless-ci-pipeline-and-fetchcontent-caching.md), and authorizing implementation through verification and review-ready PR

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Describe ordered changes, file scope, and verification. Keep complete source
files, function implementations, candidate diffs, and exhaustive test inventories
in code/PRs; use small pseudocode or normative layouts only to resolve ambiguity.
Link Spec requirements and ADR decisions instead of restating them.

## Objective

Implement Atlantis's automated Linux headless GitHub Actions CI pipeline (`.github/workflows/linux-ci.yml`), shared local/CI scripts (`tools/ci/linux/`), and Phase 1 `FetchContent` caching governance per [Spec 0333](../specs/0333-linux-headless-ci-pipeline.md) and [ADR 0367](../adr/0367-linux-headless-ci-pipeline-and-fetchcontent-caching.md), verified both locally on WSL2 Ubuntu 24.04 and live on GitHub Actions.

## Milestones / Task Breakdown

1. **M1 — Governance & Documentation Updates (Spec R1; ADR 0367 D1, D2):**
   - Update [docs/process/ci-strategy.md](../process/ci-strategy.md) to reflect active Linux headless CI, record the Phase 1 `FetchContent` caching decision, and keep Windows/Android CI clearly scoped to future Specs.
   - Update [AGENTS.md](../../AGENTS.md), [docs/process/linux-wsl-setup.md](../process/linux-wsl-setup.md) (documenting `tools/ci/linux/` usage), and [docs/specs/README.md](../specs/README.md).
2. **M2 — Shared Linux CI Scripts (`tools/ci/linux/`, Spec R2):**
   - Create `tools/ci/linux/install_vulkan_sdk.sh` (minimal LunarG Vulkan SDK `1.4.357.0` tarball extraction with SHA-256 verification and cache-hit fast path).
   - Create `tools/ci/linux/check_docs_hygiene.sh` (`git diff --check`, `bash -n` on `tools/ci/linux/*.sh`, relative Markdown link checker on changed Markdown files).
   - Create `tools/ci/linux/run_tier1.sh` (Debug `ctest -LE gpu` with explicit minimal 5-case exclusion regex documented inline).
   - Create `tools/ci/linux/run_tier2.sh` (`DISPLAY`/`WAYLAND_DISPLAY` unset, `ATLANTIS_VVL_FATAL=1`, Mesa `lavapipe`: `vulkan_backend_gpu`, `runtime_gpu`, `runtime_capi` 12/12, live `--headless --listen 0` CLI PNG self-replay SHA-256 parity + `--vfx-preview`, `image_regression *byte-identical*` 16/16, C# Engine live 8/8).
   - Create `tools/ci/linux/run_tier3.sh` (relocated `dist/atlantis-sdk-linux-x64`, `atlantis_doctor --json`, `atlantis_project create/build/test/publish` on `LinuxBlank`, `RuinsAdventure`, `TimedRacing`, delete relocated SDK, zero-SDK execution under `ATLANTIS_VVL_FATAL=1`).
3. **M3 — GitHub Actions Workflow (`.github/workflows/linux-ci.yml`, Spec R3; ADR 0367 D1–D3):**
   - Add `.github/workflows/linux-ci.yml` with `permissions: contents: read`, PR concurrency cancellation, `classify`, `docs-hygiene`, `linux-debug-verify`, `linux-release-sdk`, and `linux-ci-gate`.
   - Wire `actions/cache@v4` (Vulkan SDK minimal subset, `FETCHCONTENT_BASE_DIR`, per-config `ccache`), `actions/setup-dotnet@v4` (`global.json` + NuGet lockfile cache), and `actions/upload-artifact@v4` (`if: failure()`, `retention-days: 7`).
4. **M4 — Local WSL2 + Live GitHub Actions Verification:**
   - Run all 5 `tools/ci/linux/*.sh` scripts end-to-end on local WSL2 Ubuntu 24.04 (`ATLANTIS_VVL_FATAL=1`, `VVL = 0`).
   - Open PR and verify `.github/workflows/linux-ci.yml` passes live across all jobs (`classify`, `docs-hygiene`, `linux-debug-verify`, `linux-release-sdk`, `linux-ci-gate`) on GitHub-hosted `ubuntu-24.04`.

## Files / Modules Touched (expected)

- **Governance & Docs:**
  - `AGENTS.md`
  - `docs/process/ci-strategy.md`
  - `docs/process/linux-wsl-setup.md`
  - `docs/specs/README.md`
  - `docs/specs/0333-linux-headless-ci-pipeline.md`
  - `docs/plans/0333-linux-headless-ci-pipeline.md`
  - `docs/adr/0367-linux-headless-ci-pipeline-and-fetchcontent-caching.md`
- **CI Scripts & Workflow:**
  - `tools/ci/linux/install_vulkan_sdk.sh` *(new)*
  - `tools/ci/linux/check_docs_hygiene.sh` *(new)*
  - `tools/ci/linux/run_tier1.sh` *(new)*
  - `tools/ci/linux/run_tier2.sh` *(new)*
  - `tools/ci/linux/run_tier3.sh` *(new)*
  - `.github/workflows/linux-ci.yml` *(new)*

## Sequencing & Dependencies

1. **M1 (Governance & Docs)** updates `ci-strategy.md` and accepts ADR 0367 alongside Spec/Plan 0333.
2. **M2 (`tools/ci/linux/*.sh`)** lands and is verified locally in WSL2 Ubuntu 24.04 before or alongside **M3 (`.github/workflows/linux-ci.yml`)**.
3. **M4 (Live GitHub Actions verification)** runs on the implementing PR to validate real `ubuntu-24.04` runner behavior, cache keys, disk headroom, and Mesa `lavapipe` `VVL = 0`.

## Verification Checklist

- [ ] **R1 Governance & Docs:** `tools/ci/linux/check_docs_hygiene.sh` passes (`git diff --check`, `bash -n`, relative Markdown links); `atlantis_runtime --gate --applies` confirms `applies: false`.
- [ ] **R2 Local WSL2 Script Parity:** `install_vulkan_sdk.sh` (temp prefix SHA-256 test), `run_tier1.sh`, `run_tier2.sh` (`VVL = 0`), and `run_tier3.sh` (`VVL = 0`, zero-SDK execution) all exit `0` on WSL2 Ubuntu 24.04 with `DISPLAY`/`WAYLAND_DISPLAY` unset.
- [ ] **R3 Live GitHub Actions Green:** `.github/workflows/linux-ci.yml` passes all jobs (`classify`, `docs-hygiene`, `linux-debug-verify`, `linux-release-sdk`, `linux-ci-gate`) on GitHub-hosted `ubuntu-24.04` with `ATLANTIS_VVL_FATAL=1` (`VVL = 0`), verifying `ccache` + `FetchContent` + Vulkan SDK cache save/restore and runner disk headroom.

## Rollback Plan

Revert the PR commit(s) removing `.github/workflows/linux-ci.yml`, `tools/ci/linux/`, and the documentation updates. Zero engine, shader, SDK, Windows, or Android build files are modified.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Plan-specific deltas:
- Record the live GitHub Actions workflow run URL, runner `lavapipe` / compiler / SDK versions, per-job wall times, and peak disk usage in the implementing PR.
