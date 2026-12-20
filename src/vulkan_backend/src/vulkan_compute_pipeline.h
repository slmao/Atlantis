#pragma once

#include <cstddef>
#include <vector>

#include <vulkan/vulkan_core.h>

#include <atlantis/rhi/compute_pipeline.h>
#include <atlantis/rhi/types.h>

namespace atlantis::vulkan_backend::detail {

// Owns VkPipeline, VkPipelineLayout, and VkDescriptorSetLayout for one compute pipeline (ADR 0294).
// Descriptor sets are allocated transiently per-CommandList on dispatch, never owned here.
class VulkanComputePipeline final : public atlantis::rhi::ComputePipeline {
 public:
  VulkanComputePipeline(VkDevice device, VkPipeline pipeline, VkPipelineLayout pipelineLayout,
                        VkDescriptorSetLayout descriptorSetLayout,
                        std::vector<atlantis::rhi::ComputeBindingDesc> bindings,
                        std::size_t pushConstantSizeBytes);
  ~VulkanComputePipeline() override;

  VulkanComputePipeline(const VulkanComputePipeline&) = delete;
  VulkanComputePipeline& operator=(const VulkanComputePipeline&) = delete;
  VulkanComputePipeline(VulkanComputePipeline&&) = delete;
  VulkanComputePipeline& operator=(VulkanComputePipeline&&) = delete;

  [[nodiscard]] VkPipeline vkPipeline() const noexcept { return pipeline_; }
  [[nodiscard]] VkPipelineLayout pipelineLayout() const noexcept { return pipelineLayout_; }
  [[nodiscard]] VkDescriptorSetLayout descriptorSetLayout() const noexcept { return descriptorSetLayout_; }
  [[nodiscard]] const std::vector<atlantis::rhi::ComputeBindingDesc>& bindings() const noexcept { return bindings_; }
  [[nodiscard]] std::size_t pushConstantSizeBytes() const noexcept { return pushConstantSizeBytes_; }

 private:
  VkDevice device_;
  VkPipeline pipeline_;
  VkPipelineLayout pipelineLayout_;
  VkDescriptorSetLayout descriptorSetLayout_;
  std::vector<atlantis::rhi::ComputeBindingDesc> bindings_;
  std::size_t pushConstantSizeBytes_;
};

}  // namespace atlantis::vulkan_backend::detail
