#include <atlantis/renderer/mesh.h>

#include <algorithm>
#include <cmath>
#include <cstring>
#include <string>
#include <limits>

#include <atlantis/assert.h>

#include "mesh_bounds.h"

namespace atlantis::renderer {

Mesh::Mesh(std::unique_ptr<atlantis::rhi::Buffer> vertexBuffer, std::unique_ptr<atlantis::rhi::Buffer> indexBuffer,
           std::uint32_t indexCount, std::array<float, 3> localBoundsCentre,
           std::optional<MeshLocalBounds> localBounds, std::vector<MeshIndexBounds> indexBounds,
           std::uint32_t vertexStrideBytes, std::optional<std::uint32_t> uvOffsetBytes) noexcept
    : vertexBuffer_(std::move(vertexBuffer)),
      indexBuffer_(std::move(indexBuffer)),
      indexCount_(indexCount),
      localBoundsCentre_(localBoundsCentre),
      localBounds_(localBounds),
      indexBounds_(std::move(indexBounds)),
      vertexStrideBytes_(vertexStrideBytes),
      uvOffsetBytes_(uvOffsetBytes) {}

static std::optional<std::uint32_t> extractUvOffsetBytes(const atlantis::rhi::VertexInputLayout& layout) noexcept {
  for (const auto& attr : layout.attributes) {
    if (attr.location == 1U && attr.format == atlantis::rhi::VertexAttributeFormat::Float2 &&
        attr.offsetBytes + 2U * sizeof(float) <= layout.strideBytes) {
      return attr.offsetBytes;
    }
  }
  return std::nullopt;
}

static std::optional<MeshLocalBounds> computeLocalBounds(const atlantis::rhi::VertexInputLayout& layout,
                                                        const void* vertexData, std::size_t vertexDataSizeBytes) {
  if (layout.strideBytes == 0) {
    ATLANTIS_CHECK_MSG(false, "createMesh(): the vertex layout must have a non-zero stride");
    return {};
  }
  if (vertexDataSizeBytes % layout.strideBytes != 0) {
    ATLANTIS_CHECK_MSG(false, "createMesh(): the vertex data size must be a multiple of the layout stride");
    return {};
  }
  const auto position = std::find_if(layout.attributes.begin(), layout.attributes.end(),
                                     [](const atlantis::rhi::VertexAttribute& attribute) { return attribute.location == 0; });
  if (position == layout.attributes.end() || position->format != atlantis::rhi::VertexAttributeFormat::Float3 ||
      position->offsetBytes + 3 * sizeof(float) > layout.strideBytes) {
    ATLANTIS_CHECK_MSG(false, "createMesh(): the vertex layout must place a Float3 position at location 0");
    return {};
  }

  const std::size_t vertexCount = vertexDataSizeBytes / layout.strideBytes;
  if (vertexCount == 0) return {};
  std::array<float, 3> minimum{std::numeric_limits<float>::max(), std::numeric_limits<float>::max(),
                               std::numeric_limits<float>::max()};
  std::array<float, 3> maximum{std::numeric_limits<float>::lowest(), std::numeric_limits<float>::lowest(),
                               std::numeric_limits<float>::lowest()};
  const auto* bytes = static_cast<const unsigned char*>(vertexData);
  for (std::size_t v = 0; v < vertexCount; ++v) {
    float xyz[3];
    std::memcpy(xyz, bytes + v * layout.strideBytes + position->offsetBytes, sizeof(xyz));
    for (std::size_t axis = 0; axis < 3; ++axis) {
      if (!std::isfinite(xyz[axis])) return {};
      minimum[axis] = std::min(minimum[axis], xyz[axis]);
      maximum[axis] = std::max(maximum[axis], xyz[axis]);
    }
  }
  return MeshLocalBounds{minimum, maximum};
}

static std::array<float, 3> centre(const std::optional<MeshLocalBounds>& bounds) {
  if (!bounds) return {};
  const auto& [minimum, maximum] = *bounds;
  return {(minimum[0] + maximum[0]) * 0.5f, (minimum[1] + maximum[1]) * 0.5f, (minimum[2] + maximum[2]) * 0.5f};
}

// Large batches can straddle several atlas faces even when only a small
// part of a building or road surface can cast into one face. Keep bounds
// for sequential, triangle-aligned spans of the original index buffer.
template <typename Index>
static std::vector<MeshIndexBounds> buildIndexBounds(const atlantis::rhi::VertexInputLayout& layout,
                                                     const void* vertexData, std::size_t vertexDataSizeBytes,
                                                     const Index* indices, std::uint32_t indexCount,
                                                     const std::optional<MeshLocalBounds>& localBounds) {
  constexpr std::uint32_t kIndicesPerSpan = 512 * 3;
  if (!localBounds || indexCount < 4 * kIndicesPerSpan || indexCount % 3 != 0) return {};
  const auto position = std::find_if(layout.attributes.begin(), layout.attributes.end(),
      [](const auto& attribute) { return attribute.location == 0; });
  const auto* bytes = static_cast<const unsigned char*>(vertexData) + position->offsetBytes;
  const auto vertexCount = vertexDataSizeBytes / layout.strideBytes;
  std::vector<MeshIndexBounds> result;
  result.reserve((indexCount - 1) / kIndicesPerSpan + 1);
  for (std::uint32_t first = 0; first < indexCount;) {
    const auto count = std::min(kIndicesPerSpan, indexCount - first);
    MeshLocalBounds bounds{localBounds->maximum, localBounds->minimum};
    for (std::uint32_t offset = 0; offset < count; ++offset) {
      const auto vertex = static_cast<std::size_t>(indices[first + offset]);
      if (vertex >= vertexCount) return {};
      std::array<float, 3> xyz;
      std::memcpy(xyz.data(), bytes + vertex * layout.strideBytes, sizeof(xyz));
      for (std::size_t axis = 0; axis < xyz.size(); ++axis) {
        bounds.minimum[axis] = std::min(bounds.minimum[axis], xyz[axis]);
        bounds.maximum[axis] = std::max(bounds.maximum[axis], xyz[axis]);
      }
    }
    result.push_back({bounds, first, count});
    first += count;
  }
  return result;
}

std::array<float, 3> computeLocalBoundsCentre(const atlantis::rhi::VertexInputLayout& layout, const void* vertexData,
                                             std::size_t vertexDataSizeBytes) {
  return centre(computeLocalBounds(layout, vertexData, vertexDataSizeBytes));
}

atlantis::Result<Mesh, CreateMeshError> createMesh(atlantis::rhi::Device& device,
                                                    atlantis::rhi::VertexInputLayout layout, const void* vertexData,
                                                    std::size_t vertexDataSizeBytes, const std::uint16_t* indices,
                                                    std::uint32_t indexCount, std::string_view debugName) {
  using ResultT = atlantis::Result<Mesh, CreateMeshError>;

  // The layout is inspected exactly once, here at creation, to compute
  // the bounds centre (its stride and location-0 position offset only --
  // computeLocalBoundsCentre()); it is never re-inspected or stored. RHI
  // still does not parse or reflect vertex layouts (ADR-0027). Plan 0042
  // Milestone 3 (Q2): a narrow ADR-0027-adjacent invariant correction,
  // human-ruled 2026-09-23.
  const auto localBounds = computeLocalBounds(layout, vertexData, vertexDataSizeBytes);

  const std::string vertexName = debugName.empty() ? std::string() : std::string(debugName) + "/vertices";
  const std::string indexName = debugName.empty() ? std::string() : std::string(debugName) + "/indices";
  auto vertexBufferResult = device.createBuffer(
      {.purpose = atlantis::rhi::BufferPurpose::Vertex, .sizeBytes = vertexDataSizeBytes, .debugName = vertexName});
  if (vertexBufferResult.isErr()) {
    return ResultT::Err(CreateMeshError::VertexBufferCreationFailed);
  }
  std::unique_ptr<atlantis::rhi::Buffer> vertexBuffer = std::move(vertexBufferResult.value());
  std::memcpy(vertexBuffer->mappedData(), vertexData, vertexDataSizeBytes);

  const std::size_t indexDataSizeBytes = static_cast<std::size_t>(indexCount) * sizeof(std::uint16_t);
  auto indexBufferResult =
      device.createBuffer({.purpose = atlantis::rhi::BufferPurpose::Index,
                           .sizeBytes = indexDataSizeBytes,
                           .debugName = indexName});
  if (indexBufferResult.isErr()) {
    return ResultT::Err(CreateMeshError::IndexBufferCreationFailed);
  }
  std::unique_ptr<atlantis::rhi::Buffer> indexBuffer = std::move(indexBufferResult.value());
  std::memcpy(indexBuffer->mappedData(), indices, indexDataSizeBytes);

  return ResultT::Ok(Mesh(std::move(vertexBuffer), std::move(indexBuffer), indexCount, centre(localBounds), localBounds,
      buildIndexBounds(layout, vertexData, vertexDataSizeBytes, indices, indexCount, localBounds),
      layout.strideBytes, extractUvOffsetBytes(layout)));
}


// Plan 0039 P4: a deliberate near-copy of the overload above rather than
// a shared helper taking an index stride. The u16 body must stay
// provably untouched for Spec 0039's "the 16-bit path is byte-identical"
// claim, and a shared helper would turn that from a diff into a reading
// exercise. The two differences are marked.
atlantis::Result<Mesh, CreateMeshError> createMesh(atlantis::rhi::Device& device,
                                                    atlantis::rhi::VertexInputLayout layout, const void* vertexData,
                                                    std::size_t vertexDataSizeBytes, const std::uint32_t* indices,
                                                    std::uint32_t indexCount, std::string_view debugName) {
  using ResultT = atlantis::Result<Mesh, CreateMeshError>;

  // As in the overload above: the layout's single, creation-time use.
  const auto localBounds = computeLocalBounds(layout, vertexData, vertexDataSizeBytes);

  const std::string vertexName = debugName.empty() ? std::string() : std::string(debugName) + "/vertices";
  const std::string indexName = debugName.empty() ? std::string() : std::string(debugName) + "/indices";
  auto vertexBufferResult = device.createBuffer(
      {.purpose = atlantis::rhi::BufferPurpose::Vertex, .sizeBytes = vertexDataSizeBytes, .debugName = vertexName});
  if (vertexBufferResult.isErr()) {
    return ResultT::Err(CreateMeshError::VertexBufferCreationFailed);
  }
  std::unique_ptr<atlantis::rhi::Buffer> vertexBuffer = std::move(vertexBufferResult.value());
  std::memcpy(vertexBuffer->mappedData(), vertexData, vertexDataSizeBytes);

  // Difference 1: four bytes per index, not two.
  const std::size_t indexDataSizeBytes = static_cast<std::size_t>(indexCount) * sizeof(std::uint32_t);
  // Difference 2: the Buffer records the width its bytes were written
  // at, so VulkanCommandList::bindIndexBuffer() binds VK_INDEX_TYPE_UINT32
  // without this call site or any bind site saying so.
  auto indexBufferResult = device.createBuffer({.purpose = atlantis::rhi::BufferPurpose::Index,
                                                 .sizeBytes = indexDataSizeBytes,
                                                 .indexType = atlantis::rhi::IndexType::Uint32,
                                                 .debugName = indexName});
  if (indexBufferResult.isErr()) {
    return ResultT::Err(CreateMeshError::IndexBufferCreationFailed);
  }
  std::unique_ptr<atlantis::rhi::Buffer> indexBuffer = std::move(indexBufferResult.value());
  std::memcpy(indexBuffer->mappedData(), indices, indexDataSizeBytes);

  return ResultT::Ok(Mesh(std::move(vertexBuffer), std::move(indexBuffer), indexCount, centre(localBounds), localBounds,
      buildIndexBounds(layout, vertexData, vertexDataSizeBytes, indices, indexCount, localBounds),
      layout.strideBytes, extractUvOffsetBytes(layout)));
}

}  // namespace atlantis::renderer
