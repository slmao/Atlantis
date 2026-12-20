#include "vulkan_compute_pipeline.h"

#include <utility>

namespace atlantis::vulkan_backend::detail {

VulkanComputePipeline::VulkanComputePipeline(VkDevice device, VkPipeline pipeline, VkPipelineLayout pipelineLayout,
                                             VkDescriptorSetLayout descriptorSetLayout,
                                             std::vector<atlantis::rhi::ComputeBindingDesc> bindings,
                                             std::size_t pushConstantSizeBytes)
    : device_(device),
      pipeline_(pipeline),
      pipelineLayout_(pipelineLayout),
      descriptorSetLayout_(descriptorSetLayout),
      bindings_(std::move(bindings)),
      pushConstantSizeBytes_(pushConstantSizeBytes) {}

VulkanComputePipeline::~VulkanComputePipeline() {
  vkDestroyPipeline(device_, pipeline_, nullptr);
  vkDestroyDescriptorSetLayout(device_, descriptorSetLayout_, nullptr);
  vkDestroyPipelineLayout(device_, pipelineLayout_, nullptr);
}

}  // namespace atlantis::vulkan_backend::detail
