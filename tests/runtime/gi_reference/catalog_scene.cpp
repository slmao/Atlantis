#include "catalog_scene.h"

#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/asset_system/load.h>
#include <atlantis/asset_system/load_material.h>
#include <atlantis/asset_system/load_texture.h>
#include <atlantis/asset_system/material_types.h>
#include <atlantis/asset_system/mesh_artifact.h>
#include <atlantis/asset_system/texture_types.h>
#include <atlantis/world/scene_instantiation.h>

#include <algorithm>
#include <bit>
#include <cmath>
#include <cstring>
#include <limits>
#include <unordered_map>

#include "cornell_scene.h"
#include "diffuse_gi_voxelizer.h"

namespace atlantis::gi_reference {

namespace {

using atlantis::asset_system::AssetCatalog;
using atlantis::asset_system::AssetCatalogRecord;
using atlantis::asset_system::AssetGuid;
using atlantis::asset_system::AssetId;
using atlantis::asset_system::CatalogAssetType;
using atlantis::asset_system::MaterialAlphaMode;
using atlantis::asset_system::MaterialAssetData;
using atlantis::asset_system::MaterialKind;
using atlantis::asset_system::MeshIndexType;
using atlantis::asset_system::StaticMeshAssetData;
using atlantis::asset_system::TextureAssetData;
using atlantis::diffuse_gi_oracle::CornellCamera;
using atlantis::diffuse_gi_oracle::CornellRect;
using atlantis::diffuse_gi_oracle::CornellScene;
using atlantis::diffuse_gi_oracle::kPi;
using atlantis::diffuse_gi_oracle::kRoomHalf;
using atlantis::diffuse_gi_oracle::makeCanonicalCornellScene;
using atlantis::renderer::WorldProbeGridConfig;

constexpr double kMaxCatalogNearSpanMeters = 32.0;

std::array<float, 16> cameraWorldFromView(const std::array<float, 16>& view, Vec3d eye) noexcept {
  return {view[0], view[4], view[8],  0.0f, view[1], view[5], view[9],  0.0f,
          view[2], view[6], view[10], 0.0f, static_cast<float>(eye.x), static_cast<float>(eye.y),
          static_cast<float>(eye.z), 1.0f};
}

std::string_view materialKindName(MaterialKind k) noexcept {
  switch (k) {
    case MaterialKind::UnlitTextured: return "UnlitTextured";
    case MaterialKind::LitTextured: return "LitTextured";
    case MaterialKind::PbrDirectLit: return "PbrDirectLit";
    case MaterialKind::PbrClearcoat: return "PbrClearcoat";
    case MaterialKind::PbrSheen: return "PbrSheen";
    case MaterialKind::PbrAnisotropic: return "PbrAnisotropic";
    case MaterialKind::PbrTerrainSplat: return "PbrTerrainSplat";
    case MaterialKind::PbrTerrainSplatArray: return "PbrTerrainSplatArray";
  }
  return "Unknown";
}

std::string_view alphaModeName(MaterialAlphaMode m) noexcept {
  switch (m) {
    case MaterialAlphaMode::Opaque: return "Opaque";
    case MaterialAlphaMode::Mask: return "Mask";
    case MaterialAlphaMode::Blend: return "Blend";
    case MaterialAlphaMode::Additive: return "Additive";
  }
  return "Unknown";
}

// Emits flat-normal GPU vertices and world-space PickMeshGeometry directly from accepted TrianglePrimitives.
ReferenceSurfaceMesh buildSurfaceMeshFromTriangles(std::span<const TrianglePrimitive> tris, std::int32_t surfaceId,
                                                   std::uint32_t materialIndex, const TriangleMaterial& mat) {
  ReferenceSurfaceMesh out{};
  out.surfaceId = surfaceId;
  out.materialIndex = materialIndex;
  out.albedo = {static_cast<float>(mat.linearAlbedo.x), static_cast<float>(mat.linearAlbedo.y),
                static_cast<float>(mat.linearAlbedo.z)};
  out.pureMetal = mat.pureMetal;
  out.doubleSided = mat.doubleSided;

  const std::size_t vCount = tris.size() * 3U;
  out.vertices.reserve(vCount);
  out.indices.reserve(vCount);
  out.pickGeom.positions.reserve(vCount);
  out.pickGeom.indices.reserve(vCount);
  out.pickGeom.localMin = {std::numeric_limits<float>::max(), std::numeric_limits<float>::max(),
                           std::numeric_limits<float>::max()};
  out.pickGeom.localMax = {std::numeric_limits<float>::lowest(), std::numeric_limits<float>::lowest(),
                           std::numeric_limits<float>::lowest()};

  for (const auto& tri : tris) {
    const Vec3d e0 = tri.p1 - tri.p0;
    const Vec3d tanDir = (e0.length() > 1e-12) ? e0.normalized() : Vec3d{1.0, 0.0, 0.0};
    const std::array<Vec3d, 3> pts{tri.p0, tri.p1, tri.p2};
    const std::array<std::array<float, 2>, 3> uvs{{{0.0f, 0.0f}, {1.0f, 0.0f}, {0.0f, 1.0f}}};
    const std::uint32_t base = static_cast<std::uint32_t>(out.vertices.size());
    for (std::size_t k = 0; k < 3U; ++k) {
      const float x = static_cast<float>(pts[k].x);
      const float y = static_cast<float>(pts[k].y);
      const float z = static_cast<float>(pts[k].z);
      out.pickGeom.positions.push_back({x, y, z});
      out.pickGeom.localMin = {std::min(out.pickGeom.localMin[0], x), std::min(out.pickGeom.localMin[1], y),
                               std::min(out.pickGeom.localMin[2], z)};
      out.pickGeom.localMax = {std::max(out.pickGeom.localMax[0], x), std::max(out.pickGeom.localMax[1], y),
                               std::max(out.pickGeom.localMax[2], z)};
      out.vertices.push_back(ReferenceVertex60{
          .pos = {x, y, z},
          .color = {1.0f, 1.0f, 1.0f},
          .uv = {uvs[k][0], uvs[k][1]},
          .normal = {static_cast<float>(tri.geomNormal.x), static_cast<float>(tri.geomNormal.y),
                     static_cast<float>(tri.geomNormal.z)},
          .tangent = {static_cast<float>(tanDir.x), static_cast<float>(tanDir.y), static_cast<float>(tanDir.z), 1.0f},
      });
      out.indices.push_back(base + static_cast<std::uint32_t>(k));
      out.pickGeom.indices.push_back(base + static_cast<std::uint32_t>(k));
    }
  }
  return out;
}

void appendRectSurface(TriangleSceneData& triScene, std::vector<ReferenceSurfaceMesh>& surfaces, const CornellRect& r,
                       std::uint32_t instanceId) {
  Vec3d c0 = r.center - r.u * r.halfU - r.v * r.halfV;
  Vec3d c1 = r.center + r.u * r.halfU - r.v * r.halfV;
  Vec3d c2 = r.center + r.u * r.halfU + r.v * r.halfV;
  Vec3d c3 = r.center - r.u * r.halfU + r.v * r.halfV;
  if ((c1 - c0).cross(c2 - c0).dot(r.normal) < 0.0) {
    std::swap(c1, c3);
  }
  const std::uint32_t matIdx = static_cast<std::uint32_t>(triScene.materials.size());
  triScene.materials.push_back(TriangleMaterial{
      .linearAlbedo = r.albedo,
      .pureMetal = false,
      .doubleSided = false,
  });

  const std::size_t startTri = triScene.triangles.size();
  auto pushTri = [&](Vec3d a, Vec3d b, Vec3d c, std::uint32_t idxOff) {
    TrianglePrimitive tp{};
    tp.p0 = a;
    tp.p1 = b;
    tp.p2 = c;
    tp.geomNormal = r.normal.normalized();
    tp.primitiveId = static_cast<std::uint32_t>(triScene.triangles.size());
    tp.instanceId = instanceId;
    tp.surfaceId = r.surfaceId;
    tp.materialIndex = matIdx;
    tp.sourceIndexOffset = idxOff;
    tp.doubleSided = false;
    triScene.triangles.push_back(tp);
  };
  pushTri(c0, c1, c2, 0U);
  pushTri(c0, c2, c3, 3U);

  surfaces.push_back(buildSurfaceMeshFromTriangles(
      std::span<const TrianglePrimitive>(triScene.triangles.data() + startTri, triScene.triangles.size() - startTri),
      r.surfaceId, matIdx, triScene.materials[matIdx]));
}

CaptureInputIdentity makeTriangleInputIdentity(const TriangleSceneData& unscaledScene, std::string_view caseName,
                                               std::string_view cameraName, const TriangleCamera& cam, int width,
                                               int height, double lightScale, std::string_view directLightPolicy) {
  CaptureInputIdentity id{};
  id.caseName = std::string(caseName);
  id.cameraName = std::string(cameraName);
  id.width = width;
  id.height = height;
  id.viewMatrix = cam.viewMatrix;
  id.projectionMatrix = cam.projectionMatrix;
  id.nearZ = cam.nearZ;
  id.farZ = cam.farZ;
  id.materialPolicy = "representative_lambert_v1";
  id.normalPolicy = "flat_triangle_world_normal";
  id.integratorModel = "single_bounce_diffuse_black_sky_v1";
  id.directLightPolicy = std::string(directLightPolicy);
  id.geometryDigest = computeTriangleGeometryDigest(unscaledScene);
  id.lightScale = lightScale;
  id.partitionThickness = 0.0;

  for (const auto& al : unscaledScene.areaLights) {
    id.areaLights.push_back(CaptureAreaLightMeta{
        .center = {al.center.x, al.center.y, al.center.z},
        .u = {al.u.x, al.u.y, al.u.z},
        .v = {al.v.x, al.v.y, al.v.z},
        .normal = {al.normal.x, al.normal.y, al.normal.z},
        .halfU = al.halfU,
        .halfV = al.halfV,
        .radiance = {al.radiance.x, al.radiance.y, al.radiance.z},
        .range = al.range,
        .twoSided = al.twoSided,
    });
  }
  for (const auto& dl : unscaledScene.directionalLights) {
    id.directionalLights.push_back(CaptureDirectionalLightMeta{
        .direction = {dl.direction.x, dl.direction.y, dl.direction.z},
        .color = {dl.color.x, dl.color.y, dl.color.z},
        .intensity = dl.intensity,
    });
  }
  for (const auto& pl : unscaledScene.pointLights) {
    id.pointLights.push_back(CapturePointLightMeta{
        .position = {pl.position.x, pl.position.y, pl.position.z},
        .range = pl.range,
        .color = {pl.color.x, pl.color.y, pl.color.z},
        .intensity = pl.intensity,
    });
  }
  return id;
}

std::string classifyGpuLightShadowPairing(const TriangleSceneData& scene) {
  const bool hasDir = !scene.directionalLights.empty();
  const bool hasPt = !scene.pointLights.empty();
  const bool hasArea = !scene.areaLights.empty();
  if (!hasDir && !hasPt && !hasArea) return "none";
  std::string out;
  auto add = [&](std::string_view part) {
    if (!out.empty()) out += "+";
    out += part;
  };
  if (hasDir) add("dir_single_shadow_map");
  if (hasPt) add("point_unshadowed");
  if (hasArea) add("area_bom_dda_2tap");
  return out;
}

bool makeCoveringNearGridConfig(const TriangleSceneData& scene, WorldProbeGridConfig& outCfg, std::string& outError) {
  if (scene.triangles.empty()) {
    outError = "Cannot derive Near surface-cache config: scene has zero valid triangles";
    return false;
  }
  Aabb3d bounds{};
  for (const auto& t : scene.triangles) {
    bounds.expand(t.p0);
    bounds.expand(t.p1);
    bounds.expand(t.p2);
  }
  if (!bounds.valid()) {
    outError = "Cannot derive Near surface-cache config: non-finite world bounds";
    return false;
  }
  const double sx = bounds.bmax.x - bounds.bmin.x;
  const double sy = bounds.bmax.y - bounds.bmin.y;
  const double sz = bounds.bmax.z - bounds.bmin.z;
  const double maxSpan = std::max({sx, sy, sz});
  if (!std::isfinite(maxSpan) || maxSpan <= 1e-6) {
    outError = "Cannot derive Near surface-cache config: degenerate zero-extent world bounds";
    return false;
  }
  if (maxSpan > kMaxCatalogNearSpanMeters) {
    outError = "unsupported: scene world span (" + std::to_string(maxSpan) +
               " m) exceeds Wave 21B single static 96^3 Near volume limit (" +
               std::to_string(kMaxCatalogNearSpanMeters) + " m)";
    return false;
  }

  const float cx = static_cast<float>(0.5 * (bounds.bmin.x + bounds.bmax.x));
  const float cy = static_cast<float>(0.5 * (bounds.bmin.y + bounds.bmax.y));
  const float cz = static_cast<float>(0.5 * (bounds.bmin.z + bounds.bmax.z));
  const float he = std::max(static_cast<float>(0.5 * maxSpan + 0.5), 2.0f);

  WorldProbeGridConfig cfg{};
  cfg.gridDims = {11U, 11U, 11U};
  cfg.spacing = (2.0f * he) / 10.0f;
  cfg.gridOrigin = {cx - 5.0f * cfg.spacing, cy - 5.0f * cfg.spacing, cz - 5.0f * cfg.spacing};
  cfg.volumeCenter = {cx, cy, cz};
  cfg.volumeHalfExtent = he;
  cfg.volumeHalfExtents = {he, he, he};
  cfg.romaResolution = 96U;
  cfg.maxSurfaceRects = 0U;
  cfg.surfaceAtlasRes = 0U;
  cfg.surfaceCount = 0U;
  cfg.useSurfaceCache = true;
  cfg.maxSurfaceRecords = 65536U;
  cfg.dMax = 2.0f * cfg.spacing;
  cfg.normalBias = 0.12f;
  cfg.viewBias = 0.06f;
  outCfg = cfg;
  return true;
}

}  // namespace

bool extractStaticMeshGeometryCpu(const StaticMeshAssetData& mesh, std::string_view assetLabel,
                                  std::vector<std::array<float, 3>>& outPositions,
                                  std::vector<std::uint32_t>& outIndices, std::string& outError) {
  outPositions.clear();
  outIndices.clear();
  const std::uint32_t stride = mesh.vertexStrideBytes();
  if (stride != atlantis::asset_system::kMeshArtifactVertexStrideBytes) {
    outError = "unsupported: mesh '" + std::string(assetLabel) + "' has vertex stride " + std::to_string(stride) +
               " (expected 60-byte static mesh layout; skinned/custom layouts unsupported in Wave 21B)";
    return false;
  }
  const auto& vb = mesh.vertexBytes();
  if (vb.empty() || (vb.size() % stride) != 0U) {
    outError = "Invalid mesh '" + std::string(assetLabel) + "': empty or misaligned vertex buffer";
    return false;
  }
  const std::size_t vCount = vb.size() / stride;
  outPositions.resize(vCount);
  for (std::size_t v = 0; v < vCount; ++v) {
    std::array<float, 3> p{};
    std::memcpy(p.data(), vb.data() + v * stride + atlantis::asset_system::kMeshArtifactPositionOffsetBytes, sizeof(p));
    if (!std::isfinite(p[0]) || !std::isfinite(p[1]) || !std::isfinite(p[2])) {
      outError = "Invalid mesh '" + std::string(assetLabel) + "': non-finite vertex position at index " +
                 std::to_string(v);
      return false;
    }
    outPositions[v] = p;
  }

  // Dispatch on exact MeshIndexType so wrong accessor ATLANTIS_CHECK is never triggered (Spec 0039 / ADR 0087).
  if (mesh.indexType() == MeshIndexType::Uint32) {
    const auto& idx32 = mesh.indices32();
    if (idx32.empty() || (idx32.size() % 3U) != 0U) {
      outError = "Invalid mesh '" + std::string(assetLabel) + "': 32-bit index count not a positive multiple of 3";
      return false;
    }
    outIndices.assign(idx32.begin(), idx32.end());
  } else {
    const auto& idx16 = mesh.indices();
    if (idx16.empty() || (idx16.size() % 3U) != 0U) {
      outError = "Invalid mesh '" + std::string(assetLabel) + "': 16-bit index count not a positive multiple of 3";
      return false;
    }
    outIndices.reserve(idx16.size());
    for (std::uint16_t idx : idx16) outIndices.push_back(static_cast<std::uint32_t>(idx));
  }
  return true;
}

WorldProbeGridConfig makeCanonicalCornellGridConfig() noexcept {
  WorldProbeGridConfig cfg{};
  cfg.gridDims = {11U, 11U, 11U};
  cfg.spacing = 0.5f;
  cfg.gridOrigin = {-2.5f, -2.5f, -2.5f};
  cfg.volumeCenter = {0.0f, 0.0f, 0.0f};
  cfg.volumeHalfExtent = 3.0f;
  cfg.volumeHalfExtents = {3.0f, 3.0f, 3.0f};
  cfg.romaResolution = 96U;
  cfg.maxSurfaceRects = 0U;
  cfg.surfaceAtlasRes = 0U;
  cfg.surfaceCount = 0U;
  cfg.useSurfaceCache = true;
  cfg.maxSurfaceRecords = 65536U;
  cfg.dMax = 1.0f;
  cfg.normalBias = 0.12f;
  cfg.viewBias = 0.06f;
  return cfg;
}

bool loadBuiltInReferenceScene(std::string_view sceneName, std::string_view caseNameOverride,
                               std::string_view cameraName, int width, int height, double lightScale,
                               double partitionThickness, const std::filesystem::path& catalogPath,
                               LoadedReferenceScene& outScene, std::string& outError) {
  if (width <= 0 || height <= 0) {
    outError = "Invalid image dimensions: width and height must be positive";
    return false;
  }
  if (!std::isfinite(lightScale) || lightScale < 0.0) {
    outError = "Invalid light-scale: must be finite and >= 0";
    return false;
  }
  if (cameraName != "front" && cameraName != "offscreen_red") {
    outError = "Unsupported camera '" + std::string(cameraName) + "' for built-in scene (expected 'front' or 'offscreen_red')";
    return false;
  }

  const std::string caseName = caseNameOverride.empty() ? std::string(sceneName) : std::string(caseNameOverride);

  if (sceneName == "cornell" || sceneName == "cornell_partition") {
    double partThick = partitionThickness;
    if (partThick < 0.0) partThick = (sceneName == "cornell_partition") ? (6.0 / 96.0) : 0.0;
    if (!std::isfinite(partThick) || partThick < 0.0 || (sceneName == "cornell_partition" && partThick <= 0.0)) {
      outError = "Invalid partition-thickness";
      return false;
    }

    const CornellScene cornell = makeCanonicalCornellScene(partThick);
    const CornellCamera& cam = (cameraName == "front") ? cornell.camFront : cornell.camOffscreenRed;

    LoadedReferenceScene loaded{};
    loaded.caseName = caseName;
    loaded.cameraName = std::string(cameraName);
    loaded.triScene = triangulateCornellScene(cornell, lightScale);
    loaded.camera = makeTriangleCameraFromCornell(cam, width, height);
    loaded.cameraWorldMatrix = cameraWorldFromView(loaded.camera.viewMatrix, loaded.camera.eye);
    // Preserve Wave 21A Cornell input_id byte-identically for analytic/BVH/GPU cross-checks.
    loaded.inputIdentity =
        makeCornellInputIdentity(cornell, caseName, cameraName, cam, width, height, lightScale, partThick);
    loaded.inputId = computeInputId(loaded.inputIdentity);
    loaded.nearGridConfig = makeCanonicalCornellGridConfig();
    loaded.surfaces.reserve(cornell.rects.size());
    for (std::size_t i = 0; i < cornell.rects.size(); ++i) {
      loaded.surfaces.push_back(buildSurfaceMeshFromTriangles(
          std::span<const TrianglePrimitive>(loaded.triScene.triangles.data() + i * 2U, 2U),
          cornell.rects[i].surfaceId, static_cast<std::uint32_t>(i), loaded.triScene.materials[i]));
    }
    loaded.gpuLightShadowPairing = classifyGpuLightShadowPairing(loaded.triScene);
    loaded.instanceCount = loaded.surfaces.size();
    loaded.diffuseReceiverInstanceCount = loaded.surfaces.size();
    loaded.triangleCount = loaded.triScene.triangles.size();
    loaded.skippedZeroAreaTriangles = loaded.triScene.skippedZeroAreaTriangles;
    outScene = std::move(loaded);
    return true;
  }

  if (sceneName == "mesh_room") {
    if (catalogPath.empty()) {
      outError = "mesh_room requires a cooked asset catalog (--catalog) containing pbr_sphere";
      return false;
    }
    const auto catRes = atlantis::asset_system::loadAssetCatalog(catalogPath.string());
    if (catRes.isErr()) {
      outError = "Failed to load asset catalog '" + catalogPath.string() + "'";
      return false;
    }
    const auto sphereGuid = atlantis::asset_system::parseAssetGuid(kPbrSphereMeshGuid);
    if (sphereGuid.isErr()) {
      outError = "Internal error: invalid kPbrSphereMeshGuid";
      return false;
    }
    const AssetCatalogRecord* sphereRec = catRes.value().find(sphereGuid.value());
    if (sphereRec == nullptr || sphereRec->type != CatalogAssetType::Mesh) {
      outError = "mesh_room: required mesh pbr_sphere (" + std::string(kPbrSphereMeshGuid) +
                 ") missing from catalog '" + catalogPath.string() + "'";
      return false;
    }
    const auto meshRes = atlantis::asset_system::loadStaticMeshAsset(sphereRec->artifact, sphereRec->metadata);
    if (meshRes.isErr()) {
      outError = "mesh_room: failed to load cooked pbr_sphere mesh artifact";
      return false;
    }
    std::vector<std::array<float, 3>> spherePos;
    std::vector<std::uint32_t> sphereIdx;
    if (!extractStaticMeshGeometryCpu(meshRes.value(), kPbrSphereMeshGuid, spherePos, sphereIdx, outError)) {
      return false;
    }

    const CornellScene baseCornell = makeCanonicalCornellScene(0.0);
    const CornellCamera& cam = (cameraName == "front") ? baseCornell.camFront : baseCornell.camOffscreenRed;

    constexpr Vec3d kX{1.0, 0.0, 0.0};
    constexpr Vec3d kY{0.0, 1.0, 0.0};
    constexpr Vec3d kZ{0.0, 0.0, 1.0};
    constexpr Vec3d kWhite{0.73, 0.73, 0.73};
    constexpr Vec3d kRed{0.65, 0.05, 0.05};
    constexpr Vec3d kGreen{0.12, 0.45, 0.10};

    LoadedReferenceScene loaded{};
    loaded.caseName = caseName;
    loaded.cameraName = std::string(cameraName);

    int nextSurfId = 0;
    auto pushWall = [&](Vec3d c, Vec3d u, Vec3d v, Vec3d n, double hu, double hv, Vec3d albedo) -> int {
      const int id = nextSurfId++;
      appendRectSurface(loaded.triScene, loaded.surfaces, CornellRect{c, u, v, n, hu, hv, albedo, id},
                        static_cast<std::uint32_t>(id));
      return id;
    };

    RegionIds rids{};
    rids.backWallId = pushWall(kZ * kRoomHalf, kX, kY, kZ * -1.0, kRoomHalf, kRoomHalf, kWhite);
    rids.redWallId = pushWall(kX * -kRoomHalf, kZ, kY, kX, kRoomHalf, kRoomHalf, kRed);
    rids.greenWallId = pushWall(kX * kRoomHalf, kZ, kY, kX * -1.0, kRoomHalf, kRoomHalf, kGreen);
    rids.floorId = pushWall(kY * -kRoomHalf, kX, kZ, kY, kRoomHalf, kRoomHalf, kWhite);
    rids.ceilingId = pushWall(kY * kRoomHalf, kX, kZ, kY * -1.0, kRoomHalf, kRoomHalf, kWhite);
    loaded.triScene.regionIds = rids;

    // Spec 0370 R2: closed 6-face tilted opaque baffle (center=(0.9,-1.35,0), w=1.2, h=2.4, t=0.10, yaw=25 deg).
    const double yaw = 25.0 * kPi / 180.0;
    const Vec3d bu{std::cos(yaw), 0.0, -std::sin(yaw)};
    const Vec3d bv{std::sin(yaw), 0.0, std::cos(yaw)};
    const Vec3d bc{0.9, -1.35, 0.0};
    constexpr double kHalfW = 0.60;
    constexpr double kHalfH = 1.20;
    constexpr double kHalfT = 0.05;
    pushWall(bc + bv * -kHalfT, bu, kY, bv * -1.0, kHalfW, kHalfH, kWhite);
    pushWall(bc + bv * kHalfT, bu, kY, bv, kHalfW, kHalfH, kWhite);
    pushWall(bc + bu * -kHalfW, bv, kY, bu * -1.0, kHalfT, kHalfH, kWhite);
    pushWall(bc + bu * kHalfW, bv, kY, bu, kHalfT, kHalfH, kWhite);
    pushWall(bc + kY * -kHalfH, bu, bv, kY * -1.0, kHalfW, kHalfT, kWhite);
    pushWall(bc + kY * kHalfH, bu, bv, kY, kHalfW, kHalfT, kWhite);

    // Spec 0370 R2: non-uniformly scaled repository pbr_sphere (center=(-0.9,-1.85,0.5), scale=(0.65,0.8,0.65)).
    const int sphereSurfId = nextSurfId++;
    const std::uint32_t sphereMatIdx = static_cast<std::uint32_t>(loaded.triScene.materials.size());
    loaded.triScene.materials.push_back(TriangleMaterial{
        .linearAlbedo = kWhite,
        .pureMetal = false,
        .doubleSided = false,
    });
    const std::array<float, 16> sphereWorld{
        0.65f, 0.0f,  0.0f,  0.0f,
        0.0f,  0.80f, 0.0f,  0.0f,
        0.0f,  0.0f,  0.65f, 0.0f,
        -0.9f, -1.85f, 0.5f, 1.0f,
    };
    const std::size_t triStart = loaded.triScene.triangles.size();
    std::size_t skippedZero = 0;
    if (!appendTransformedTriangles(sphereWorld, spherePos, sphereIdx, static_cast<std::uint32_t>(sphereSurfId),
                                    sphereSurfId, sphereMatIdx, false, loaded.triScene.triangles, skippedZero,
                                    outError)) {
      return false;
    }
    loaded.triScene.skippedZeroAreaTriangles += skippedZero;
    loaded.surfaces.push_back(buildSurfaceMeshFromTriangles(
        std::span<const TrianglePrimitive>(loaded.triScene.triangles.data() + triStart,
                                           loaded.triScene.triangles.size() - triStart),
        sphereSurfId, sphereMatIdx, loaded.triScene.materials[sphereMatIdx]));

    // Unscaled ceiling area light for canonical input_id, then scale radiance for integration.
    TriangleAreaLight areaLight{};
    areaLight.center = baseCornell.light.center;
    areaLight.u = baseCornell.light.u;
    areaLight.v = baseCornell.light.v;
    areaLight.normal = baseCornell.light.normal;
    areaLight.halfU = baseCornell.light.halfU;
    areaLight.halfV = baseCornell.light.halfV;
    areaLight.radiance = baseCornell.light.radiance;
    areaLight.range = 1024.0;
    areaLight.twoSided = false;
    areaLight.emitterSurfaceId = rids.ceilingId;
    loaded.triScene.areaLights.push_back(areaLight);

    loaded.camera = makeTriangleCameraFromCornell(cam, width, height);
    loaded.cameraWorldMatrix = cameraWorldFromView(loaded.camera.viewMatrix, loaded.camera.eye);
    loaded.inputIdentity = makeTriangleInputIdentity(loaded.triScene, caseName, cameraName, loaded.camera, width,
                                                     height, lightScale, "triangle_area_direct_v1");
    loaded.inputId = computeInputId(loaded.inputIdentity);
    loaded.triScene.areaLights[0].radiance = areaLight.radiance * lightScale;

    loaded.nearGridConfig = makeCanonicalCornellGridConfig();
    loaded.gpuLightShadowPairing = classifyGpuLightShadowPairing(loaded.triScene);
    loaded.instanceCount = loaded.surfaces.size();
    loaded.diffuseReceiverInstanceCount = loaded.surfaces.size();
    loaded.triangleCount = loaded.triScene.triangles.size();
    loaded.skippedZeroAreaTriangles = loaded.triScene.skippedZeroAreaTriangles;
    outScene = std::move(loaded);
    return true;
  }

  outError = "Unsupported built-in scene '" + std::string(sceneName) +
             "' (expected 'cornell', 'cornell_partition', or 'mesh_room')";
  return false;
}

bool loadCatalogReferenceScene(const std::filesystem::path& catalogPath, std::string_view sceneGuidStr,
                               std::string_view caseNameOverride, std::string_view cameraName, int width, int height,
                               double lightScale, LoadedReferenceScene& outScene, std::string& outError) {
  if (width <= 0 || height <= 0) {
    outError = "Invalid image dimensions: width and height must be positive";
    return false;
  }
  if (!std::isfinite(lightScale) || lightScale < 0.0) {
    outError = "Invalid light-scale: must be finite and >= 0";
    return false;
  }
  if (cameraName != "active") {
    outError = "Catalog scenes require --camera active (got '" + std::string(cameraName) + "')";
    return false;
  }
  if (catalogPath.empty()) {
    outError = "Missing cooked asset catalog path (--catalog)";
    return false;
  }
  const auto parsedGuid = atlantis::asset_system::parseAssetGuid(sceneGuidStr);
  if (parsedGuid.isErr()) {
    outError = "Invalid --scene-guid '" + std::string(sceneGuidStr) + "'";
    return false;
  }

  const auto catRes = atlantis::asset_system::loadAssetCatalog(catalogPath.string());
  if (catRes.isErr()) {
    outError = "Failed to load asset catalog '" + catalogPath.string() + "'";
    return false;
  }
  const AssetCatalog& catalog = catRes.value();

  const auto decodedRes = atlantis::runtime::decodeCatalogScene(catalog, parsedGuid.value());
  if (decodedRes.isErr()) {
    outError = "Failed to resolve/decode catalog scene GUID '" + std::string(sceneGuidStr) + "'";
    return false;
  }
  const auto& decoded = decodedRes.value();
  if (decoded.environment().has_value()) {
    outError = "unsupported: scene '" + std::string(sceneGuidStr) +
               "' references an environment/IBL asset (black-sky single-bounce only in Wave 21B)";
    return false;
  }
  if (decoded.planarReflectionIndex().has_value()) {
    outError = "unsupported: scene '" + std::string(sceneGuidStr) + "' uses planar reflection";
    return false;
  }

  atlantis::world::BakedScene baked = atlantis::world::bakeScene(decoded);

  const auto activeCam = atlantis::runtime::collectActiveCamera(baked);
  if (!activeCam.has_value()) {
    outError = "Catalog scene '" + std::string(sceneGuidStr) + "' has no active camera";
    return false;
  }
  const float aspect = static_cast<float>(width) / static_cast<float>(height);
  const auto camMatsRes = atlantis::runtime::extractCameraMatrices(
      activeCam->worldMatrix, activeCam->camera.fovYRadians, activeCam->camera.nearZ, activeCam->camera.farZ, aspect);
  if (camMatsRes.isErr()) {
    outError = "Catalog scene '" + std::string(sceneGuidStr) + "' has a degenerate active camera transform";
    return false;
  }
  const auto camPos = atlantis::runtime::extractCameraWorldPosition(activeCam->worldMatrix);

  const auto& wm = activeCam->worldMatrix;
  const Vec3d eye{camPos.x, camPos.y, camPos.z};
  const Vec3d fwd = Vec3d{-wm[8], -wm[9], -wm[10]}.normalized();
  const Vec3d right = fwd.cross(Vec3d{0.0, 1.0, 0.0}).normalized();
  const Vec3d camUp = right.cross(fwd).normalized();

  TriangleCamera triCam{};
  triCam.eye = eye;
  triCam.right = right;
  triCam.up = camUp;
  triCam.forward = fwd;
  triCam.fovYRad = activeCam->camera.fovYRadians;
  triCam.nearZ = activeCam->camera.nearZ;
  triCam.farZ = activeCam->camera.farZ;
  triCam.viewMatrix = camMatsRes.value().view;
  triCam.projectionMatrix = camMatsRes.value().projection;

  // Lights: extract via production runtime collection & validation (directional, point, direct+GI area).
  const auto collectedLights = atlantis::runtime::collectLights(baked);
  std::size_t dirCount = 0;
  std::size_t ptCount = 0;
  std::vector<atlantis::runtime::LightExtractionInput> nonAreaLights;
  nonAreaLights.reserve(collectedLights.size());
  LoadedReferenceScene loaded{};
  loaded.caseName = caseNameOverride.empty() ? std::string(sceneGuidStr) : std::string(caseNameOverride);
  loaded.cameraName = std::string(cameraName);

  for (const auto& l : collectedLights) {
    if (l.light.kind == atlantis::world::LightKind::Directional) {
      ++dirCount;
      if (dirCount > 1U) {
        outError = "unsupported: scene '" + std::string(sceneGuidStr) + "' has > 1 directional light";
        return false;
      }
      nonAreaLights.push_back(l);
    } else if (l.light.kind == atlantis::world::LightKind::Point) {
      ++ptCount;
      if (ptCount > atlantis::runtime::kMaxPointLights) {
        outError = "unsupported: scene '" + std::string(sceneGuidStr) + "' exceeds kMaxPointLights";
        return false;
      }
      nonAreaLights.push_back(l);
    } else if (l.light.kind == atlantis::world::LightKind::Area) {
      if (l.light.areaMode != atlantis::world::AreaEmissionMode::DirectAndGi) {
        outError = "unsupported: scene '" + std::string(sceneGuidStr) + "' uses non-DirectAndGi area light mode";
        return false;
      }
      const auto& m = l.worldMatrix;
      const Vec3d uAxis = Vec3d{m[0], m[1], m[2]}.normalized();
      const Vec3d vAxis = Vec3d{m[4], m[5], m[6]}.normalized();
      const Vec3d nAxis = Vec3d{-m[8], -m[9], -m[10]}.normalized();
      const Vec3d rad{static_cast<double>(l.light.color.x) * l.light.intensity,
                      static_cast<double>(l.light.color.y) * l.light.intensity,
                      static_cast<double>(l.light.color.z) * l.light.intensity};
      // Filter zero-energy area lights before enforcing the shared GPU/CPU kMaxAreaLights (16) ceiling (P0-1).
      if (rad.x <= 0.0 && rad.y <= 0.0 && rad.z <= 0.0) continue;
      if (loaded.triScene.areaLights.size() >= atlantis::renderer::kMaxAreaLights) {
        outError = "unsupported: scene '" + std::string(sceneGuidStr) + "' has > " +
                   std::to_string(atlantis::renderer::kMaxAreaLights) + " active area lights";
        return false;
      }
      loaded.triScene.areaLights.push_back(TriangleAreaLight{
          .center = {m[12], m[13], m[14]},
          .u = uAxis,
          .v = vAxis,
          .normal = nAxis,
          .halfU = 0.5 * static_cast<double>(l.light.areaWidth),
          .halfV = 0.5 * static_cast<double>(l.light.areaHeight),
          .radiance = rad,
          .range = l.light.range > 0.0f ? static_cast<double>(l.light.range) : 1024.0,
          .twoSided = l.light.areaTwoSided,
          .emitterSurfaceId = -1,
      });
    } else {
      outError = "unsupported: scene '" + std::string(sceneGuidStr) + "' contains unsupported light kind";
      return false;
    }
  }

  const auto frameLightRes = atlantis::runtime::extractFrameLightingData(
      nonAreaLights, &loaded.directionalShadowDepthOffset, &loaded.directionalShadowWidth,
      &loaded.directionalShadowCascadeDistance);
  if (frameLightRes.isErr()) {
    outError = "Catalog scene '" + std::string(sceneGuidStr) + "' has degenerate light direction";
    return false;
  }
  loaded.frameLighting = frameLightRes.value();
  // Capture uses single directional shadow map & no local point shadow atlas; clear cascade/local slot fields explicitly.
  loaded.frameLighting.localShadowPointSlot = 0U;
  loaded.frameLighting.directionalShadowCascadeCount = 0U;

  for (std::uint32_t i = 0; i < loaded.frameLighting.directionalLightCount; ++i) {
    const auto& d = loaded.frameLighting.directionalLights[i];
    loaded.triScene.directionalLights.push_back(TriangleDirectionalLight{
        .direction = Vec3d{d.direction[0], d.direction[1], d.direction[2]}.normalized(),
        .color = {d.color[0], d.color[1], d.color[2]},
        .intensity = d.intensity,
    });
  }
  for (std::uint32_t i = 0; i < loaded.frameLighting.pointLightCount; ++i) {
    const auto& p = loaded.frameLighting.pointLights[i];
    loaded.triScene.pointLights.push_back(TrianglePointLight{
        .position = {p.position[0], p.position[1], p.position[2]},
        .range = p.range,
        .color = {p.color[0], p.color[1], p.color[2]},
        .intensity = p.intensity,
    });
  }

  // Build EntityId -> EntityGuid lookup for descriptive unsupported diagnostics.
  std::unordered_map<std::uint64_t, std::string> entityGuidNames;
  for (const auto& [guid, eid] : baked.entities.entries()) {
    entityGuidNames.emplace(eid.index(), atlantis::asset_system::toString(guid));
  }

  // Collect all renderables (retaining frustum-external occluders/bouncers).
  const auto renderables = atlantis::runtime::collectRenderables(baked);
  if (renderables.empty()) {
    outError = "Catalog scene '" + std::string(sceneGuidStr) + "' has no renderable mesh instances";
    return false;
  }

  struct DecodedCpuMesh {
    std::vector<std::array<float, 3>> positions;
    std::vector<std::uint32_t> indices;
  };
  std::unordered_map<AssetId, DecodedCpuMesh> meshCache;
  std::unordered_map<AssetId, MaterialAssetData> materialCache;
  std::unordered_map<AssetId, TextureAssetData> textureCache;
  std::unordered_map<AssetId, std::array<float, 3>> texColorCache;

  auto loadTextureById = [&](AssetId texId, std::string_view ownerCtx) -> bool {
    if (texId == 0 || textureCache.contains(texId)) return true;
    const AssetCatalogRecord* trec = catalog.find(texId);
    if (trec == nullptr || trec->type != CatalogAssetType::Texture) {
      outError = "Missing texture asset " + std::to_string(texId) + " referenced by " + std::string(ownerCtx);
      return false;
    }
    const auto tres = atlantis::asset_system::loadTextureAsset(trec->artifact, trec->metadata);
    if (tres.isErr()) {
      outError = "Failed to load texture asset " + atlantis::asset_system::toString(trec->guid);
      return false;
    }
    textureCache.emplace(texId, std::move(tres.value()));
    return true;
  };

  for (std::size_t idx = 0; idx < renderables.size(); ++idx) {
    const auto& r = renderables[idx];
    const auto guidIt = entityGuidNames.find(r.entity.index());
    const std::string entityLabel =
        (guidIt != entityGuidNames.end()) ? guidIt->second : ("entity#" + std::to_string(r.entity.index()));

    if (r.renderable.emissiveOverride &&
        (r.renderable.emissiveColor[0] > 1e-6f || r.renderable.emissiveColor[1] > 1e-6f ||
         r.renderable.emissiveColor[2] > 1e-6f)) {
      outError = "unsupported: entity " + entityLabel + " uses non-zero emissiveOverride (unsupported in Wave 21B)";
      return false;
    }

    // Load mesh on CPU once per distinct AssetId.
    if (!meshCache.contains(r.renderable.meshAsset)) {
      const AssetCatalogRecord* mrec = catalog.find(r.renderable.meshAsset);
      if (mrec == nullptr || mrec->type != CatalogAssetType::Mesh) {
        outError = "Missing mesh asset " + std::to_string(r.renderable.meshAsset) + " on entity " + entityLabel;
        return false;
      }
      const auto mres = atlantis::asset_system::loadStaticMeshAsset(mrec->artifact, mrec->metadata);
      if (mres.isErr()) {
        outError = "Failed to load mesh asset " + atlantis::asset_system::toString(mrec->guid) + " on entity " +
                   entityLabel;
        return false;
      }
      DecodedCpuMesh decodedMesh{};
      if (!extractStaticMeshGeometryCpu(mres.value(), atlantis::asset_system::toString(mrec->guid),
                                        decodedMesh.positions, decodedMesh.indices, outError)) {
        return false;
      }
      meshCache.emplace(r.renderable.meshAsset, std::move(decodedMesh));
    }

    TriangleMaterial triMat{};
    if (r.renderable.materialAsset.has_value()) {
      const AssetId matId = *r.renderable.materialAsset;
      const AssetCatalogRecord* matRec = catalog.find(matId);
      if (matRec == nullptr || matRec->type != CatalogAssetType::Material) {
        outError = "Missing material asset " + std::to_string(matId) + " on entity " + entityLabel;
        return false;
      }
      const std::string matGuidStr = atlantis::asset_system::toString(matRec->guid);
      if (!materialCache.contains(matId)) {
        const auto mres = atlantis::asset_system::loadMaterialAsset(matRec->artifact, matRec->metadata, matRec);
        if (mres.isErr()) {
          outError = "Failed to load material asset " + matGuidStr + " on entity " + entityLabel;
          return false;
        }
        materialCache.emplace(matId, mres.value());
      }
      const MaterialAssetData& mat = materialCache.at(matId);
      if (mat.alphaMode != MaterialAlphaMode::Opaque) {
        outError = "unsupported: entity " + entityLabel + " material " + matGuidStr + " uses alphaMode=" +
                   std::string(alphaModeName(mat.alphaMode)) + " (only Opaque supported in Wave 21B)";
        return false;
      }
      if (mat.kind != MaterialKind::PbrDirectLit && mat.kind != MaterialKind::LitTextured) {
        outError = "unsupported: entity " + entityLabel + " material " + matGuidStr + " uses kind=" +
                   std::string(materialKindName(mat.kind)) + " (only PbrDirectLit/LitTextured supported in Wave 21B)";
        return false;
      }
      if (mat.emissiveTexture != 0 || mat.emissiveFactor[0] > 1e-6f || mat.emissiveFactor[1] > 1e-6f ||
          mat.emissiveFactor[2] > 1e-6f) {
        outError = "unsupported: entity " + entityLabel + " material " + matGuidStr +
                   " has emissive radiance/texture (emissive surfaces unsupported in Wave 21B)";
        return false;
      }
      if (!loadTextureById(mat.textureAsset, "material " + matGuidStr)) return false;

      const float metal = std::clamp(mat.metallicFactor, 0.0f, 1.0f);
      triMat.pureMetal = (metal > 0.95f);
      triMat.doubleSided = (mat.mirrorBackfaceNormal == atlantis::asset_system::MirrorBackfaceSwitch::On);
      if (triMat.pureMetal) {
        triMat.linearAlbedo = {0.0, 0.0, 0.0};
      } else {
        const auto rep = atlantis::runtime::detail::resolveRepresentativeMaterialAlbedo(mat, textureCache, texColorCache);
        triMat.linearAlbedo = {rep[0], rep[1], rep[2]};
      }
    }

    const std::uint32_t matIdx = static_cast<std::uint32_t>(loaded.triScene.materials.size());
    loaded.triScene.materials.push_back(triMat);

    const std::int32_t surfaceId = static_cast<std::int32_t>(idx);
    const std::size_t triStart = loaded.triScene.triangles.size();
    std::size_t skippedZero = 0;
    const auto& mesh = meshCache.at(r.renderable.meshAsset);
    if (!appendTransformedTriangles(r.worldMatrix, mesh.positions, mesh.indices, static_cast<std::uint32_t>(idx),
                                    surfaceId, matIdx, triMat.doubleSided, loaded.triScene.triangles, skippedZero,
                                    outError)) {
      outError = "entity " + entityLabel + ": " + outError;
      return false;
    }
    loaded.triScene.skippedZeroAreaTriangles += skippedZero;
    loaded.surfaces.push_back(buildSurfaceMeshFromTriangles(
        std::span<const TrianglePrimitive>(loaded.triScene.triangles.data() + triStart,
                                           loaded.triScene.triangles.size() - triStart),
        surfaceId, matIdx, triMat));
    if (triMat.pureMetal) {
      ++loaded.pureMetalInstanceCount;
    } else {
      ++loaded.diffuseReceiverInstanceCount;
    }
  }

  if (!makeCoveringNearGridConfig(loaded.triScene, loaded.nearGridConfig, outError)) {
    return false;
  }

  loaded.camera = triCam;
  loaded.cameraWorldMatrix = activeCam->worldMatrix;
  loaded.inputIdentity = makeTriangleInputIdentity(loaded.triScene, loaded.caseName, loaded.cameraName, loaded.camera,
                                                   width, height, lightScale, "triangle_multi_light_v1");
  loaded.inputId = computeInputId(loaded.inputIdentity);

  // Apply lightScale after hashing inputIdentity so inputIdentity carries canonical unscaled lights + lightScale.
  for (auto& dl : loaded.triScene.directionalLights) dl.intensity *= lightScale;
  for (auto& pl : loaded.triScene.pointLights) pl.intensity *= lightScale;
  for (auto& al : loaded.triScene.areaLights) al.radiance = al.radiance * lightScale;
  for (std::uint32_t i = 0; i < loaded.frameLighting.directionalLightCount; ++i) {
    loaded.frameLighting.directionalLights[i].intensity *= static_cast<float>(lightScale);
  }
  for (std::uint32_t i = 0; i < loaded.frameLighting.pointLightCount; ++i) {
    loaded.frameLighting.pointLights[i].intensity *= static_cast<float>(lightScale);
  }

  loaded.gpuLightShadowPairing = classifyGpuLightShadowPairing(loaded.triScene);
  loaded.instanceCount = loaded.surfaces.size();
  loaded.triangleCount = loaded.triScene.triangles.size();
  loaded.skippedZeroAreaTriangles = loaded.triScene.skippedZeroAreaTriangles;
  outScene = std::move(loaded);
  return true;
}

bool convertAreaLightsGpu(std::span<const TriangleAreaLight> areaLights,
                          std::vector<atlantis::renderer::AreaLightGpu>& outLights, std::string& outError) {
  outLights.clear();
  outLights.reserve(std::min<std::size_t>(areaLights.size(), atlantis::renderer::kMaxAreaLights));
  for (const auto& src : areaLights) {
    if (src.radiance.x <= 0.0 && src.radiance.y <= 0.0 && src.radiance.z <= 0.0) continue;
    if (outLights.size() >= atlantis::renderer::kMaxAreaLights) {
      outError = "Active area light count exceeds GPU kMaxAreaLights (" +
                 std::to_string(atlantis::renderer::kMaxAreaLights) + ")";
      outLights.clear();
      return false;
    }
    Vec3d uAxis = src.u;
    Vec3d vAxis = src.v;
    if (uAxis.cross(vAxis).dot(src.normal) < 0.0) vAxis = vAxis * -1.0;

    atlantis::renderer::AreaLightGpu l{};
    l.centerAndHalfW = {static_cast<float>(src.center.x), static_cast<float>(src.center.y),
                        static_cast<float>(src.center.z), static_cast<float>(src.halfU)};
    l.rightAndHalfH = {static_cast<float>(uAxis.x), static_cast<float>(uAxis.y), static_cast<float>(uAxis.z),
                       static_cast<float>(src.halfV)};
    l.upAndRange = {static_cast<float>(vAxis.x), static_cast<float>(vAxis.y), static_cast<float>(vAxis.z),
                    static_cast<float>(src.range)};
    std::uint32_t flags =
        atlantis::renderer::kAreaLightFlagAffectDirect | atlantis::renderer::kAreaLightFlagAffectGi;
    if (src.twoSided) flags |= atlantis::renderer::kAreaLightFlagTwoSided;
    l.colorAndFlags = {static_cast<float>(src.radiance.x), static_cast<float>(src.radiance.y),
                       static_cast<float>(src.radiance.z), std::bit_cast<float>(flags)};
    outLights.push_back(l);
  }
  return true;
}

}  // namespace atlantis::gi_reference
