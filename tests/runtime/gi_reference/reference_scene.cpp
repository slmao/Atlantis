#include "reference_scene.h"

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstddef>
#include <random>
#include <thread>
#include <vector>

#include "catalog_scene.h"
#include "cornell_lighting_reference.h"
#include "cornell_scene.h"
#include "triangle_bvh.h"
#include "triangle_reference.h"

namespace atlantis::gi_reference {

namespace {

using namespace atlantis::diffuse_gi_oracle;

double luminance(double r, double g, double b) noexcept {
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

bool runAnalyticCornellImpl(const ReferenceRunOptions& opts, ReferenceRunSummary& outSummary, std::string& outError) {
  if (!opts.sceneGuid.empty()) {
    outError = "Backend 'analytic' does not support --scene-guid (use --backend bvh)";
    return false;
  }
  if (opts.scene != "cornell" && opts.scene != "cornell_partition") {
    outError = "Backend 'analytic' supports only 'cornell' or 'cornell_partition' (got '" + opts.scene +
               "'; use --backend bvh)";
    return false;
  }
  if (opts.camera != "front" && opts.camera != "offscreen_red") {
    outError = "Unsupported camera '" + opts.camera + "' (expected 'front' or 'offscreen_red')";
    return false;
  }

  double partThick = opts.partitionThickness;
  if (partThick < 0.0) {
    partThick = (opts.scene == "cornell_partition") ? (6.0 / 96.0) : 0.0;
  }
  if (!std::isfinite(partThick) || partThick < 0.0) {
    outError = "Invalid partition-thickness: must be finite and >= 0";
    return false;
  }
  if (opts.scene == "cornell_partition" && partThick <= 0.0) {
    outError = "cornell_partition requires partition-thickness > 0";
    return false;
  }

  CornellScene scene = makeCanonicalCornellScene(partThick);
  const CornellCamera& cam = (opts.camera == "front") ? scene.camFront : scene.camOffscreenRed;

  const std::string caseName = opts.caseName.empty() ? opts.scene : opts.caseName;
  const CaptureInputIdentity inputIdMeta =
      makeCornellInputIdentity(scene, caseName, opts.camera, cam, opts.width, opts.height, opts.lightScale, partThick);
  const std::string inputId = computeInputId(inputIdMeta);

  scene.light.radiance = scene.light.radiance * opts.lightScale;

  const std::size_t pixelCount = static_cast<std::size_t>(opts.width) * static_cast<std::size_t>(opts.height);
  std::vector<float> giRgb(pixelCount * 3U, 0.0f);
  std::vector<float> directRgb(pixelCount * 3U, 0.0f);
  std::vector<float> depthM(pixelCount, 0.0f);
  std::vector<float> normalRgb(pixelCount * 3U, 0.0f);
  std::vector<std::int32_t> surfaceIds(pixelCount, -1);
  std::vector<std::uint8_t> mask(pixelCount, 0U);

  const double aspect = static_cast<double>(opts.width) / static_cast<double>(opts.height);
  const Vec3 camFwd = (cam.target - cam.eye).normalized();

  auto renderRow = [&](int py) {
    for (int px = 0; px < opts.width; ++px) {
      const std::size_t idx =
          static_cast<std::size_t>(py) * static_cast<std::size_t>(opts.width) + static_cast<std::size_t>(px);
      const Vec3 rayDir = cam.generateRay((px + 0.5) / opts.width, (py + 0.5) / opts.height, aspect);
      const RayHit primary = scene.intersect(cam.eye, rayDir);
      if (!primary.hit()) continue;

      const auto& rect = scene.rects[static_cast<std::size_t>(primary.surfaceId)];
      const Vec3 pos = cam.eye + rayDir * primary.t;
      const Vec3 n = rect.normal;
      surfaceIds[idx] = primary.surfaceId;
      depthM[idx] = static_cast<float>(primary.t * rayDir.dot(camFwd));
      normalRgb[idx * 3U + 0U] = static_cast<float>(n.x);
      normalRgb[idx * 3U + 1U] = static_cast<float>(n.y);
      normalRgb[idx * 3U + 2U] = static_cast<float>(n.z);

      if (primary.surfaceId == scene.ceilingId && scene.light.containsCeilingPoint(pos)) {
        mask[idx] = static_cast<std::uint8_t>(kMaskSolidHit | kMaskEmitter);
        directRgb[idx * 3U + 0U] = static_cast<float>(scene.light.radiance.x);
        directRgb[idx * 3U + 1U] = static_cast<float>(scene.light.radiance.y);
        directRgb[idx * 3U + 2U] = static_cast<float>(scene.light.radiance.z);
        continue;
      }

      mask[idx] = static_cast<std::uint8_t>(kMaskSolidHit | kMaskValidReceiver);
      const Vec3 directOut = evaluateSurfaceDirectExitant(scene, primary.surfaceId, pos);
      directRgb[idx * 3U + 0U] = static_cast<float>(directOut.x);
      directRgb[idx * 3U + 1U] = static_cast<float>(directOut.y);
      directRgb[idx * 3U + 2U] = static_cast<float>(directOut.z);

      if (opts.lightScale == 0.0) continue;

      const Vec3 helper = std::abs(n.y) < 0.9 ? Vec3{0.0, 1.0, 0.0} : Vec3{1.0, 0.0, 0.0};
      const Vec3 tAxis = helper.cross(n).normalized();
      const Vec3 bAxis = n.cross(tAxis);

      std::mt19937 rng(opts.seed ^ static_cast<std::uint32_t>(idx * 2654435761U + 17U));
      auto rand01 = [&]() { return (static_cast<double>(rng()) + 0.5) / 4294967296.0; };

      const double edgeDistU = std::min(primary.localU, 1.0 - primary.localU) * (2.0 * rect.halfU);
      const double edgeDistV = std::min(primary.localV, 1.0 - primary.localV) * (2.0 * rect.halfV);
      const bool nearSeam = std::min(edgeDistU, edgeDistV) <= 2e-3;
      const Vec3 bounceOrigin =
          atlantis::diffuse_gi_oracle::offsetPrimaryBounceOrigin(pos, n, rayDir, primary.t, 1e-6, nearSeam);
      Vec3 accumRadiance{};
      for (int s = 0; s < opts.spp; ++s) {
        const double r1 = rand01();
        const double r2 = rand01();
        const double phi = 2.0 * kPi * r1;
        const double rad = std::sqrt(r2);
        const double z = std::sqrt(std::max(0.0, 1.0 - r2));
        const Vec3 wi = (tAxis * (rad * std::cos(phi)) + bAxis * (rad * std::sin(phi)) + n * z).normalized();
        const RayHit bounce = scene.intersect(bounceOrigin, wi);
        if (!bounce.hit()) continue;
        accumRadiance = accumRadiance + evaluateSurfaceDirectExitant(scene, bounce.surfaceId, bounceOrigin + wi * bounce.t);
      }

      const Vec3 giOut = rect.albedo * (accumRadiance * (1.0 / static_cast<double>(opts.spp)));
      giRgb[idx * 3U + 0U] = static_cast<float>(giOut.x);
      giRgb[idx * 3U + 1U] = static_cast<float>(giOut.y);
      giRgb[idx * 3U + 2U] = static_cast<float>(giOut.z);
    }
  };

  unsigned int threadCount =
      (opts.threads > 0) ? static_cast<unsigned int>(opts.threads) : std::max(1U, std::thread::hardware_concurrency());
  threadCount = std::min(threadCount, static_cast<unsigned int>(opts.height));
  if (threadCount <= 1U) {
    for (int py = 0; py < opts.height; ++py) renderRow(py);
  } else {
    std::atomic<int> nextRow{0};
    std::vector<std::thread> workers;
    workers.reserve(threadCount);
    for (unsigned int t = 0; t < threadCount; ++t) {
      workers.emplace_back([&]() {
        for (;;) {
          const int py = nextRow.fetch_add(1, std::memory_order_relaxed);
          if (py >= opts.height) break;
          renderRow(py);
        }
      });
    }
    for (auto& w : workers) w.join();
  }

  const std::filesystem::path outDir = opts.outRoot / caseName / opts.camera / "ref" / std::to_string(opts.seed);
  StagedBundleDir staged;
  if (!staged.begin(outDir, outError)) return false;
  const std::filesystem::path& writeDir = staged.stagingPath();

  CaptureManifest manifest{};
  manifest.input = inputIdMeta;
  manifest.inputId = inputId;
  manifest.generation.kind = "ref";
  manifest.generation.gitSha = opts.gitSha;
  manifest.generation.buildConfig = detectBuildConfig();
  manifest.generation.platform = detectPlatform();
  manifest.generation.compiler = detectCompiler();
  manifest.generation.backend = "analytic";
  manifest.generation.directMode = "analytic";
  manifest.generation.seed = opts.seed;
  manifest.generation.spp = opts.spp;
  manifest.generation.lightShadowPairing = "exact_analytic_shadows";
  manifest.generation.primarySemantic = std::string(kSemanticDiffuseIndirect);

  CaptureFileEntry fEntry{};
  if (!writeFloat32Array(writeDir / "gi.f32.bin", giRgb, fEntry, kSemanticDiffuseIndirect, 3, outError)) return false;
  manifest.files.push_back(fEntry);
  if (!writeFloat32Array(writeDir / "direct.f32.bin", directRgb, fEntry, kSemanticDirect, 3, outError)) return false;
  manifest.files.push_back(fEntry);
  if (!writeFloat32Array(writeDir / "depth.f32.bin", depthM, fEntry, kSemanticDepth, 1, outError)) return false;
  manifest.files.push_back(fEntry);
  if (!writeFloat32Array(writeDir / "normal.f32.bin", normalRgb, fEntry, kSemanticNormal, 3, outError)) return false;
  manifest.files.push_back(fEntry);
  if (!writeInt32Array(writeDir / "surface_id.i32.bin", surfaceIds, fEntry, kSemanticSurfaceId, outError)) return false;
  manifest.files.push_back(fEntry);
  if (!writeUint8Array(writeDir / "mask.u8.bin", mask, fEntry, kSemanticMask, outError)) return false;
  manifest.files.push_back(fEntry);

  if (!writeManifestAtomic(writeDir, manifest, outError, extractCornellRegionIds(scene))) return false;
  if (!staged.commit(outError)) return false;

  ReferenceRunSummary summary{};
  summary.outputDir = outDir;
  summary.inputId = inputId;
  double sumLum = 0.0;
  for (std::size_t i = 0; i < pixelCount; ++i) {
    if (!isPrimaryScoredMask(mask[i])) continue;
    ++summary.primaryMaskPixels;
    sumLum += luminance(giRgb[i * 3U + 0U], giRgb[i * 3U + 1U], giRgb[i * 3U + 2U]);
    if (surfaceIds[i] == scene.redWallId) ++summary.redWallPixels;
    if (surfaceIds[i] == scene.tallBoxRedFacingId) ++summary.tallBoxRedPixels;
    if (surfaceIds[i] == scene.shortBoxGreenFacingId) ++summary.shortBoxGreenPixels;
  }
  summary.meanLuminance =
      (summary.primaryMaskPixels > 0U) ? (sumLum / static_cast<double>(summary.primaryMaskPixels)) : 0.0;
  outSummary = std::move(summary);
  return true;
}

bool runBvhReferenceImpl(const ReferenceRunOptions& opts, const std::string& resolvedCamera,
                         ReferenceRunSummary& outSummary, std::string& outError) {
  TriangleDirectMode directMode = TriangleDirectMode::AreaMc;
  if (opts.directMode == "area-mc") {
    directMode = TriangleDirectMode::AreaMc;
  } else if (opts.directMode == "cornell-grid4") {
    directMode = TriangleDirectMode::CornellGrid4;
  } else {
    outError = "Unsupported --direct-mode '" + opts.directMode + "' (expected 'area-mc' or 'cornell-grid4')";
    return false;
  }

  LoadedReferenceScene loaded{};
  if (!opts.sceneGuid.empty()) {
    if (!loadCatalogReferenceScene(opts.catalogPath, opts.sceneGuid, opts.caseName, resolvedCamera, opts.width,
                                   opts.height, opts.lightScale, loaded, outError)) {
      return false;
    }
  } else {
    if (!loadBuiltInReferenceScene(opts.scene, opts.caseName, resolvedCamera, opts.width, opts.height, opts.lightScale,
                                   opts.partitionThickness, opts.catalogPath, loaded, outError)) {
      return false;
    }
  }

  TriangleBvh bvh;
  if (!bvh.build(loaded.triScene.triangles, outError)) return false;

  TriangleRenderBuffers bufs{};
  if (!renderTriangleSingleBounceReference(bvh, loaded.triScene, loaded.camera, opts.width, opts.height, opts.spp,
                                           opts.seed, directMode, opts.threads, bufs, outError)) {
    return false;
  }

  const std::filesystem::path outDir =
      opts.outRoot / loaded.caseName / loaded.cameraName / "ref" / std::to_string(opts.seed);
  StagedBundleDir staged;
  if (!staged.begin(outDir, outError)) return false;
  const std::filesystem::path& writeDir = staged.stagingPath();

  CaptureManifest manifest{};
  manifest.input = loaded.inputIdentity;
  manifest.inputId = loaded.inputId;
  manifest.generation.kind = "ref";
  manifest.generation.gitSha = opts.gitSha;
  manifest.generation.buildConfig = detectBuildConfig();
  manifest.generation.platform = detectPlatform();
  manifest.generation.compiler = detectCompiler();
  manifest.generation.backend = "bvh";
  manifest.generation.directMode = opts.directMode;
  manifest.generation.seed = opts.seed;
  manifest.generation.spp = opts.spp;
  manifest.generation.lightShadowPairing = "exact_triangle_shadows";
  manifest.generation.primarySemantic = std::string(kSemanticDiffuseIndirect);

  CaptureFileEntry fEntry{};
  if (!writeFloat32Array(writeDir / "gi.f32.bin", bufs.giRgb, fEntry, kSemanticDiffuseIndirect, 3, outError)) return false;
  manifest.files.push_back(fEntry);
  if (!writeFloat32Array(writeDir / "direct.f32.bin", bufs.directRgb, fEntry, kSemanticDirect, 3, outError)) return false;
  manifest.files.push_back(fEntry);
  if (!writeFloat32Array(writeDir / "depth.f32.bin", bufs.depthM, fEntry, kSemanticDepth, 1, outError)) return false;
  manifest.files.push_back(fEntry);
  if (!writeFloat32Array(writeDir / "normal.f32.bin", bufs.normalRgb, fEntry, kSemanticNormal, 3, outError)) return false;
  manifest.files.push_back(fEntry);
  if (!writeInt32Array(writeDir / "surface_id.i32.bin", bufs.surfaceIds, fEntry, kSemanticSurfaceId, outError)) {
    return false;
  }
  manifest.files.push_back(fEntry);
  if (!writeUint8Array(writeDir / "mask.u8.bin", bufs.mask, fEntry, kSemanticMask, outError)) return false;
  manifest.files.push_back(fEntry);

  if (!writeManifestAtomic(writeDir, manifest, outError, loaded.triScene.regionIds)) return false;
  if (!staged.commit(outError)) return false;

  ReferenceRunSummary summary{};
  summary.outputDir = outDir;
  summary.inputId = loaded.inputId;
  summary.primaryMaskPixels = bufs.primaryMaskPixels;
  summary.pureMetalPixels = bufs.pureMetalPixels;
  summary.triangleCount = loaded.triangleCount;
  summary.meanLuminance = bufs.meanLuminance;
  if (loaded.triScene.regionIds.has_value()) {
    const auto& r = *loaded.triScene.regionIds;
    for (std::size_t i = 0; i < bufs.mask.size(); ++i) {
      if (!isPrimaryScoredMask(bufs.mask[i])) continue;
      if (r.redWallId >= 0 && bufs.surfaceIds[i] == r.redWallId) ++summary.redWallPixels;
      if (r.tallBoxRedFacingId >= 0 && bufs.surfaceIds[i] == r.tallBoxRedFacingId) ++summary.tallBoxRedPixels;
      if (r.shortBoxGreenFacingId >= 0 && bufs.surfaceIds[i] == r.shortBoxGreenFacingId) ++summary.shortBoxGreenPixels;
    }
  }
  outSummary = std::move(summary);
  return true;
}

}  // namespace

bool runGiReference(const ReferenceRunOptions& opts, ReferenceRunSummary& outSummary, std::string& outError) {
  std::string resolvedCamera = opts.camera;
  if (!opts.cameraExplicit && !opts.sceneGuid.empty()) {
    resolvedCamera = "active";
  }
  const std::string resolvedCase =
      !opts.caseName.empty() ? opts.caseName : (!opts.sceneGuid.empty() ? opts.sceneGuid : opts.scene);
  // Invalidate any stale target manifest up front so early validation/load failures never leave prior data valid.
  if (!opts.outRoot.empty() && !resolvedCase.empty() && !resolvedCamera.empty()) {
    invalidateManifestIfExists(opts.outRoot / resolvedCase / resolvedCamera / "ref" / std::to_string(opts.seed));
  }

  if (opts.sceneExplicit && !opts.sceneGuid.empty()) {
    outError = "--scene and --scene-guid are mutually exclusive";
    return false;
  }
  if (opts.width <= 0 || opts.height <= 0 ||
      static_cast<std::uint64_t>(opts.width) * static_cast<std::uint64_t>(opts.height) > 67'108'864ULL) {
    outError = "Invalid image dimensions: width and height must be positive and <= 64M pixels";
    return false;
  }
  if (opts.spp <= 0) {
    outError = "Invalid spp: must be > 0";
    return false;
  }
  if (!std::isfinite(opts.lightScale) || opts.lightScale < 0.0) {
    outError = "Invalid light-scale: must be finite and >= 0";
    return false;
  }
  if (opts.outRoot.empty()) {
    outError = "Missing required --out directory";
    return false;
  }

  std::string resolvedBackend = opts.backend;
  if (!opts.backendExplicit && (!opts.sceneGuid.empty() || opts.scene == "mesh_room")) {
    resolvedBackend = "bvh";
  }

  if (resolvedBackend == "analytic") {
    return runAnalyticCornellImpl(opts, outSummary, outError);
  }
  if (resolvedBackend == "bvh") {
    return runBvhReferenceImpl(opts, resolvedCamera, outSummary, outError);
  }
  outError = "Unsupported --backend '" + resolvedBackend + "' (expected 'analytic' or 'bvh')";
  return false;
}

bool runAnalyticCornellReference(const ReferenceRunOptions& opts, ReferenceRunSummary& outSummary,
                                 std::string& outError) {
  return runGiReference(opts, outSummary, outError);
}

}  // namespace atlantis::gi_reference
