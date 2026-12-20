#pragma once

namespace atlantis::rhi {

// Opaque compute pipeline (ADR 0294). Move-only, single-owner, caller-thread-only.
class ComputePipeline {
 public:
  virtual ~ComputePipeline() = default;
};

}  // namespace atlantis::rhi
