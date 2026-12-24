// Spec 0289 R3 + R6 / ADR 0326: Real-Vulkan Fatal-VVL GPU verification for:
//   1. Dynamic Point + Spot cone local lights across both Forward IBL and Deferred paths (with parity check)
//      and live AtmosphereOverride (sun color/intensity/direction + height fog) without scene reload.
//   2. Hardware-instanced vegetation wind sway (crown displacement, stationary root below heightAnchor,
//      synchronized 4-cascade CSM shadow displacement, and preserved 1-draw-call hardware instancing).

#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/asset_system/cook.h>
#include <atlantis/asset_system/cook_material.h>
#include <atlantis/asset_system/cook_scene.h>
#include <atlantis/asset_system/cook_texture.h>
#include <atlantis/asset_system/material_artifact.h>
#include <atlantis/asset_system/mesh_artifact.h>
#include <atlantis/asset_system/scene_artifact.h>
#include <atlantis/asset_system/texture_artifact.h>
#include <atlantis/runtime/bootstrap_config.h>
#include <atlantis/runtime/light_host.h>
#include <atlantis/runtime/runtime_application.h>
#include <atlantis/runtime/wind_host.h>

#include "png_codec.h"

#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <random>
#include <string>
#include <vector>

namespace {

namespace as = atlantis::asset_system;
namespace fs = std::filesystem;
namespace rt = atlantis::runtime;

struct TempDirGuard {
  fs::path dir;
  explicit TempDirGuard(const std::string& prefix) {
    std::random_device rd;
    char suffix[24];
    std::snprintf(suffix, sizeof(suffix), "%08x%08x", rd(), rd());
    dir = fs::temp_directory_path() / (prefix + "_" + std::string(suffix));
    std::error_code ec;
    fs::remove_all(dir, ec);
    REQUIRE(fs::create_directories(dir, ec));
  }
  ~TempDirGuard() {
    std::error_code ec;
    fs::remove_all(dir, ec);
  }
};

void writeText(const fs::path& p, const std::string& text) {
  std::ofstream out(p, std::ios::binary);
  REQUIRE(out.is_open());
  out.write(text.data(), static_cast<std::streamsize>(text.size()));
  REQUIRE(out.good());
}

[[nodiscard]] as::AssetGuid parseGuid(const char* text) {
  const auto parsed = as::parseAssetGuid(text);
  REQUIRE(parsed.isOk());
  return parsed.value();
}

struct RgbMean {
  double r = 0.0;
  double g = 0.0;
  double b = 0.0;
};

[[nodiscard]] RgbMean regionMeanRgb(const atlantis::image_regression::DecodedPng& img,
                                    double x0Frac, double y0Frac, double x1Frac, double y1Frac) {
  const std::uint32_t w = img.pixels.width;
  const std::uint32_t h = img.pixels.height;
  const std::uint32_t x0 = std::min(w, static_cast<std::uint32_t>(std::floor(x0Frac * static_cast<double>(w))));
  const std::uint32_t x1 = std::min(w, static_cast<std::uint32_t>(std::ceil(x1Frac * static_cast<double>(w))));
  const std::uint32_t y0 = std::min(h, static_cast<std::uint32_t>(std::floor(y0Frac * static_cast<double>(h))));
  const std::uint32_t y1 = std::min(h, static_cast<std::uint32_t>(std::ceil(y1Frac * static_cast<double>(h))));
  double sumR = 0.0, sumG = 0.0, sumB = 0.0;
  std::uint64_t count = 0;
  for (std::uint32_t y = y0; y < y1; ++y) {
    for (std::uint32_t x = x0; x < x1; ++x) {
      const std::size_t idx = (static_cast<std::size_t>(y) * w + x) * 4u;
      sumR += img.pixels.rgba8[idx + 0u];
      sumG += img.pixels.rgba8[idx + 1u];
      sumB += img.pixels.rgba8[idx + 2u];
      ++count;
    }
  }
  REQUIRE(count > 0u);
  return {sumR / static_cast<double>(count), sumG / static_cast<double>(count), sumB / static_cast<double>(count)};
}

[[nodiscard]] std::uint8_t maxRgbDiff(const atlantis::image_regression::DecodedPng& a,
                                      const atlantis::image_regression::DecodedPng& b) {
  REQUIRE(a.pixels.width == b.pixels.width);
  REQUIRE(a.pixels.height == b.pixels.height);
  std::uint8_t maxDiff = 0;
  for (std::size_t i = 0; i + 3u < a.pixels.rgba8.size(); i += 4u) {
    for (std::size_t c = 0; c < 3u; ++c) {
      const int diff = std::abs(static_cast<int>(a.pixels.rgba8[i + c]) - static_cast<int>(b.pixels.rgba8[i + c]));
      maxDiff = std::max(maxDiff, static_cast<std::uint8_t>(diff));
    }
  }
  return maxDiff;
}

[[nodiscard]] double regionMaxDiff(const atlantis::image_regression::DecodedPng& a,
                                   const atlantis::image_regression::DecodedPng& b,
                                   double x0Frac, double y0Frac, double x1Frac, double y1Frac) {
  REQUIRE(a.pixels.width == b.pixels.width);
  REQUIRE(a.pixels.height == b.pixels.height);
  const std::uint32_t w = a.pixels.width;
  const std::uint32_t h = a.pixels.height;
  const std::uint32_t x0 = std::min(w, static_cast<std::uint32_t>(std::floor(x0Frac * static_cast<double>(w))));
  const std::uint32_t x1 = std::min(w, static_cast<std::uint32_t>(std::ceil(x1Frac * static_cast<double>(w))));
  const std::uint32_t y0 = std::min(h, static_cast<std::uint32_t>(std::floor(y0Frac * static_cast<double>(h))));
  const std::uint32_t y1 = std::min(h, static_cast<std::uint32_t>(std::ceil(y1Frac * static_cast<double>(h))));
  double sum = 0.0;
  std::uint64_t count = 0;
  for (std::uint32_t y = y0; y < y1; ++y) {
    for (std::uint32_t x = x0; x < x1; ++x) {
      const std::size_t idx = (static_cast<std::size_t>(y) * w + x) * 4u;
      for (std::size_t c = 0; c < 3u; ++c) {
        sum += std::abs(static_cast<int>(a.pixels.rgba8[idx + c]) - static_cast<int>(b.pixels.rgba8[idx + c]));
      }
      ++count;
    }
  }
  return count > 0u ? (sum / static_cast<double>(count * 3u)) : 0.0;
}

// Measures horizontal centroid of pixels matching a predicate in a vertical screen band.
template <typename Predicate>
[[nodiscard]] double horizontalCentroidX(const atlantis::image_regression::DecodedPng& img,
                                         double x0Frac, double y0Frac, double x1Frac, double y1Frac,
                                         Predicate&& pred, std::uint64_t& outPixelCount) {
  const std::uint32_t w = img.pixels.width;
  const std::uint32_t h = img.pixels.height;
  const std::uint32_t x0 = std::min(w, static_cast<std::uint32_t>(std::floor(x0Frac * static_cast<double>(w))));
  const std::uint32_t x1 = std::min(w, static_cast<std::uint32_t>(std::ceil(x1Frac * static_cast<double>(w))));
  const std::uint32_t y0 = std::min(h, static_cast<std::uint32_t>(std::floor(y0Frac * static_cast<double>(h))));
  const std::uint32_t y1 = std::min(h, static_cast<std::uint32_t>(std::ceil(y1Frac * static_cast<double>(h))));
  double sumX = 0.0;
  outPixelCount = 0;
  for (std::uint32_t y = y0; y < y1; ++y) {
    for (std::uint32_t x = x0; x < x1; ++x) {
      const std::size_t idx = (static_cast<std::size_t>(y) * w + x) * 4u;
      if (pred(img.pixels.rgba8[idx + 0u], img.pixels.rgba8[idx + 1u], img.pixels.rgba8[idx + 2u])) {
        sumX += static_cast<double>(x);
        ++outPixelCount;
      }
    }
  }
  REQUIRE(outPixelCount > 20u);
  return sumX / static_cast<double>(outPixelCount);
}

struct LightCheckResult {
  double leftPointDeltaR = 0.0;
  double rightSpotDeltaB = 0.0;
  double centerOutsideSpotDeltaB = 0.0;
  double atmosphereMeanDiff = 0.0;
};

LightCheckResult runDynamicLightsAndAtmosphereGpuCheck(rt::RenderPath renderPath) {
  const std::string tag = (renderPath == rt::RenderPath::Deferred) ? "deferred" : "forward";
  TempDirGuard tmp("atlantis_spec0289_lights_" + tag);

  const as::AssetGuid texGuid = parseGuid("28900000-0000-4000-8000-000000000001");
  const as::AssetGuid matGuid = parseGuid("28900000-0000-4000-8000-000000000002");
  const as::AssetGuid groundGuid = parseGuid("28900000-0000-4000-8000-000000000003");
  const as::AssetGuid sceneGuid = parseGuid("28900000-0000-4000-8000-000000000004");

  // 2x2 matte-white sRGB texture.
  const std::array<std::uint8_t, 16> whiteRgba{
      255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
  };
  REQUIRE(as::cookTexture(whiteRgba.data(), 2u, 2u, 4, as::TextureColorSpace::Srgb, "textures/white.png", texGuid,
                          tmp.dir / "white.atex", tmp.dir / "white.atex.meta.txt")
              .isOk());

  // Matte neutral PBR material (albedo 0.55 so IBL stays subdued and dynamic lights stand out cleanly).
  const std::string matSrc =
      "atlantis_material_source_version: 10\n"
      "kind: pbr_direct_lit\n"
      "texture: 28900000-0000-4000-8000-000000000001\n"
      "filter: linear\n"
      "address_mode: repeat\n"
      "base_color_factor: 0.45 0.45 0.45 1.0\n"
      "metallic_factor: 0.0\n"
      "roughness_factor: 0.92\n"
      "emissive_factor: 0.0 0.0 0.0\n";
  const fs::path matSrcPath = tmp.dir / "matte.material.txt";
  writeText(matSrcPath, matSrc);
  REQUIRE(as::cookMaterial(matSrcPath.string(), "materials/matte.material.txt", matGuid,
                           (tmp.dir / "matte.amaterial").string(), (tmp.dir / "matte.amaterial.meta.txt").string())
              .isOk());

  // Wide horizontal ground quad at y = 0 facing +Y.
  const std::string groundSrc =
      "atlantis_static_mesh_source_version: 3\n"
      "vertex_count: 4\n"
      "index_count: 6\n"
      "vertex: -8.0 0.0 -8.0 1.0 1.0 1.0 0.0 0.0 0.0 1.0 0.0\n"
      "vertex: 8.0 0.0 -8.0 1.0 1.0 1.0 1.0 0.0 0.0 1.0 0.0\n"
      "vertex: 8.0 0.0 8.0 1.0 1.0 1.0 1.0 1.0 0.0 1.0 0.0\n"
      "vertex: -8.0 0.0 8.0 1.0 1.0 1.0 0.0 1.0 0.0 1.0 0.0\n"
      "index: 0 2 1\n"
      "index: 0 3 2\n";
  const fs::path groundSrcPath = tmp.dir / "ground.mesh.txt";
  writeText(groundSrcPath, groundSrc);
  REQUIRE(as::cookStaticMesh(groundSrcPath.string(), "meshes/ground.mesh.txt", groundGuid,
                             (tmp.dir / "ground.amesh").string(), (tmp.dir / "ground.amesh.meta.txt").string())
              .isOk());

  // Camera looks straight down from (0, 6.2, 0.01) pitched -pi/2 so ground fills the whole frame uniformly:
  // x = -2.2 projects near screen X ~ 20%, x = 0.0 projects at X ~ 50%, x = +2.2 projects near X ~ 80%.
  const std::string sceneSrc =
      "atlantis_scene_source_version: 7\n"
      "node_count: 3\n"
      "active_camera: 3\n"
      "node: node_id=1 guid=28900000-0000-4000-8000-000000000101 parent=none position=0.0 0.0 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 mesh=28900000-0000-4000-8000-000000000003 material=28900000-0000-4000-8000-000000000002\n"
      "node: node_id=2 guid=28900000-0000-4000-8000-000000000102 parent=none position=0.0 5.0 0.0 rotation=-1.4 0.0 0.0 scale=1.0 1.0 1.0 light=directional color=1.0 1.0 1.0 intensity=0.02\n"
      "node: node_id=3 guid=28900000-0000-4000-8000-000000000103 parent=none position=0.0 6.2 0.01 rotation=-1.56 0.0 0.0 scale=1.0 1.0 1.0 camera_fov_y=1.04719758 camera_near_z=0.1 camera_far_z=100.0\n";
  const auto cookedScene = as::cookSceneSource(sceneSrc, sceneGuid);
  REQUIRE(cookedScene.isOk());
  REQUIRE(as::writeCookedScene(cookedScene.value(), (tmp.dir / "scene.ascene").string(),
                               (tmp.dir / "scene.ascene.meta.txt").string())
              .isOk());

  const std::vector<as::AssetCatalogRecord> records = {
      {.guid = texGuid, .assetId = as::assetKey(texGuid), .type = as::CatalogAssetType::Texture,
       .source = {as::CatalogRoot::Assets, "textures/white.png", ""}, .artifact = "white.atex",
       .metadata = "white.atex.meta.txt", .artifactSchema = as::kTextureArtifactSchemaVersion,
       .tool = std::string(as::kImporterVersion)},
      {.guid = matGuid, .assetId = as::assetKey(matGuid), .type = as::CatalogAssetType::Material,
       .source = {as::CatalogRoot::Assets, "materials/matte.material.txt", ""}, .artifact = "matte.amaterial",
       .metadata = "matte.amaterial.meta.txt", .artifactSchema = as::kMaterialArtifactSchemaVersion,
       .tool = std::string(as::kImporterVersion)},
      {.guid = groundGuid, .assetId = as::assetKey(groundGuid), .type = as::CatalogAssetType::Mesh,
       .source = {as::CatalogRoot::Assets, "meshes/ground.mesh.txt", ""}, .artifact = "ground.amesh",
       .metadata = "ground.amesh.meta.txt", .artifactSchema = as::kMeshArtifactSchemaVersion,
       .tool = std::string(as::kImporterVersion)},
      {.guid = sceneGuid, .assetId = as::assetKey(sceneGuid), .type = as::CatalogAssetType::Scene,
       .source = {as::CatalogRoot::Assets, "scenes/scene.scene.txt", ""}, .artifact = "scene.ascene",
       .metadata = "scene.ascene.meta.txt", .artifactSchema = as::kSceneArtifactSchemaVersion,
       .tool = std::string(as::kSceneCookerVersion)},
  };
  const fs::path catalogPath = tmp.dir / "asset_catalog.txt";
  writeText(catalogPath, as::serializeAssetCatalog(records));

  rt::BootstrapConfig cfg{};
  cfg.applicationName = "Atlantis Spec 0289 Lights GPU Test (" + tag + ")";
  cfg.shaderManifestPath = ATLANTIS_RUNTIME_SHADER_MANIFEST_PATH;
  cfg.assetCatalogPath = catalogPath.generic_string();
  cfg.sceneAsset = sceneGuid;
  cfg.environmentArtifactPath = ATLANTIS_RUNTIME_ENVIRONMENT_ARTIFACT_PATH;
  cfg.environmentMetadataPath = ATLANTIS_RUNTIME_ENVIRONMENT_METADATA_PATH;
  cfg.renderPath = renderPath;
  if (renderPath == rt::RenderPath::Deferred) {
    cfg.deferredShaderDirectory = (fs::path(ATLANTIS_RUNTIME_SHADER_DIR).parent_path() / "deferred_opaque_probe").string();
  }

  auto appRes = rt::createRuntimeApplication(cfg);
  REQUIRE(appRes.isOk());
  rt::RuntimeApplication app = std::move(appRes.value());

  const auto capturePng = [&](const std::string& name) {
    const fs::path outPath = tmp.dir / (tag + "_" + name + ".png");
    const auto res = app.captureImage(outPath.string());
    REQUIRE(res.isOk());
    const auto decoded = atlantis::image_regression::decodePng(outPath);
    REQUIRE(decoded.isOk());
    return decoded.value();
  };

  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto imgBase = capturePng("base");

  // Submit 1 pure-red Point light on the left (-2.2, 0.85, 0) and 1 tight pure-blue Spot light on the right (+2.2, 1.35, 0)
  // pointing straight down (0, -1, 0) with outerCone = 0.42 rad so center (x = 0, angle ~ 1.02 rad) lies outside cone
  // even though distance (2.6m) is well inside range (7.0m).
  std::array<rt::DynamicLightCommand, 2> lights{};
  lights[0].kind = rt::DynamicLightKind::Point;
  lights[0].position = {-2.2f, 0.85f, 0.0f};
  lights[0].range = 2.1f;
  lights[0].color = {1.0f, 0.0f, 0.0f};
  lights[0].intensity = 28.0f;

  lights[1].kind = rt::DynamicLightKind::Spot;
  lights[1].position = {2.2f, 1.35f, 0.0f};
  lights[1].range = 7.0f;
  lights[1].color = {0.0f, 0.0f, 1.0f};
  lights[1].intensity = 45.0f;
  lights[1].direction = {0.0f, -1.0f, 0.0f};
  lights[1].innerConeRadians = 0.20f;
  lights[1].outerConeRadians = 0.42f;

  REQUIRE(app.setDynamicLights(lights));
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto frameDataLit = app.captureFrameData();
  REQUIRE(frameDataLit.isOk());
  CHECK(frameDataLit.value().pointLights.size() == 2u);
  const auto imgLit = capturePng("lit");

  const auto leftBase = regionMeanRgb(imgBase, 0.30, 0.44, 0.38, 0.56);
  const auto leftLit = regionMeanRgb(imgLit, 0.30, 0.44, 0.38, 0.56);
  const auto centerBase = regionMeanRgb(imgBase, 0.47, 0.44, 0.53, 0.56);
  const auto centerLit = regionMeanRgb(imgLit, 0.47, 0.44, 0.53, 0.56);
  const auto rightBase = regionMeanRgb(imgBase, 0.62, 0.44, 0.70, 0.56);
  const auto rightLit = regionMeanRgb(imgLit, 0.62, 0.44, 0.70, 0.56);

  LightCheckResult res{};
  res.leftPointDeltaR = leftLit.r - leftBase.r;
  res.rightSpotDeltaB = rightLit.b - rightBase.b;
  res.centerOutsideSpotDeltaB = centerLit.b - centerBase.b;

  INFO("renderPath=" << tag << " leftPointDeltaR=" << res.leftPointDeltaR
                     << " rightSpotDeltaB=" << res.rightSpotDeltaB
                     << " centerOutsideSpotDeltaB=" << res.centerOutsideSpotDeltaB);
  CHECK(res.leftPointDeltaR > 60.0);
  CHECK(res.rightSpotDeltaB > 60.0);
  // Spot cone cutoff proof: center is within range (2.6m < 7.0m) but outside outerCone (1.02 rad > 0.42 rad),
  // and left Point light has color.b == 0, so center blue delta must stay near zero.
  CHECK(res.centerOutsideSpotDeltaB < 5.0);

  // Runtime AtmosphereOverride: brighten sun to warm gold + add cyan-green height fog without reloading scene.
  rt::AtmosphereOverrideCommand atmo{};
  atmo.overrideSunColorIntensity = true;
  atmo.sunColor = {1.0f, 0.85f, 0.45f};
  atmo.sunIntensity = 3.5f;
  atmo.overrideSunDirection = true;
  atmo.sunDirection = {0.0f, -1.0f, 0.0f};
  atmo.overrideFog = true;
  atmo.fogColor = {0.10f, 0.75f, 0.85f};
  atmo.fogDensity = 0.20f;
  atmo.fogHeight = 10.0f;
  atmo.fogHeightFalloff = 0.05f;
  atmo.fogMaxOpacity = 0.85f;
  REQUIRE(app.setAtmosphereOverride(atmo));
  app.runFrame();
  REQUIRE(app.shouldContinue());
  CHECK(app.sceneGeneration() == 0u);
  const auto imgAtmo = capturePng("atmo");
  res.atmosphereMeanDiff = regionMaxDiff(imgLit, imgAtmo, 0.15, 0.15, 0.85, 0.85);
  INFO("renderPath=" << tag << " atmosphereMeanDiff=" << res.atmosphereMeanDiff);
  CHECK(res.atmosphereMeanDiff > 20.0);

  // Clearing dynamic lights + atmosphere override restores exact baseline appearance.
  app.clearAtmosphereOverride();
  app.clearDynamicLights();
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto imgRestored = capturePng("restored");
  CHECK(maxRgbDiff(imgBase, imgRestored) <= 2u);

  REQUIRE(app.shutdown() == rt::RuntimeExitReason::Success);
  return res;
}

void runInstancedWindGpuCheck(rt::RenderPath renderPath) {
  const std::string tag = (renderPath == rt::RenderPath::Deferred) ? "deferred" : "forward";
  TempDirGuard tmp("atlantis_spec0289_wind_" + tag);

  const as::AssetGuid texGuid = parseGuid("28910000-0000-4000-8000-000000000001");
  const as::AssetGuid groundMatGuid = parseGuid("28910000-0000-4000-8000-000000000002");
  const as::AssetGuid foliageMatGuid = parseGuid("28910000-0000-4000-8000-000000000003");
  const as::AssetGuid groundMeshGuid = parseGuid("28910000-0000-4000-8000-000000000004");
  const as::AssetGuid foliageMeshGuid = parseGuid("28910000-0000-4000-8000-000000000005");
  const as::AssetGuid sceneGuid = parseGuid("28910000-0000-4000-8000-000000000006");

  const std::array<std::uint8_t, 16> whiteRgba{
      255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
  };
  REQUIRE(as::cookTexture(whiteRgba.data(), 2u, 2u, 4, as::TextureColorSpace::Srgb, "textures/white.png", texGuid,
                          tmp.dir / "white.atex", tmp.dir / "white.atex.meta.txt")
              .isOk());

  const std::string groundMatSrc =
      "atlantis_material_source_version: 10\n"
      "kind: pbr_direct_lit\n"
      "texture: 28910000-0000-4000-8000-000000000001\n"
      "filter: linear\n"
      "address_mode: repeat\n"
      "base_color_factor: 0.92 0.92 0.92 1.0\n"
      "metallic_factor: 0.0\n"
      "roughness_factor: 0.95\n"
      "emissive_factor: 0.0 0.0 0.0\n";
  writeText(tmp.dir / "ground.material.txt", groundMatSrc);
  REQUIRE(as::cookMaterial((tmp.dir / "ground.material.txt").string(), "materials/ground.material.txt", groundMatGuid,
                           (tmp.dir / "ground.amaterial").string(), (tmp.dir / "ground.amaterial.meta.txt").string())
              .isOk());

  // Vivid pure green foliage material so green-dominance segmentation cleanly separates foliage from ground/shadows.
  const std::string foliageMatSrc =
      "atlantis_material_source_version: 10\n"
      "kind: pbr_direct_lit\n"
      "texture: 28910000-0000-4000-8000-000000000001\n"
      "filter: linear\n"
      "address_mode: repeat\n"
      "base_color_factor: 0.04 0.88 0.08 1.0\n"
      "metallic_factor: 0.0\n"
      "roughness_factor: 0.85\n"
      "emissive_factor: 0.0 0.0 0.0\n";
  writeText(tmp.dir / "foliage.material.txt", foliageMatSrc);
  REQUIRE(as::cookMaterial((tmp.dir / "foliage.material.txt").string(), "materials/foliage.material.txt",
                           foliageMatGuid, (tmp.dir / "foliage.amaterial").string(),
                           (tmp.dir / "foliage.amaterial.meta.txt").string())
              .isOk());

  const std::string groundMeshSrc =
      "atlantis_static_mesh_source_version: 3\n"
      "vertex_count: 4\n"
      "index_count: 6\n"
      "vertex: -12.0 0.0 -12.0 1.0 1.0 1.0 0.0 0.0 0.0 1.0 0.0\n"
      "vertex: 12.0 0.0 -12.0 1.0 1.0 1.0 1.0 0.0 0.0 1.0 0.0\n"
      "vertex: 12.0 0.0 12.0 1.0 1.0 1.0 1.0 1.0 0.0 1.0 0.0\n"
      "vertex: -12.0 0.0 12.0 1.0 1.0 1.0 0.0 1.0 0.0 1.0 0.0\n"
      "index: 0 2 1\n"
      "index: 0 3 2\n";
  writeText(tmp.dir / "ground.mesh.txt", groundMeshSrc);
  REQUIRE(as::cookStaticMesh((tmp.dir / "ground.mesh.txt").string(), "meshes/ground.mesh.txt", groundMeshGuid,
                             (tmp.dir / "ground.amesh").string(), (tmp.dir / "ground.amesh.meta.txt").string())
              .isOk());

  // Two-tier foliage banner:
  //   Root quad:  y in [0.0, 0.55]  (strictly <= heightAnchor = 0.60 -> ZERO vertex displacement)
  //   Crown quad: y in [0.60, 2.20] (top vertices at y = 2.20 sway strongly in +X)
  // Facing +Z (sun is at +Z shining toward -Z so shadows cast backward onto y=0 ground behind z < 0).
  const std::string foliageMeshSrc =
      "atlantis_static_mesh_source_version: 3\n"
      "vertex_count: 8\n"
      "index_count: 12\n"
      "vertex: -0.22 0.00 0.0 1.0 1.0 1.0 0.0 0.0 0.0 0.0 1.0\n"
      "vertex: 0.22 0.00 0.0 1.0 1.0 1.0 1.0 0.0 0.0 0.0 1.0\n"
      "vertex: 0.22 0.55 0.0 1.0 1.0 1.0 1.0 0.3 0.0 0.0 1.0\n"
      "vertex: -0.22 0.55 0.0 1.0 1.0 1.0 0.0 0.3 0.0 0.0 1.0\n"
      "vertex: -0.32 0.60 0.0 1.0 1.0 1.0 0.0 0.3 0.0 0.0 1.0\n"
      "vertex: 0.32 0.60 0.0 1.0 1.0 1.0 1.0 0.3 0.0 0.0 1.0\n"
      "vertex: 0.32 2.20 0.0 1.0 1.0 1.0 1.0 1.0 0.0 0.0 1.0\n"
      "vertex: -0.32 2.20 0.0 1.0 1.0 1.0 0.0 1.0 0.0 0.0 1.0\n"
      "index: 0 1 2\n"
      "index: 0 2 3\n"
      "index: 4 5 6\n"
      "index: 4 6 7\n";
  writeText(tmp.dir / "foliage.mesh.txt", foliageMeshSrc);
  REQUIRE(as::cookStaticMesh((tmp.dir / "foliage.mesh.txt").string(), "meshes/foliage.mesh.txt", foliageMeshGuid,
                             (tmp.dir / "foliage.amesh").string(), (tmp.dir / "foliage.amesh.meta.txt").string())
              .isOk());

  // 3 identical foliage instances widely spaced (-4.2, 0.0, +4.2) batched into 1 hardware-instanced draw call,
  // plus 1 ground plane (4 submitted items -> 2 main-pass draws).
  // Low directional sun (pitch -0.38 rad, 4-cascade CSM via shadow_cascade_distance=40.0) casts long crisp shadows
  // back onto y=0 at z in [-5.5, -1.5]; steep overhead camera (0, 6.8, 4.8, pitch -0.95) sees roots, crowns, and
  // unobstructed ground shadows cleanly separated vertically.
  const std::string sceneSrc =
      "atlantis_scene_source_version: 26\n"
      "node_count: 6\n"
      "active_camera: 6\n"
      "node: node_id=1 guid=28910000-0000-4000-8000-000000000101 parent=none position=0.0 0.0 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 mesh=28910000-0000-4000-8000-000000000004 material=28910000-0000-4000-8000-000000000002\n"
      "node: node_id=2 guid=28910000-0000-4000-8000-000000000102 parent=none position=-4.2 0.0 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 mesh=28910000-0000-4000-8000-000000000005 material=28910000-0000-4000-8000-000000000003\n"
      "node: node_id=3 guid=28910000-0000-4000-8000-000000000103 parent=none position=0.0 0.0 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 mesh=28910000-0000-4000-8000-000000000005 material=28910000-0000-4000-8000-000000000003\n"
      "node: node_id=4 guid=28910000-0000-4000-8000-000000000104 parent=none position=4.2 0.0 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 mesh=28910000-0000-4000-8000-000000000005 material=28910000-0000-4000-8000-000000000003\n"
      "node: node_id=5 guid=28910000-0000-4000-8000-000000000105 parent=none position=0.0 4.0 6.0 rotation=-0.38 0.0 0.0 scale=1.0 1.0 1.0 light=directional color=1.0 1.0 1.0 intensity=12.0 shadow_cascade_distance=40.0\n"
      "node: node_id=6 guid=28910000-0000-4000-8000-000000000106 parent=none position=0.0 6.8 4.8 rotation=-0.95 0.0 0.0 scale=1.0 1.0 1.0 camera_fov_y=1.04719758 camera_near_z=0.1 camera_far_z=100.0\n";
  const auto cookedScene = as::cookSceneSource(sceneSrc, sceneGuid);
  REQUIRE(cookedScene.isOk());
  REQUIRE(as::writeCookedScene(cookedScene.value(), (tmp.dir / "scene.ascene").string(),
                               (tmp.dir / "scene.ascene.meta.txt").string())
              .isOk());

  const std::vector<as::AssetCatalogRecord> records = {
      {.guid = texGuid, .assetId = as::assetKey(texGuid), .type = as::CatalogAssetType::Texture,
       .source = {as::CatalogRoot::Assets, "textures/white.png", ""}, .artifact = "white.atex",
       .metadata = "white.atex.meta.txt", .artifactSchema = as::kTextureArtifactSchemaVersion,
       .tool = std::string(as::kImporterVersion)},
      {.guid = groundMatGuid, .assetId = as::assetKey(groundMatGuid), .type = as::CatalogAssetType::Material,
       .source = {as::CatalogRoot::Assets, "materials/ground.material.txt", ""}, .artifact = "ground.amaterial",
       .metadata = "ground.amaterial.meta.txt", .artifactSchema = as::kMaterialArtifactSchemaVersion,
       .tool = std::string(as::kImporterVersion)},
      {.guid = foliageMatGuid, .assetId = as::assetKey(foliageMatGuid), .type = as::CatalogAssetType::Material,
       .source = {as::CatalogRoot::Assets, "materials/foliage.material.txt", ""}, .artifact = "foliage.amaterial",
       .metadata = "foliage.amaterial.meta.txt", .artifactSchema = as::kMaterialArtifactSchemaVersion,
       .tool = std::string(as::kImporterVersion)},
      {.guid = groundMeshGuid, .assetId = as::assetKey(groundMeshGuid), .type = as::CatalogAssetType::Mesh,
       .source = {as::CatalogRoot::Assets, "meshes/ground.mesh.txt", ""}, .artifact = "ground.amesh",
       .metadata = "ground.amesh.meta.txt", .artifactSchema = as::kMeshArtifactSchemaVersion,
       .tool = std::string(as::kImporterVersion)},
      {.guid = foliageMeshGuid, .assetId = as::assetKey(foliageMeshGuid), .type = as::CatalogAssetType::Mesh,
       .source = {as::CatalogRoot::Assets, "meshes/foliage.mesh.txt", ""}, .artifact = "foliage.amesh",
       .metadata = "foliage.amesh.meta.txt", .artifactSchema = as::kMeshArtifactSchemaVersion,
       .tool = std::string(as::kImporterVersion)},
      {.guid = sceneGuid, .assetId = as::assetKey(sceneGuid), .type = as::CatalogAssetType::Scene,
       .source = {as::CatalogRoot::Assets, "scenes/scene.scene.txt", ""}, .artifact = "scene.ascene",
       .metadata = "scene.ascene.meta.txt", .artifactSchema = as::kSceneShadowCascadesArtifactSchemaVersion,
       .tool = std::string(as::kSceneCookerVersion)},
  };
  const fs::path catalogPath = tmp.dir / "asset_catalog.txt";
  writeText(catalogPath, as::serializeAssetCatalog(records));

  rt::BootstrapConfig cfg{};
  cfg.applicationName = "Atlantis Spec 0289 Wind GPU Test (" + tag + ")";
  cfg.shaderManifestPath = ATLANTIS_RUNTIME_SHADER_MANIFEST_PATH;
  cfg.assetCatalogPath = catalogPath.generic_string();
  cfg.sceneAsset = sceneGuid;
  cfg.environmentArtifactPath = ATLANTIS_RUNTIME_ENVIRONMENT_ARTIFACT_PATH;
  cfg.environmentMetadataPath = ATLANTIS_RUNTIME_ENVIRONMENT_METADATA_PATH;
  cfg.renderPath = renderPath;
  if (renderPath == rt::RenderPath::Deferred) {
    cfg.deferredShaderDirectory = (fs::path(ATLANTIS_RUNTIME_SHADER_DIR).parent_path() / "deferred_opaque_probe").string();
  }

  auto appRes = rt::createRuntimeApplication(cfg);
  REQUIRE(appRes.isOk());
  rt::RuntimeApplication app = std::move(appRes.value());

  const auto capturePng = [&](const std::string& name) {
    const fs::path outPath = tmp.dir / (tag + "_" + name + ".png");
    const auto res = app.captureImage(outPath.string());
    REQUIRE(res.isOk());
    const auto decoded = atlantis::image_regression::decodePng(outPath);
    REQUIRE(decoded.isOk());
    return decoded.value();
  };

  REQUIRE(app.registerMeshWindProfile(rt::MeshWindProfile{
      .baseMeshGuid = foliageMeshGuid,
      .amplitude = 0.32f,
      .heightAnchor = 0.60f,
      .frequencyScale = 1.0f,
  }));

  // 1. Calm frame: wind strength == 0.
  REQUIRE(app.setGlobalWind(rt::GlobalWindState{.directionXZ = {1.0f, 0.0f}, .strength = 0.0f}));
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto calmStats = app.lastRenderStats();
  const auto imgCalm = capturePng("calm");

  // 2. Strong +X wind: crowns and 4-cascade CSM shadows both bend rightward (+X); roots below heightAnchor stay stationary.
  REQUIRE(app.setGlobalWind(rt::GlobalWindState{
      .directionXZ = {1.0f, 0.0f},
      .strength = 1.0f,
      .timeSeconds = 0.0f,
      .gustFrequency = 0.0f,
      .gustSpatialScale = 0.0f,
      .flutterStrength = 0.0f,
      .heightScale = 1.0f,
  }));
  app.runFrame();
  REQUIRE(app.shouldContinue());
  const auto windStats = app.lastRenderStats();
  const auto imgWind = capturePng("wind");

  // Instancing invariant: 4 submitted items (1 ground + 3 foliage) stay batched in 2 main-pass draw calls.
  INFO("renderPath=" << tag << " submitted=" << windStats.submittedDrawItems
                     << " calmDraws=" << calmStats.mainPassDraws << " windDraws=" << windStats.mainPassDraws);
  CHECK(calmStats.submittedDrawItems == 4u);
  CHECK(windStats.submittedDrawItems == 4u);
  CHECK(calmStats.mainPassDraws == 2u);
  CHECK(windStats.mainPassDraws == calmStats.mainPassDraws);

  const auto isGreenFoliage = [](std::uint8_t r, std::uint8_t g, std::uint8_t b) {
    return static_cast<int>(g) > static_cast<int>(r) + 35 && static_cast<int>(g) > static_cast<int>(b) + 35;
  };

  // Measure horizontal centroid of the center foliage's ROOT (lower band) vs CROWN (upper band).
  // Locate the green pixel vertical extent of the center tree first so assertions are resolution-independent.
  std::uint32_t minGreenY = imgCalm.pixels.height;
  std::uint32_t maxGreenY = 0u;
  const std::uint32_t cx0 = static_cast<std::uint32_t>(0.42 * imgCalm.pixels.width);
  const std::uint32_t cx1 = static_cast<std::uint32_t>(0.58 * imgCalm.pixels.width);
  for (std::uint32_t y = 0; y < imgCalm.pixels.height; ++y) {
    for (std::uint32_t x = cx0; x < cx1; ++x) {
      const std::size_t idx = (static_cast<std::size_t>(y) * imgCalm.pixels.width + x) * 4u;
      if (isGreenFoliage(imgCalm.pixels.rgba8[idx], imgCalm.pixels.rgba8[idx + 1u], imgCalm.pixels.rgba8[idx + 2u])) {
        minGreenY = std::min(minGreenY, y);
        maxGreenY = std::max(maxGreenY, y);
      }
    }
  }
  REQUIRE(maxGreenY > minGreenY + 20u);
  const double h = static_cast<double>(imgCalm.pixels.height);
  const double greenTopFrac = static_cast<double>(minGreenY) / h;
  const double greenBotFrac = static_cast<double>(maxGreenY) / h;
  const double greenSpan = greenBotFrac - greenTopFrac;

  // Root band: bottom 20% of the tree's vertical screen span (strictly below heightAnchor = 0.60).
  const double rootY0 = greenBotFrac - greenSpan * 0.20;
  const double rootY1 = greenBotFrac;
  // Crown band: top 35% of the tree's vertical screen span (well above heightAnchor).
  const double crownY0 = greenTopFrac;
  const double crownY1 = greenTopFrac + greenSpan * 0.35;

  // Isolate the center tree (at x = 0.0; side trees are at x = +/-4.2, well outside [0.40, 0.66]).
  std::uint64_t rootCalmCount = 0, rootWindCount = 0;
  const double rootCalmX = horizontalCentroidX(imgCalm, 0.42, rootY0, 0.58, rootY1, isGreenFoliage, rootCalmCount);
  const double rootWindX = horizontalCentroidX(imgWind, 0.42, rootY0, 0.58, rootY1, isGreenFoliage, rootWindCount);

  std::uint64_t crownCalmCount = 0, crownWindCount = 0;
  const double crownCalmX = horizontalCentroidX(imgCalm, 0.42, crownY0, 0.66, crownY1, isGreenFoliage, crownCalmCount);
  const double crownWindX = horizontalCentroidX(imgWind, 0.42, crownY0, 0.66, crownY1, isGreenFoliage, crownWindCount);

  INFO("renderPath=" << tag << " rootShiftPx=" << (rootWindX - rootCalmX)
                     << " crownShiftPx=" << (crownWindX - crownCalmX));
  // Root stays strictly anchored (< 1.0 px drift); crown visibly bends rightward (+X).
  CHECK(std::abs(rootWindX - rootCalmX) < 1.0);
  CHECK((crownWindX - crownCalmX) > 6.0);

  // CSM shadow lockstep check: above the green crown tip (`y < greenTopFrac`), the sunlit white ground shows the
  // dark shadow cast behind the crown (z < 0). Under +X wind, that dark shadow silhouette must shift rightward (+X).
  const double shadowY0 = std::max(0.05, greenTopFrac - 0.28);
  const double shadowY1 = std::max(shadowY0 + 0.02, greenTopFrac - 0.02);
  // Sample sunlit white ground brightness at the center-left gap between x=-4.2 and x=0 trees to get an adaptive threshold.
  const auto litGround = regionMeanRgb(imgCalm, 0.34, shadowY0, 0.41, shadowY1);
  const double litLuma = 0.299 * litGround.r + 0.587 * litGround.g + 0.114 * litGround.b;
  const auto isDarkShadow = [litLuma](std::uint8_t r, std::uint8_t g, std::uint8_t b) {
    const double luma = 0.299 * r + 0.587 * g + 0.114 * b;
    const bool neutral = std::abs(static_cast<int>(g) - static_cast<int>(r)) < 25;
    return neutral && luma < litLuma - 20.0;
  };
  std::uint64_t shadowCalmCount = 0, shadowWindCount = 0;
  const double shadowCalmX =
      horizontalCentroidX(imgCalm, 0.42, shadowY0, 0.66, shadowY1, isDarkShadow, shadowCalmCount);
  const double shadowWindX =
      horizontalCentroidX(imgWind, 0.42, shadowY0, 0.66, shadowY1, isDarkShadow, shadowWindCount);
  INFO("renderPath=" << tag << " litLuma=" << litLuma << " shadowCalmCount=" << shadowCalmCount
                     << " shadowWindCount=" << shadowWindCount
                     << " shadowShiftPx=" << (shadowWindX - shadowCalmX));
  CHECK((shadowWindX - shadowCalmX) > 4.0);

  REQUIRE(app.shutdown() == rt::RuntimeExitReason::Success);
}

}  // namespace

TEST_CASE("Spec 0289 GPU (Forward): Dynamic Point/Spot lights and AtmosphereOverride",
          "[runtime][gpu][spec0289]") {
  (void)runDynamicLightsAndAtmosphereGpuCheck(rt::RenderPath::Forward);
}

#ifdef ATLANTIS_DEFERRED_FRAME
TEST_CASE("Spec 0289 GPU (Deferred): Dynamic Point/Spot lights and AtmosphereOverride",
          "[runtime][gpu][spec0289]") {
  (void)runDynamicLightsAndAtmosphereGpuCheck(rt::RenderPath::Deferred);
}
#endif

TEST_CASE("Spec 0289 GPU (Forward): Instanced vegetation wind sway, stationary root, CSM shadow lockstep, 1 draw call",
          "[runtime][gpu][spec0289]") {
  runInstancedWindGpuCheck(rt::RenderPath::Forward);
}

#ifdef ATLANTIS_DEFERRED_FRAME
TEST_CASE("Spec 0289 GPU (Deferred): Instanced vegetation wind sway, stationary root, CSM shadow lockstep, 1 draw call",
          "[runtime][gpu][spec0289]") {
  runInstancedWindGpuCheck(rt::RenderPath::Deferred);
}
#endif
