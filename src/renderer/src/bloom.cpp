#include <atlantis/renderer/bloom.h>

#include <atlantis/profile.h>

#include <string>

#include <atlantis/assert.h>

#include <algorithm>
#include <utility>

namespace atlantis::renderer {

std::array<atlantis::rhi::Extent2D, kBloomLevelCount> bloomLevelExtents(atlantis::rhi::Extent2D hdrExtent) {
  std::array<atlantis::rhi::Extent2D, kBloomLevelCount> extents{};
  atlantis::rhi::Extent2D current = hdrExtent;
  for (atlantis::rhi::Extent2D& level : extents) {
    current = {std::max(1U, current.width / 2), std::max(1U, current.height / 2)};
    level = current;
  }
  return extents;
}

atlantis::rhi::HdrColorTarget& BloomTargets::downsampleTarget(std::size_t level) const {
  ATLANTIS_CHECK_MSG(level < downsample_.size(), "BloomTargets::downsampleTarget(): level out of range");
  return *downsample_[level];
}

atlantis::rhi::HdrColorTarget& BloomTargets::upsampleTarget(std::size_t level) const {
  ATLANTIS_CHECK_MSG(level < upsample_.size(), "BloomTargets::upsampleTarget(): level out of range");
  return *upsample_[level];
}

atlantis::Result<BloomTargets, CreateBloomTargetsError> createBloomTargets(atlantis::rhi::Device& device,
                                                                          atlantis::rhi::Extent2D hdrExtent,
                                                                          std::uint64_t* remainingBytes,
                                                                          bool allocateComposite) {
  using ResultT = atlantis::Result<BloomTargets, CreateBloomTargetsError>;
  if (hdrExtent.width == 0 || hdrExtent.height == 0) return ResultT::Err(CreateBloomTargetsError::ZeroExtent);

  // Built into a local bundle and returned only once complete, so a
  // failure part-way releases whatever was already created.
  BloomTargets targets;
  targets.extent_ = hdrExtent;
  const auto levelExtents = bloomLevelExtents(hdrExtent);
  const auto create = [&device, remainingBytes](atlantis::rhi::Extent2D extent,
                                std::string_view debugName) -> std::unique_ptr<atlantis::rhi::HdrColorTarget> {
    atlantis::rhi::AllocationLimit limit{remainingBytes ? *remainingBytes : 0};
    auto result = device.createHdrColorTarget(
        {.extent = extent, .debugName = debugName, .allocation = remainingBytes ? &limit : nullptr});
    if (result.isErr()) return nullptr;
    if (remainingBytes) *remainingBytes -= limit.committedBytes;
    return std::move(result.value());
  };
  for (std::size_t level = 0; level < kBloomLevelCount; ++level) {
    targets.downsample_[level] = create(levelExtents[level], ATL_DEBUG_NAME("bloom_d" + std::to_string(level + 1)));
    if (!targets.downsample_[level]) return ResultT::Err(CreateBloomTargetsError::TargetCreationFailed);
  }
  for (std::size_t level = 0; level + 1 < kBloomLevelCount; ++level) {
    targets.upsample_[level] = create(levelExtents[level], ATL_DEBUG_NAME("bloom_u" + std::to_string(level + 1)));
    if (!targets.upsample_[level]) return ResultT::Err(CreateBloomTargetsError::TargetCreationFailed);
  }
  if (allocateComposite) {
    targets.composite_ = create(hdrExtent, ATL_DEBUG_NAME("bloom_composite"));
    if (!targets.composite_) return ResultT::Err(CreateBloomTargetsError::TargetCreationFailed);
  }

  auto samplerResult = device.createSampler({.filter = atlantis::rhi::Filter::Linear,
                                             .addressMode = atlantis::rhi::AddressMode::ClampToEdge,
                                             .debugName = ATL_DEBUG_NAME("bloom_sampler")});
  if (samplerResult.isErr()) return ResultT::Err(CreateBloomTargetsError::SamplerCreationFailed);
  targets.sampler_ = std::move(samplerResult.value());
  return ResultT::Ok(std::move(targets));
}

}  // namespace atlantis::renderer
