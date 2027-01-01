#include <atlantis/rhi/device.h>
#include <atlantis/rhi/types.h>

namespace atlantis::rhi {

DeviceInfo::DeviceInfo() = default;
DeviceInfo::DeviceInfo(const DeviceInfo&) = default;
DeviceInfo::DeviceInfo(DeviceInfo&&) noexcept = default;
DeviceInfo& DeviceInfo::operator=(const DeviceInfo&) = default;
DeviceInfo& DeviceInfo::operator=(DeviceInfo&&) noexcept = default;
DeviceInfo::~DeviceInfo() = default;

bool operator==(const DeviceInfo& lhs, const DeviceInfo& rhs) {
  return lhs.gpuName == rhs.gpuName && lhs.driverInfo == rhs.driverInfo && lhs.apiVersion == rhs.apiVersion &&
         lhs.vendorId == rhs.vendorId && lhs.deviceId == rhs.deviceId;
}

DeviceInfo Device::deviceInfo() const {
  return {};
}

bool operator==(const Extent2D& lhs, const Extent2D& rhs) {
  return lhs.width == rhs.width && lhs.height == rhs.height;
}

bool operator==(const ClearColorValue& lhs, const ClearColorValue& rhs) {
  return lhs.r == rhs.r && lhs.g == rhs.g && lhs.b == rhs.b && lhs.a == rhs.a;
}

bool operator==(const BufferCreateParams& lhs, const BufferCreateParams& rhs) {
  return lhs.purpose == rhs.purpose && lhs.sizeBytes == rhs.sizeBytes && lhs.indexType == rhs.indexType &&
         lhs.memoryUsage == rhs.memoryUsage;
}

bool operator==(const TextureCreateParams& lhs, const TextureCreateParams& rhs) {
  return lhs.extent == rhs.extent && lhs.format == rhs.format && lhs.sampled == rhs.sampled;
}

bool operator==(const SampledTextureCreateParams& lhs, const SampledTextureCreateParams& rhs) {
  return lhs.extent == rhs.extent && lhs.format == rhs.format && lhs.dimension == rhs.dimension &&
         lhs.mipLevelCount == rhs.mipLevelCount && lhs.arrayLayerCount == rhs.arrayLayerCount;
}

bool operator==(const SamplerCreateParams& lhs, const SamplerCreateParams& rhs) {
  return lhs.filter == rhs.filter && lhs.addressMode == rhs.addressMode && lhs.mipFilter == rhs.mipFilter &&
         lhs.minLod == rhs.minLod && lhs.maxLod == rhs.maxLod;
}

bool operator==(const SampledTextureUploadRegion& lhs, const SampledTextureUploadRegion& rhs) {
  return lhs.bufferOffsetBytes == rhs.bufferOffsetBytes && lhs.mipLevel == rhs.mipLevel &&
         lhs.arrayLayer == rhs.arrayLayer && lhs.extent == rhs.extent;
}

bool operator==(const OffscreenTargetCreateParams& lhs, const OffscreenTargetCreateParams& rhs) {
  return lhs.extent == rhs.extent && lhs.format == rhs.format && lhs.sampled == rhs.sampled;
}

bool operator==(const HdrColorTargetCreateParams& lhs, const HdrColorTargetCreateParams& rhs) {
  return lhs.extent == rhs.extent && lhs.format == rhs.format;
}

bool operator==(const ShadowMapCreateParams& lhs, const ShadowMapCreateParams& rhs) {
  return lhs.extent == rhs.extent && lhs.format == rhs.format;
}

bool operator==(const VertexAttribute& lhs, const VertexAttribute& rhs) {
  return lhs.location == rhs.location && lhs.offsetBytes == rhs.offsetBytes && lhs.format == rhs.format;
}

bool operator==(const VertexInputLayout& lhs, const VertexInputLayout& rhs) {
  return lhs.strideBytes == rhs.strideBytes && lhs.attributes == rhs.attributes &&
         lhs.instanceStrideBytes == rhs.instanceStrideBytes && lhs.instanceAttributes == rhs.instanceAttributes &&
         lhs.secondaryVertexStrideBytes == rhs.secondaryVertexStrideBytes &&
         lhs.secondaryVertexAttributes == rhs.secondaryVertexAttributes;
}

bool operator==(const SpecializationConstant& lhs, const SpecializationConstant& rhs) {
  return lhs.constantId == rhs.constantId && lhs.value == rhs.value;
}

}  // namespace atlantis::rhi
