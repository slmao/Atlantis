#pragma once

#include <array>
#include <cstdint>
#include <optional>
#include <span>
#include <vector>

namespace atlantis::renderer {

// Plan 0042 Milestone 3 (Spec 0042 R7, ADR-0090 Decision 2, Plan 0042 P3),
// extended by Spec 0198 / ADR 0239 D1-D2 and Spec 0261 / ADR 0298 D2:
// plain-data view of one draw item used for culling and deterministic state
// sorting without a Device, Pipeline, or Material. Legacy callers leaving
// visible=true, alphaMasked=false, additive=false, and ranks=0 observe exact
// unchanged caller order for non-blended items.
struct DrawSortInput {
  bool blended = false;
  std::array<float, 3> worldSortPoint{};
  bool visible = true;
  bool alphaMasked = false;
  std::uint32_t pipelineRank = 0;
  std::uint32_t materialRank = 0;
  std::uint32_t meshRank = 0;
  bool additive = false;
};

// Returns every visible index of `items` exactly once, in 3-phase draw order:
// 1. Every visible non-transparent item stably sorted by
//    (alphaMasked [Opaque=0, Mask=1], pipelineRank, materialRank, meshRank),
//    with equal keys keeping input order (100% deterministic, ASLR-independent).
// 2. Every visible Blend item farthest-first by squared distance from
//    cameraWorldPosition to its worldSortPoint, equal distances keeping input
//    order (ADR-0090 Decision 2).
// 3. Every visible Additive item stably sorted by
//    (pipelineRank, materialRank, meshRank), equal keys keeping input order
//    (Spec 0261 R3 / ADR 0298 D2).
// Pure; not thread-affine.
//
// Precondition (ATLANTIS_CHECK_MSG): cameraWorldPosition has a value
// whenever any visible item is Blend (blended && !additive). With no value and
// no visible Blend item the camera is never read, so opaque-only and
// additive-only callers need not supply one. If the check is handled without
// aborting (a test failure handler), the Blend items keep input order.
[[nodiscard]] std::vector<std::uint32_t> computeDrawOrder(
    std::span<const DrawSortInput> items, const std::optional<std::array<float, 3>>& cameraWorldPosition);

// Spec 0198 / ADR 0239 D2, extended by Spec 0390 / ADR 0415 D2: plain-data view
// of one directional shadow caster. Legacy callers leaving pipelineRank=0 keep
// exact meshRank-only ordering.
struct ShadowCasterSortInput {
  bool visible = true;
  std::uint32_t meshRank = 0;
  std::uint32_t pipelineRank = 0;
};

// Returns every visible index of `items` stably sorted by (pipelineRank, meshRank),
// preserving caller order within ties. Pure; not thread-affine.
[[nodiscard]] std::vector<std::uint32_t> computeShadowCasterOrder(std::span<const ShadowCasterSortInput> items);

}  // namespace atlantis::renderer
