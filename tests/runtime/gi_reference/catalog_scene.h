#pragma once

#include <atlantis/asset_system/static_mesh_asset_data.h>
#include <atlantis/renderer/diffuse_gi.h>
#include <atlantis/runtime/scene_extraction.h>
#include <atlantis/runtime/scene_load.h>

#include <array>
#include <cstddef>
#include <cstdint>
#include <filesystem>
#include <string>
#include <vector>

#include "gi_reference_io.h"
#include "triangle_reference.h"

namespace atlantis::gi_reference {

struct ReferenceVertex60 {
  float pos[3];
  float color[3];
  float uv[2];
  float normal[3];
  float tangent[4];
};
static_assert(sizeof(ReferenceVertex60) == 60U);

struct ReferenceSurfaceMesh {
  std::int32_t surfaceId = -1;
  std::uint32_t materialIndex = 0;
  std::array<float, 3> albedo{0.73f, 0.73f, 0.73f};
  bool pureMetal = false;
  bool doubleSided = false;
  std::vector<ReferenceVertex60> vertices;
  std::vector<std::uint32_t> indices;
  atlantis::runtime::PickMeshGeometry pickGeom;
};

struct LoadedReferenceScene {
  std::string caseName;
  std::string cameraName;
  TriangleSceneData triScene;
  TriangleCamera camera;
  std::array<float, 16> cameraWorldMatrix{};
  CaptureInputIdentity inputIdentity;
  std::string inputId;
  atlantis::renderer::WorldProbeGridConfig nearGridConfig{};
  std::vector<ReferenceSurfaceMesh> surfaces;
  atlantis::runtime::FrameLightingData frameLighting{};
  float directionalShadowDepthOffset = 0.0f;
  float directionalShadowWidth = 16.0f;
  float directionalShadowCascadeDistance = 0.0f;
  std::string gpuLightShadowPairing = "none";
  std::size_t instanceCount = 0;
  std::size_t pureMetalInstanceCount = 0;
  std::size_t diffuseReceiverInstanceCount = 0;
  std::size_t triangleCount = 0;
  std::size_t skippedZeroAreaTriangles = 0;
};

// Canonical repository GUIDs used by Spec 0370 Wave 21B.
inline constexpr const char* kPbrSphereMeshGuid = "da09198f-d590-44f3-9049-ba5b43fe76cd";
inline constexpr const char* kPbrMaterialDemoSceneGuid = "780ac134-4b99-423c-a89c-3b4f19b73b85";

// Decodes location-0 Float3 positions and 16-bit or 32-bit indices from a cooked StaticMeshAssetData (CPU-only).
[[nodiscard]] bool extractStaticMeshGeometryCpu(const atlantis::asset_system::StaticMeshAssetData& mesh,
                                                std::string_view assetLabel,
                                                std::vector<std::array<float, 3>>& outPositions,
                                                std::vector<std::uint32_t>& outIndices, std::string& outError);

// Canonical 96^3 [-3,+3]^3 m Near surface-cache config shared by cornell, cornell_partition, and mesh_room.
[[nodiscard]] atlantis::renderer::WorldProbeGridConfig makeCanonicalCornellGridConfig() noexcept;

// Builds a built-in scene ("cornell", "cornell_partition", or "mesh_room") on CPU without any Vulkan Device.
[[nodiscard]] bool loadBuiltInReferenceScene(std::string_view sceneName, std::string_view caseNameOverride,
                                             std::string_view cameraName, int width, int height, double lightScale,
                                             double partitionThickness, const std::filesystem::path& catalogPath,
                                             LoadedReferenceScene& outScene, std::string& outError);

// Filters active area lights (radiance > 0) and packs up to kMaxAreaLights (16); returns false on overflow (P0-1).
[[nodiscard]] bool convertAreaLightsGpu(std::span<const TriangleAreaLight> areaLights,
                                        std::vector<atlantis::renderer::AreaLightGpu>& outLights,
                                        std::string& outError);

// Loads a cooked catalog scene by GUID purely on CPU (zero Vulkan Device init), enforcing representative_lambert_v1.
[[nodiscard]] bool loadCatalogReferenceScene(const std::filesystem::path& catalogPath, std::string_view sceneGuidStr,
                                             std::string_view caseNameOverride, std::string_view cameraName, int width,
                                             int height, double lightScale, LoadedReferenceScene& outScene,
                                             std::string& outError);

}  // namespace atlantis::gi_reference
