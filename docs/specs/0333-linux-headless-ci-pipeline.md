# Spec 0333: Linux Headless CI Pipeline & Phase 1 Dependency Caching

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-27
- **Related Plan(s):** [Plan 0333](../plans/0333-linux-headless-ci-pipeline.md)
- **Approval:** Approved by human reviewer (2026-12-27, joint Spec 0333 + Plan 0333 + ADR 0367 review)
- **Related ADR(s):** [ADR 0367](../adr/0367-linux-headless-ci-pipeline-and-fetchcontent-caching.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
State each requirement once; link ADR rationale and map verification to the
requirements rather than adding duplicate acceptance or review-decision lists.
Keep implementation code, diffs, review transcripts, and execution logs in PRs.

## Summary

Adds Atlantis's first automated GitHub Actions CI pipeline (`.github/workflows/linux-ci.yml`) targeting Stage 1 Linux (`ubuntu-24.04`, `x86_64`, headless Mesa `lavapipe`, Fatal Vulkan Validation Layers) together with reusable local/CI shell scripts (`tools/ci/linux/`) and a formal Phase 1 CMake `FetchContent` caching policy ([ADR 0367](../adr/0367-linux-headless-ci-pipeline-and-fetchcontent-caching.md)), closing the Linux CI follow-up deferred by [Spec 0327](0327-linux-headless-platform-and-ai-ecosystem.md).

## Motivation / Problem Statement

[Spec 0327](0327-linux-headless-platform-and-ai-ecosystem.md) shipped full Stage 1 Linux headless support (`PlatformKind::Linux`, WSI-free Vulkan, `atlantis_runtime --headless`, C ABI v1.26, `.NET 10` SDK / `Atlantis.Mcp`, and `atlantis_linux_sdk_dist`), but zero `.github/workflows/*.yml` files exist yet. Without automated CI on pull requests and `main`, GCC `-Wall -Wextra -Werror` regressions, POSIX portability breaks, shader/manifest drift, VVL regressions, and relocated SDK packaging breaks are only caught by manual local verification.

## Goals

- Provide a fast, deterministic, zero-secret GitHub Actions workflow on standard `ubuntu-24.04` runners covering Debug build + Tier 1 CPU/boundary/shader/managed tests, Tier 2 Headless Vulkan Fatal-VVL (`ATLANTIS_VVL_FATAL=1`, `VVL = 0`) on Mesa `lavapipe`, and Release `atlantis_linux_sdk_dist` + Tier 3 relocated SDK / deterministic gameplay replays / zero-SDK execution.
- Short-circuit docs-only PRs through a lightweight `docs-hygiene` check while keeping a single stable branch-protection gate (`linux-ci-gate`).
- Share identical executable scripts (`tools/ci/linux/*.sh`) between GitHub Actions and local WSL2 Ubuntu 24.04 runs so every CI step is locally reproducible.
- Formally decide and cache Phase 1 third-party dependency fetching (pinned CMake `FetchContent`, resolving the open dependency-strategy question in [docs/process/ci-strategy.md](../process/ci-strategy.md)).
- Upload failure diagnostics (`LastTest.log`, capture/diff PNGs, JSON traces) automatically on failed runs.

## Non-Goals

- Windows GitHub Actions runners, self-hosted Windows GPU runners, or CI-gated Windows hardware golden comparisons (separate Windows CI Spec).
- Android NDK CI cross-compilation or emulator/device workflows (separate Android CI Spec).
- Clang Linux matrix builds, `clang-format`/`clang-tidy` enforcement, Docker/GHCR image publishing, or automated GitHub Release uploads.
- Modifying committed Windows hardware goldens or tolerances ([ADR 0361](../adr/0361-linux-headless-platform-policy-and-wsi-free-runtime.md) D6), adding new third-party dependencies, or editing GitHub repository branch-protection settings (human action per [docs/process/git-workflow.md](../process/git-workflow.md)).
- Fixing unrelated pre-existing `main` test bugs inside this CI Spec (tracked transparently in `Risks & Open Questions` and isolated via an explicit, minimal Tier 1 exclusion list).

## Requirements

### Functional

- **R1 — Governance & Strategy Update ([ADR 0367](../adr/0367-linux-headless-ci-pipeline-and-fetchcontent-caching.md) D1, D2):**
  - Update [docs/process/ci-strategy.md](../process/ci-strategy.md) to reflect active Linux headless CI, record the Phase 1 `FetchContent` caching decision, and keep Windows/Android CI explicitly scoped to future Specs.
  - Update [AGENTS.md](../../AGENTS.md) CI note, [docs/process/linux-wsl-setup.md](../process/linux-wsl-setup.md) (local invocation of `tools/ci/linux/`), and [docs/specs/README.md](README.md).
- **R2 — Reusable Linux Toolchain & Test Scripts (`tools/ci/linux/`):**
  - `tools/ci/linux/install_vulkan_sdk.sh`: installs or reuses cached minimal subset of pinned LunarG Vulkan SDK `1.4.357.0` (`bin/slangc`, `bin/spirv-val`, `lib/libslang*`, `lib/libVkLayer_khronos_validation.so`, `share/vulkan/explicit_layer.d/VkLayer_khronos_validation.json`, `include/vulkan`, `include/vk_video`) verified against official SHA-256 `0f09bf6a0625e346bf004be70b92907e934a4c76606b323441b2baf3a5a0e66d`.
  - `tools/ci/linux/check_docs_hygiene.sh`: validates `git diff --check` (when base ref exists), `bash -n` syntax on `tools/ci/linux/*.sh`, and relative Markdown links on changed Markdown files (failing on any newly broken link).
  - `tools/ci/linux/run_tier1.sh`: executes `ctest --output-on-failure -LE gpu` with an explicit, commented exclusion regex containing ONLY (a) the 2 Windows-Editor-only 1-ULP glibc `libm` golden vector tests (`camera_vectors.jsonl`, `gizmo_vectors.jsonl`, permanent per ADR 0361 D6) and (b) the 3 documented pre-existing `main` failures (`no public header outside the profile headers names a profiling build option`, `schema: TypeIds, FieldIds and type names are unique across modules`, `assets: the assembled build catalog is projected completely without loading artifacts`), so all remaining 2,540+ Tier 1 tests (including `TidefrontOracle`, `Atlantis.Experiment.Tests`, and `Atlantis.Mcp` unit/policy/experiment tests) gate every PR.
  - `tools/ci/linux/run_tier2.sh`: executes headless Vulkan checks with `DISPLAY`/`WAYLAND_DISPLAY` unset and `ATLANTIS_VVL_FATAL=1` (`VVL = 0`) on Mesa `lavapipe`:
    - `atlantis_vulkan_backend_gpu_tests` (`*WSI-free*,[compute],[deferred],[attachment_load]`)
    - `atlantis_runtime_gpu_tests` (`[headless]` + Deferred/Terrain/Animation/DynamicLight/Wind)
    - `atlantis_runtime_capi_tests` (all 12 v1.1–v1.26 tests)
    - Live `atlantis_runtime --headless --listen 0` + `atlantis` CLI PNG capture across two independent runs verifying bit-identical PNG SHA-256 + `atlantis_runtime --headless --vfx-preview --vfx-capture-dir`
    - `atlantis_image_regression_gpu_tests *byte-identical*` (16/16 self-replay parity)
    - C# Engine live Vulkan tests (`live-clean`, `live-hud-audio`, `live-ui-batches`, `live-render-diagnostics`, `live-lights-and-wind`, `live-entity-lifecycle`, `m2a-prototype-live`, `ruins-adventure-live`)
  - `tools/ci/linux/run_tier3.sh`: relocates `dist/atlantis-sdk-linux-x64` to an isolated temp path, runs `atlantis_doctor --json`, runs `atlantis_project create/build/test/publish` on `LinuxBlank` (`--trace-json` + `--profile-json`), `RuinsAdventure` (`full_clear` replay + Release publish), and `TimedRacing` (`complete_lap` replay), deletes the relocated SDK, and runs zero-SDK published `LinuxBlank` & `RuinsAdventure` (`--max-frames 5`, `ATLANTIS_VVL_FATAL=1`, `VVL = 0`).
- **R3 — GitHub Actions Workflow (`.github/workflows/linux-ci.yml`) ([ADR 0367](../adr/0367-linux-headless-ci-pipeline-and-fetchcontent-caching.md) D1, D3):**
  - Triggers: `push` to `main`, `pull_request` targeting `main`, and `workflow_dispatch`.
  - Least-privilege `permissions: contents: read`; `concurrency` cancels superseded PR runs without canceling `main` pushes.
  - Jobs: `classify`, `docs-hygiene`, `linux-debug-verify` (Debug + Tier 1 + Tier 2), `linux-release-sdk` (Release `atlantis_linux_sdk_dist` + `atlantis_mcp` + Tier 3, parallel with Debug), and `linux-ci-gate` (single branch-protection aggregator check).
  - Caches: `actions/cache@v4` for minimal LunarG Vulkan SDK `1.4.357.0`, `FETCHCONTENT_BASE_DIR` (keyed by `hashFiles('cmake/Atlantis*.cmake')`), `ccache` (per config), and `.NET` NuGet cache (`~/.nuget/packages` via `actions/setup-dotnet@v4` with `global.json`).
  - Failure artifacts: `actions/upload-artifact@v4` (`if: failure()`, `retention-days: 7`) collecting `Testing/Temporary/LastTest.log` and any diagnostic PNGs/JSON reports.

### Non-functional

- **Performance:** Warm-cache PR wall time target `<= 8 min` (`linux-debug-verify` and `linux-release-sdk` in parallel); cold-cache first run target `<= 20 min` with explicit `timeout-minutes` bounds (`30` min per build job, `10` min for `docs-hygiene`).
- **Disk / Storage:** Separate Debug and Release jobs prevent exhausting `ubuntu-24.04` runner SSD (`~14 GB` free); minimal Vulkan SDK subset (`~457 MB` uncompressed vs `1.8 GB` full) keeps cache restore `< 5 s`; artifacts upload only on failure with `retention-days: 7`.
- **Security & Portability:** `permissions: contents: read`, no secrets or third-party untrusted actions (only official `actions/*`), SHA-256 verified Vulkan SDK download, zero modification to Windows/Android build paths.

## Proposed Design

1. **Workflow Topology:**
   ```
   classify ──┬──► docs-hygiene ─────────────────────────────────┐
              ├──► linux-debug-verify (Debug + Tier 1 + Tier 2) ─┼──► linux-ci-gate
              └──► linux-release-sdk  (Release SDK + Tier 3) ────┘
   ```
   When `classify` detects a docs-only PR (`docs/**`, `*.md`, `.github/PULL_REQUEST_TEMPLATE.md`), `linux-debug-verify` and `linux-release-sdk` are skipped cleanly and `linux-ci-gate` still exits `0` once `docs-hygiene` succeeds, satisfying both `AGENTS.md`'s doc-only rule and GitHub required status checks.
2. **Unified Script Layer (`tools/ci/linux/`):** GitHub Actions steps invoke the same scripts a developer runs in WSL2 Ubuntu 24.04, with configurable `BUILD_DIR` / `ARTIFACT_DIR` env overrides.
3. **Cache Keys:**
   - Vulkan SDK: `linux-vulkansdk-1.4.357.0-minimal-v1`
   - FetchContent sources: `linux-fetchcontent-${{ hashFiles('cmake/Atlantis*.cmake') }}` (`-DFETCHCONTENT_BASE_DIR=...`)
   - Compiler cache: `linux-ccache-<config>-gcc13-${{ github.sha }}` with restore-keys `linux-ccache-<config>-gcc13-`
   - NuGet: `actions/setup-dotnet@v4` (`global-json-file: global.json`, `cache: true`, `cache-dependency-path: '**/packages.lock.json'`)

## Architectural Impact

**Yes — CI architecture, Phase 1 dependency caching policy, and CI governance.** Recorded in [ADR 0367](../adr/0367-linux-headless-ci-pipeline-and-fetchcontent-caching.md):
- Adopts GitHub-hosted `ubuntu-24.04` + GCC 13 + Mesa `lavapipe` + Fatal VVL (`ATLANTIS_VVL_FATAL=1`) as the Linux CI execution model (extending ADR 0361).
- Formally records pinned CMake `FetchContent` + `FETCHCONTENT_BASE_DIR` caching as Atlantis's Phase 1 CI dependency strategy (resolving the open decision in `docs/process/ci-strategy.md`).
- Establishes the single-gate workflow topology (`linux-ci-gate`) and shared `tools/ci/linux/` script boundary.
- Zero changes to native C++ APIs, RHI, RenderGraph, Renderer, C ABI, `atlantis.remote/1`, or NuGet package allow-lists.

## Alternatives Considered

See [ADR 0367](../adr/0367-linux-headless-ci-pipeline-and-fetchcontent-caching.md#alternatives-considered): pre-built GHCR Docker image vs. cached `ubuntu-24.04` runner, LunarG apt repo vs. SHA-256-pinned minimal tarball subset, vcpkg/Conan migration vs. caching existing `FetchContent`, and workflow-level `paths-ignore` vs. `classify` + `linux-ci-gate`.

## Testing & Verification Plan

1. **Local WSL2 Ubuntu 24.04 Verification (pre-push):**
   - Run `bash -n` on all `tools/ci/linux/*.sh` and execute `check_docs_hygiene.sh`, `install_vulkan_sdk.sh` (into a clean temp prefix verifying SHA-256 extraction), `run_tier1.sh`, `run_tier2.sh`, and `run_tier3.sh` end-to-end against `/root/atlantis-build-debug` and `/root/atlantis-build-release` (`DISPLAY` unset, `ATLANTIS_VVL_FATAL=1`, `VVL = 0`).
2. **Live GitHub Actions Verification (on the implementing PR):**
   - Push PR branch and confirm `.github/workflows/linux-ci.yml` executes live on GitHub-hosted `ubuntu-24.04` runners and turns **100% green** across `classify`, `docs-hygiene`, `linux-debug-verify`, `linux-release-sdk`, and `linux-ci-gate` (recording exact run URL and job timings in the PR).
3. **Regression Guard:**
   - Zero C++/C#/CMake engine source edits; verify `git diff --check` clean and `atlantis_runtime --gate --applies` confirms `applies: false` (docs/CI scripts only).

## Risks & Open Questions

- **Three pre-existing `main` Tier 1 failures excluded by `run_tier1.sh`:**
  1. `no public header outside the profile headers names a profiling build option` (`src/rhi/include/atlantis/rhi/device.h:122` comment mentions `ATLANTIS_PROFILING`)
  2. `schema: TypeIds, FieldIds and type names are unique across modules` (`tests/world/schema_uniqueness_tests.cpp:22` expects `42`, actual `43`)
  3. `assets: the assembled build catalog is projected completely without loading artifacts` (and `Atlantis.Mcp.Tests --integration` check 46/47: `107 vs 114` — 7 VFX catalog records skipped by `AssetHost`)
  *Mitigation:* Exclude only these 3 exact test names (plus the 2 permanent Windows-Editor UCRT `libm` vector tests) in `tools/ci/linux/run_tier1.sh` with explicit comments; remove each exclusion as its dedicated follow-up fix PR merges.
- **GitHub-hosted `ubuntu-24.04` cold-build duration & disk space:** Full Debug (`1,200+` targets) + 206 Slang shaders on 4 vCPU could approach 15–20 min cold and consume several GB. *Mitigation:* Split Debug and Release into parallel jobs, use minimal Vulkan SDK extraction (`457 MB` vs `1.8 GB`), enable `ccache` + `FETCHCONTENT_BASE_DIR` caching, and print `df -h` + `ccache -s` in logs so sizing is observable on the first live PR run.
- **Ubuntu 24.04 Mesa `lavapipe` version variance vs. WSL2:** GitHub's `ubuntu-24.04` apt package may carry a slightly older/newer Mesa `lavapipe` than local WSL2 `25.2.8`. *Mitigation:* Live verification on GitHub Actions PR run validates actual runner `lavapipe` + `ATLANTIS_VVL_FATAL=1` before merge.

## Out of Scope / Future Work

- **Windows CI Spec:** Windows `windows-latest` build/unit/SDK CI + optional self-hosted GPU runner for hardware golden regression and Bistro performance gate.
- **Android CI Spec:** Linux-hosted Android NDK `arm64-v8a` cross-compilation (`libatlantis_runtime_host.a` + `libatlantis_runtime_capi.so`) and APK packaging CI.
- **Clang Linux & Static Analysis:** Secondary Clang 18 build job and optional `clang-format`/`clang-tidy` checks.
- **Branch Protection Configuration:** Enabling `linux-ci-gate` as a required status check on `main` (human repository setting).
