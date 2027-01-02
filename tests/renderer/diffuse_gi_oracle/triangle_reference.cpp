#include "triangle_reference.h"

#include <algorithm>
#include <atomic>
#include <cmath>
#include <limits>
#include <random>
#include <thread>
#include <unordered_map>

namespace atlantis::gi_reference {

namespace {

using atlantis::diffuse_gi_oracle::kPi;

double luminanceRgb(double r, double g, double b) noexcept {
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

double areaLightRangeWeight(const TriangleAreaLight& l, Vec3d pos) noexcept {
  const Vec3d toPos = pos - l.center;
  const double projU = std::clamp(toPos.dot(l.u), -l.halfU, l.halfU);
  const double projV = std::clamp(toPos.dot(l.v), -l.halfV, l.halfV);
  const Vec3d closest = l.center + l.u * projU + l.v * projV;
  const double dClosest = (pos - closest).length();
  if (dClosest >= l.range || l.range <= 1e-4) return 0.0;
  const double r = dClosest / l.range;
  const double r2 = r * r;
  const double w = std::clamp(1.0 - r2 * r2, 0.0, 1.0);
  return w * w;
}

Vec3d evaluateAreaLightGrid4(const TriangleBvh& bvh, const TriangleAreaLight& l, Vec3d p, Vec3d normal) noexcept {
  const double wRange = areaLightRangeWeight(l, p);
  if (wRange <= 1e-5) return {};
  constexpr int kGrid = 4;
  const double dArea = l.area() / static_cast<double>(kGrid * kGrid);
  const Vec3d origin = offsetRayOrigin(p, normal, 1.0);
  Vec3d irr{};
  for (int sy = 0; sy < kGrid; ++sy) {
    for (int sx = 0; sx < kGrid; ++sx) {
      const double su = ((sx + 0.5) / kGrid * 2.0 - 1.0) * l.halfU;
      const double sv = ((sy + 0.5) / kGrid * 2.0 - 1.0) * l.halfV;
      const Vec3d lp = l.center + l.u * su + l.v * sv;
      const Vec3d toLight = lp - p;
      const double distSq = toLight.lengthSq();
      if (distSq <= 1e-10) continue;
      const double dist = std::sqrt(distSq);
      const Vec3d wi = toLight * (1.0 / dist);
      const double cosRecv = normal.dot(wi);
      const double rawCosEmit = l.normal.dot(wi * -1.0);
      const double cosEmit = l.twoSided ? std::abs(rawCosEmit) : rawCosEmit;
      if (cosRecv <= 0.0 || cosEmit <= 0.0) continue;
      const Vec3d shadowVec = lp - origin;
      const double shadowDist = shadowVec.length();
      if (shadowDist > 1e-9) {
        const Vec3d shadowDir = shadowVec * (1.0 / shadowDist);
        const double tMax = shadowDist * (1.0 - 1e-7) - 1e-9;
        if (tMax > 0.0 && bvh.occluded(origin, shadowDir, 0.0, tMax)) continue;
      }
      const double form = (cosRecv * cosEmit / distSq) * dArea * wRange;
      irr = irr + l.radiance * form;
    }
  }
  return irr;
}

Vec3d evaluateAreaLightMcSample(const TriangleBvh& bvh, const TriangleAreaLight& l, Vec3d p, Vec3d normal, double u01,
                                double v01) noexcept {
  const double wRange = areaLightRangeWeight(l, p);
  if (wRange <= 1e-5) return {};
  const double area = l.area();
  if (area <= 1e-12) return {};
  const Vec3d origin = offsetRayOrigin(p, normal, 1.0);
  const double su = (2.0 * u01 - 1.0) * l.halfU;
  const double sv = (2.0 * v01 - 1.0) * l.halfV;
  const Vec3d lp = l.center + l.u * su + l.v * sv;
  const Vec3d toLight = lp - p;
  const double distSq = toLight.lengthSq();
  if (distSq <= 1e-10) return {};
  const double dist = std::sqrt(distSq);
  const Vec3d wi = toLight * (1.0 / dist);
  const double cosRecv = normal.dot(wi);
  const double rawCosEmit = l.normal.dot(wi * -1.0);
  const double cosEmit = l.twoSided ? std::abs(rawCosEmit) : rawCosEmit;
  if (cosRecv <= 0.0 || cosEmit <= 0.0) return {};
  const Vec3d shadowVec = lp - origin;
  const double shadowDist = shadowVec.length();
  if (shadowDist > 1e-9) {
    const Vec3d shadowDir = shadowVec * (1.0 / shadowDist);
    const double tMax = shadowDist * (1.0 - 1e-7) - 1e-9;
    if (tMax > 0.0 && bvh.occluded(origin, shadowDir, 0.0, tMax)) return {};
  }
  // pA = 1 / area => irradiance sample = Le * cosRecv * cosEmit * wRange * area / distSq.
  return l.radiance * ((cosRecv * cosEmit * wRange * area) / distSq);
}

Vec3d evaluateNonAreaDirectIrradiance(const TriangleBvh& bvh, const TriangleSceneData& scene, Vec3d p,
                                      Vec3d normal) noexcept {
  Vec3d irr{};
  const Vec3d origin = offsetRayOrigin(p, normal, 1.0);
  constexpr double kInf = std::numeric_limits<double>::infinity();

  for (const auto& dl : scene.directionalLights) {
    if (dl.intensity <= 0.0) continue;
    const Vec3d wi = (dl.direction * -1.0).normalized();
    const double cosRecv = normal.dot(wi);
    if (cosRecv <= 0.0) continue;
    if (bvh.occluded(origin, wi, 0.0, kInf)) continue;
    irr = irr + dl.color * (dl.intensity * cosRecv);
  }

  for (const auto& pl : scene.pointLights) {
    if (pl.intensity <= 0.0 || pl.range <= 1e-6) continue;
    const Vec3d toLight = pl.position - p;
    const double dist = toLight.length();
    if (dist <= 1e-6 || dist >= pl.range) continue;
    const Vec3d wi = toLight * (1.0 / dist);
    const double cosRecv = normal.dot(wi);
    if (cosRecv <= 0.0) continue;
    // Match light_surfaces.comp.slang linear point-light attenuation max(1 - d / range, 0).
    const double atten = std::clamp(1.0 - dist / pl.range, 0.0, 1.0);
    if (atten <= 0.0) continue;
    const Vec3d shadowVec = pl.position - origin;
    const double shadowDist = shadowVec.length();
    if (shadowDist > 1e-9) {
      const Vec3d shadowDir = shadowVec * (1.0 / shadowDist);
      const double tMax = shadowDist * (1.0 - 1e-7) - 1e-9;
      if (tMax > 0.0 && bvh.occluded(origin, shadowDir, 0.0, tMax)) continue;
    }
    irr = irr + pl.color * (pl.intensity * atten * cosRecv);
  }
  return irr;
}

}  // namespace

bool TriangleAreaLight::containsEmitterPoint(std::int32_t surfaceId, Vec3d p, double eps) const noexcept {
  if (emitterSurfaceId < 0 || surfaceId != emitterSurfaceId) return false;
  const Vec3d q = p - center;
  if (std::abs(q.dot(normal)) > eps) return false;
  return std::abs(q.dot(u)) <= halfU + 1e-6 && std::abs(q.dot(v)) <= halfV + 1e-6;
}

Vec3d TriangleCamera::generateRay(double u, double v, double aspect) const noexcept {
  const double tanHalfY = std::tan(0.5 * fovYRad);
  const double ndcX = 2.0 * u - 1.0;
  const double ndcY = 1.0 - 2.0 * v;
  return (forward + right * (ndcX * aspect * tanHalfY) + up * (ndcY * tanHalfY)).normalized();
}

TriangleCamera makeTriangleCameraFromCornell(const atlantis::diffuse_gi_oracle::CornellCamera& cam, int width,
                                             int height) noexcept {
  const double aspect = static_cast<double>(width) / static_cast<double>(height);
  const Vec3d fwd = (cam.target - cam.eye).normalized();
  const Vec3d right = fwd.cross(cam.up).normalized();
  const Vec3d camUp = right.cross(fwd).normalized();
  return TriangleCamera{
      .eye = cam.eye,
      .right = right,
      .up = camUp,
      .forward = fwd,
      .fovYRad = cam.fovYRad,
      .nearZ = cam.nearZ,
      .farZ = cam.farZ,
      .viewMatrix = cam.viewMatrix(),
      .projectionMatrix = cam.projectionMatrix(aspect),
  };
}

TriangleSceneData triangulateCornellScene(const atlantis::diffuse_gi_oracle::CornellScene& scene, double lightScale) {
  TriangleSceneData out{};
  out.materials.reserve(scene.rects.size());
  out.triangles.reserve(scene.rects.size() * 2U);

  for (std::size_t i = 0; i < scene.rects.size(); ++i) {
    const auto& r = scene.rects[i];
    const std::uint32_t matIdx = static_cast<std::uint32_t>(out.materials.size());
    out.materials.push_back(TriangleMaterial{
        .linearAlbedo = r.albedo,
        .pureMetal = false,
        .doubleSided = false,
    });

    Vec3d c0 = r.center - r.u * r.halfU - r.v * r.halfV;
    Vec3d c1 = r.center + r.u * r.halfU - r.v * r.halfV;
    Vec3d c2 = r.center + r.u * r.halfU + r.v * r.halfV;
    Vec3d c3 = r.center - r.u * r.halfU + r.v * r.halfV;
    if ((c1 - c0).cross(c2 - c0).dot(r.normal) < 0.0) {
      std::swap(c1, c3);
    }

    auto pushTri = [&](Vec3d a, Vec3d b, Vec3d c, std::uint32_t idxOff) {
      TrianglePrimitive tri{};
      tri.p0 = a;
      tri.p1 = b;
      tri.p2 = c;
      tri.geomNormal = (b - a).cross(c - a).normalized();
      tri.primitiveId = static_cast<std::uint32_t>(out.triangles.size());
      tri.instanceId = static_cast<std::uint32_t>(i);
      tri.surfaceId = r.surfaceId;
      tri.materialIndex = matIdx;
      tri.sourceIndexOffset = idxOff;
      tri.doubleSided = false;
      out.triangles.push_back(tri);
    };
    pushTri(c0, c1, c2, 0U);
    pushTri(c0, c2, c3, 3U);
  }

  out.areaLights.push_back(TriangleAreaLight{
      .center = scene.light.center,
      .u = scene.light.u,
      .v = scene.light.v,
      .normal = scene.light.normal,
      .halfU = scene.light.halfU,
      .halfV = scene.light.halfV,
      .radiance = scene.light.radiance * lightScale,
      .range = 1024.0,
      .twoSided = false,
      .emitterSurfaceId = scene.ceilingId,
  });
  out.regionIds = extractCornellRegionIds(scene);
  return out;
}

std::string computeTriangleGeometryDigest(const TriangleSceneData& scene) {
  Fnv1a64 h;
  h.updateString("triangle_scene_v1");
  h.updateUint64(static_cast<std::uint64_t>(scene.triangles.size()));
  for (const auto& t : scene.triangles) {
    h.updateUint32(t.primitiveId);
    h.updateUint32(t.instanceId);
    h.updateInt32(t.surfaceId);
    h.updateUint32(t.materialIndex);
    h.updateUint32(t.doubleSided ? 1U : 0U);
    h.updateDouble(t.p0.x);
    h.updateDouble(t.p0.y);
    h.updateDouble(t.p0.z);
    h.updateDouble(t.p1.x);
    h.updateDouble(t.p1.y);
    h.updateDouble(t.p1.z);
    h.updateDouble(t.p2.x);
    h.updateDouble(t.p2.y);
    h.updateDouble(t.p2.z);
    h.updateDouble(t.geomNormal.x);
    h.updateDouble(t.geomNormal.y);
    h.updateDouble(t.geomNormal.z);
  }
  h.updateUint64(static_cast<std::uint64_t>(scene.materials.size()));
  for (const auto& m : scene.materials) {
    h.updateDouble(m.linearAlbedo.x);
    h.updateDouble(m.linearAlbedo.y);
    h.updateDouble(m.linearAlbedo.z);
    h.updateUint32(m.pureMetal ? 1U : 0U);
    h.updateUint32(m.doubleSided ? 1U : 0U);
  }
  return h.finishHex();
}

Vec3d evaluateTriangleDirectExitant(const TriangleBvh& bvh, const TriangleSceneData& scene, const TriangleHit& hit,
                                    Vec3d hitPos, Vec3d shadingNormal, TriangleDirectMode mode, double uSample,
                                    double vSample) noexcept {
  if (!hit.hit() || hit.materialIndex >= scene.materials.size()) return {};
  const auto& mat = scene.materials[hit.materialIndex];
  if (mat.pureMetal) return {};

  // Exclude primary emitter patches from secondary-bounce direct lighting (prevents double-counting).
  for (const auto& al : scene.areaLights) {
    if (al.containsEmitterPoint(hit.surfaceId, hitPos)) return {};
  }

  Vec3d irr = evaluateNonAreaDirectIrradiance(bvh, scene, hitPos, shadingNormal);
  for (const auto& al : scene.areaLights) {
    if (al.radiance.x <= 0.0 && al.radiance.y <= 0.0 && al.radiance.z <= 0.0) continue;
    if (mode == TriangleDirectMode::CornellGrid4) {
      irr = irr + evaluateAreaLightGrid4(bvh, al, hitPos, shadingNormal);
    } else {
      irr = irr + evaluateAreaLightMcSample(bvh, al, hitPos, shadingNormal, uSample, vSample);
    }
  }
  return mat.linearAlbedo * irr * (1.0 / kPi);
}

bool renderTriangleSingleBounceReference(const TriangleBvh& bvh, const TriangleSceneData& scene,
                                         const TriangleCamera& camera, int width, int height, int spp,
                                         std::uint32_t seed, TriangleDirectMode directMode, int threads,
                                         TriangleRenderBuffers& outBuffers, std::string& outError) {
  if (width <= 0 || height <= 0) {
    outError = "Invalid dimensions for triangle reference";
    return false;
  }
  if (spp <= 0) {
    outError = "Invalid spp (must be > 0)";
    return false;
  }
  if (camera.nearZ <= 0.0 || camera.farZ <= camera.nearZ) {
    outError = "Invalid camera nearZ/farZ";
    return false;
  }

  const std::size_t pixelCount = static_cast<std::size_t>(width) * static_cast<std::size_t>(height);
  TriangleRenderBuffers out{};
  out.width = width;
  out.height = height;
  out.giRgb.assign(pixelCount * 3U, 0.0f);
  out.directRgb.assign(pixelCount * 3U, 0.0f);
  out.depthM.assign(pixelCount, 0.0f);
  out.normalRgb.assign(pixelCount * 3U, 0.0f);
  out.surfaceIds.assign(pixelCount, -1);
  out.mask.assign(pixelCount, 0U);

  const double aspect = static_cast<double>(width) / static_cast<double>(height);
  constexpr int kTile = 16;
  const int tilesX = (width + kTile - 1) / kTile;
  const int tilesY = (height + kTile - 1) / kTile;
  const int totalTiles = tilesX * tilesY;

  const auto bvhTris = bvh.triangles();
  // Spec 0391 B6 (P2-2): classify each triangle edge as seam/boundary (bit=1) vs coplanar internal diagonal (bit=0).
  std::vector<std::uint8_t> triSeamEdgeMask(bvhTris.size(), 7U);
  std::uint32_t maxPrimId = 0U;
  for (const auto& t : bvhTris) maxPrimId = std::max(maxPrimId, t.primitiveId);
  std::vector<std::uint32_t> primIdToIdx;
  std::unordered_map<std::uint32_t, std::uint32_t> primIdSparse;
  const bool densePrimId = !bvhTris.empty() && maxPrimId <= bvhTris.size() * 4U + 1024U;
  if (densePrimId) {
    primIdToIdx.assign(static_cast<std::size_t>(maxPrimId) + 1U, UINT32_MAX);
  }
  {
    struct QuantVertex {
      std::int64_t x, y, z;
      bool operator==(const QuantVertex&) const noexcept = default;
      bool operator<(const QuantVertex& o) const noexcept {
        if (x != o.x) return x < o.x;
        if (y != o.y) return y < o.y;
        return z < o.z;
      }
    };
    struct EdgeKey {
      QuantVertex a, b;
      bool operator==(const EdgeKey&) const noexcept = default;
    };
    struct EdgeKeyHash {
      std::size_t operator()(const EdgeKey& k) const noexcept {
        auto mix = [](std::size_t h, std::int64_t v) noexcept {
          return h ^ (static_cast<std::size_t>(v) + 0x9E3779B97F4A7C15ULL + (h << 6U) + (h >> 2U));
        };
        std::size_t h = mix(0U, k.a.x);
        h = mix(h, k.a.y);
        h = mix(h, k.a.z);
        h = mix(h, k.b.x);
        h = mix(h, k.b.y);
        return mix(h, k.b.z);
      }
    };
    struct EdgeUse {
      std::uint32_t triIdx = 0U;
      std::uint8_t edgeBit = 0U;
      std::uint8_t count = 0U;
    };
    auto quantize = [](Vec3d p) noexcept -> QuantVertex {
      return {static_cast<std::int64_t>(std::llround(p.x * 1e5)),
              static_cast<std::int64_t>(std::llround(p.y * 1e5)),
              static_cast<std::int64_t>(std::llround(p.z * 1e5))};
    };
    std::unordered_map<EdgeKey, EdgeUse, EdgeKeyHash> edges;
    edges.reserve(bvhTris.size() * 3U);
    for (std::size_t i = 0U; i < bvhTris.size(); ++i) {
      const auto& t = bvhTris[i];
      if (densePrimId) primIdToIdx[t.primitiveId] = static_cast<std::uint32_t>(i);
      else primIdSparse[t.primitiveId] = static_cast<std::uint32_t>(i);
      const std::array<QuantVertex, 3> qv{quantize(t.p0), quantize(t.p1), quantize(t.p2)};
      constexpr std::array<std::pair<int, int>, 3> kPairs{{{0, 1}, {1, 2}, {2, 0}}};
      for (int e = 0; e < 3; ++e) {
        QuantVertex a = qv[static_cast<std::size_t>(kPairs[static_cast<std::size_t>(e)].first)];
        QuantVertex b = qv[static_cast<std::size_t>(kPairs[static_cast<std::size_t>(e)].second)];
        if (b < a) std::swap(a, b);
        const EdgeKey key{a, b};
        const std::uint8_t bit = static_cast<std::uint8_t>(1U << static_cast<unsigned>(e));
        auto it = edges.find(key);
        if (it == edges.end()) {
          edges.emplace(key, EdgeUse{static_cast<std::uint32_t>(i), bit, 1U});
        } else if (it->second.count == 1U) {
          it->second.count = 2U;
          if (std::abs(bvhTris[it->second.triIdx].geomNormal.dot(t.geomNormal)) > 0.9999) {
            triSeamEdgeMask[it->second.triIdx] = static_cast<std::uint8_t>(triSeamEdgeMask[it->second.triIdx] & ~it->second.edgeBit);
            triSeamEdgeMask[i] = static_cast<std::uint8_t>(triSeamEdgeMask[i] & ~bit);
          }
        } else {
          // Non-manifold edge (>2 incident triangles): treat as geometric seam.
          triSeamEdgeMask[it->second.triIdx] = static_cast<std::uint8_t>(triSeamEdgeMask[it->second.triIdx] | it->second.edgeBit);
          triSeamEdgeMask[i] = static_cast<std::uint8_t>(triSeamEdgeMask[i] | bit);
          it->second.count = 3U;
        }
      }
    }
  }
  auto isHitNearGeometricSeam = [&](const TriangleHit& h) noexcept -> bool {
    std::uint32_t ti = UINT32_MAX;
    if (densePrimId && h.primitiveId < primIdToIdx.size()) {
      ti = primIdToIdx[h.primitiveId];
    } else if (!densePrimId) {
      const auto it = primIdSparse.find(h.primitiveId);
      if (it != primIdSparse.end()) ti = it->second;
    }
    if (ti == UINT32_MAX) return true;
    const std::uint8_t mask = triSeamEdgeMask[ti];
    if (mask == 0U) return false;
    const auto& tri = bvhTris[ti];
    const double twoArea = (tri.p1 - tri.p0).cross(tri.p2 - tri.p0).length();
    const double w0 = std::max(0.0, 1.0 - h.u - h.v);
    // Edge 0=(p0,p1) opp p2(v); Edge 1=(p1,p2) opp p0(w0); Edge 2=(p2,p0) opp p1(u).
    if ((mask & 1U) != 0U) {
      const double len = (tri.p1 - tri.p0).length();
      if (len > 1e-12 && (h.v * twoArea / len) <= 2e-3) return true;
    }
    if ((mask & 2U) != 0U) {
      const double len = (tri.p2 - tri.p1).length();
      if (len > 1e-12 && (w0 * twoArea / len) <= 2e-3) return true;
    }
    if ((mask & 4U) != 0U) {
      const double len = (tri.p0 - tri.p2).length();
      if (len > 1e-12 && (h.u * twoArea / len) <= 2e-3) return true;
    }
    return false;
  };

  std::vector<std::uint8_t> pureMetalFlags(pixelCount, 0U);
  auto renderTile = [&](int tileIdx) {
    const int ty = tileIdx / tilesX;
    const int tx = tileIdx % tilesX;
    const int y0 = ty * kTile;
    const int y1 = std::min(y0 + kTile, height);
    const int x0 = tx * kTile;
    const int x1 = std::min(x0 + kTile, width);

    for (int py = y0; py < y1; ++py) {
      for (int px = x0; px < x1; ++px) {
        const std::size_t idx =
            static_cast<std::size_t>(py) * static_cast<std::size_t>(width) + static_cast<std::size_t>(px);
        const Vec3d rayDir = camera.generateRay((px + 0.5) / width, (py + 0.5) / height, aspect);
        const double cosFwd = rayDir.dot(camera.forward);
        if (cosFwd <= 1e-8) continue;
        const double tClipMin = camera.nearZ / cosFwd;
        const double tClipMax = camera.farZ / cosFwd;

        const TriangleHit primary = bvh.closestHit(camera.eye, rayDir, tClipMin, tClipMax);
        if (!primary.hit()) continue;
        if (primary.materialIndex >= scene.materials.size()) continue;
        const auto& mat = scene.materials[primary.materialIndex];

        const Vec3d pos = camera.eye + rayDir * primary.t;
        const Vec3d n = (primary.frontFace || !primary.doubleSided) ? primary.geomNormal : (primary.geomNormal * -1.0);
        out.surfaceIds[idx] = primary.surfaceId;
        out.depthM[idx] = static_cast<float>(primary.t * cosFwd);
        out.normalRgb[idx * 3U + 0U] = static_cast<float>(n.x);
        out.normalRgb[idx * 3U + 1U] = static_cast<float>(n.y);
        out.normalRgb[idx * 3U + 2U] = static_cast<float>(n.z);

        // Check primary emitter patch exclusion (e.g. Cornell ceiling light).
        bool isEmitter = false;
        for (const auto& al : scene.areaLights) {
          if (al.containsEmitterPoint(primary.surfaceId, pos)) {
            out.mask[idx] = static_cast<std::uint8_t>(kMaskSolidHit | kMaskEmitter);
            out.directRgb[idx * 3U + 0U] = static_cast<float>(al.radiance.x);
            out.directRgb[idx * 3U + 1U] = static_cast<float>(al.radiance.y);
            out.directRgb[idx * 3U + 2U] = static_cast<float>(al.radiance.z);
            isEmitter = true;
            break;
          }
        }
        if (isEmitter) continue;

        if (mat.pureMetal || (!primary.frontFace && !primary.doubleSided)) {
          out.mask[idx] = kMaskSolidHit;  // Occluder only, excluded from diffuse primary mask M.
          if (mat.pureMetal) pureMetalFlags[idx] = 1U;
          continue;
        }

        out.mask[idx] = static_cast<std::uint8_t>(kMaskSolidHit | kMaskValidReceiver);
        const Vec3d directOut =
            evaluateTriangleDirectExitant(bvh, scene, primary, pos, n, TriangleDirectMode::CornellGrid4, 0.5, 0.5);
        out.directRgb[idx * 3U + 0U] = static_cast<float>(directOut.x);
        out.directRgb[idx * 3U + 1U] = static_cast<float>(directOut.y);
        out.directRgb[idx * 3U + 2U] = static_cast<float>(directOut.z);

        const Vec3d helper = std::abs(n.y) < 0.9 ? Vec3d{0.0, 1.0, 0.0} : Vec3d{1.0, 0.0, 0.0};
        const Vec3d tAxis = helper.cross(n).normalized();
        const Vec3d bAxis = n.cross(tAxis);

        std::mt19937 rng(seed ^ static_cast<std::uint32_t>(idx * 2654435761U + 17U));
        auto rand01 = [&]() { return (static_cast<double>(rng()) + 0.5) / 4294967296.0; };

        const bool nearSeam = isHitNearGeometricSeam(primary);
        const Vec3d bounceOrigin =
            atlantis::diffuse_gi_oracle::offsetPrimaryBounceOrigin(pos, n, rayDir, primary.t, tClipMin, nearSeam);
        Vec3d accumRadiance{};
        for (int s = 0; s < spp; ++s) {
          const double r1 = rand01();
          const double r2 = rand01();
          const double phi = 2.0 * kPi * r1;
          const double rad = std::sqrt(r2);
          const double z = std::sqrt(std::max(0.0, 1.0 - r2));
          const Vec3d wi = (tAxis * (rad * std::cos(phi)) + bAxis * (rad * std::sin(phi)) + n * z).normalized();

          double areaU = 0.5;
          double areaV = 0.5;
          if (directMode == TriangleDirectMode::AreaMc) {
            areaU = rand01();
            areaV = rand01();
          }

          // Match analytic CornellScene::intersect secondary tMin = 1e-6 to avoid corner-crease mismatch (P1-3).
          constexpr double kSecondaryRayTMin = 1e-6;
          const TriangleHit bounce =
              bvh.closestHit(bounceOrigin, wi, kSecondaryRayTMin, std::numeric_limits<double>::infinity());
          if (!bounce.hit()) continue;
          // Single-sided back-face hit blocks without emitting; double-sided flips normal toward ray.
          if (!bounce.frontFace && !bounce.doubleSided) continue;
          const Vec3d bounceN = bounce.frontFace ? bounce.geomNormal : (bounce.geomNormal * -1.0);
          const Vec3d bouncePos = bounceOrigin + wi * bounce.t;
          if (directMode == TriangleDirectMode::AreaMc && scene.areaLights.size() > 1U) {
            // Independent uniform sample per area light for multi-area-light scenes.
            if (bounce.materialIndex < scene.materials.size() && !scene.materials[bounce.materialIndex].pureMetal) {
              bool hitEmit = false;
              for (const auto& al : scene.areaLights) {
                if (al.containsEmitterPoint(bounce.surfaceId, bouncePos)) {
                  hitEmit = true;
                  break;
                }
              }
              if (!hitEmit) {
                Vec3d irr = evaluateNonAreaDirectIrradiance(bvh, scene, bouncePos, bounceN);
                for (std::size_t ai = 0; ai < scene.areaLights.size(); ++ai) {
                  const double au = (ai == 0U) ? areaU : rand01();
                  const double av = (ai == 0U) ? areaV : rand01();
                  irr = irr + evaluateAreaLightMcSample(bvh, scene.areaLights[ai], bouncePos, bounceN, au, av);
                }
                accumRadiance = accumRadiance + scene.materials[bounce.materialIndex].linearAlbedo * irr * (1.0 / kPi);
              }
            }
          } else {
            accumRadiance = accumRadiance + evaluateTriangleDirectExitant(bvh, scene, bounce, bouncePos, bounceN,
                                                                          directMode, areaU, areaV);
          }
        }

        const Vec3d giOut = mat.linearAlbedo * (accumRadiance * (1.0 / static_cast<double>(spp)));
        out.giRgb[idx * 3U + 0U] = static_cast<float>(giOut.x);
        out.giRgb[idx * 3U + 1U] = static_cast<float>(giOut.y);
        out.giRgb[idx * 3U + 2U] = static_cast<float>(giOut.z);
      }
    }
  };

  unsigned int threadCount =
      (threads > 0) ? static_cast<unsigned int>(threads) : std::max(1U, std::thread::hardware_concurrency());
  threadCount = std::min(threadCount, static_cast<unsigned int>(std::max(1, totalTiles)));

  if (threadCount <= 1U) {
    for (int t = 0; t < totalTiles; ++t) renderTile(t);
  } else {
    std::atomic<int> nextTile{0};
    std::vector<std::thread> workers;
    workers.reserve(threadCount);
    for (unsigned int i = 0U; i < threadCount; ++i) {
      workers.emplace_back([&]() {
        for (;;) {
          const int t = nextTile.fetch_add(1, std::memory_order_relaxed);
          if (t >= totalTiles) break;
          renderTile(t);
        }
      });
    }
    for (auto& w : workers) w.join();
  }

  double sumY = 0.0;
  for (std::size_t i = 0; i < pixelCount; ++i) {
    if (isPrimaryScoredMask(out.mask[i])) {
      ++out.primaryMaskPixels;
      sumY += luminanceRgb(out.giRgb[i * 3U + 0U], out.giRgb[i * 3U + 1U], out.giRgb[i * 3U + 2U]);
    } else if (pureMetalFlags[i] != 0U) {
      ++out.pureMetalPixels;
    }
  }
  out.meanLuminance = (out.primaryMaskPixels > 0U) ? (sumY / static_cast<double>(out.primaryMaskPixels)) : 0.0;
  outBuffers = std::move(out);
  return true;
}

std::vector<std::int32_t> renderTriangleSurfaceIds(const TriangleBvh& bvh, const TriangleCamera& camera, int width,
                                                   int height) {
  const std::size_t total = static_cast<std::size_t>(width) * static_cast<std::size_t>(height);
  std::vector<std::int32_t> ids(total, -1);
  if (width <= 0 || height <= 0) return ids;
  const double aspect = static_cast<double>(width) / static_cast<double>(height);
  for (int py = 0; py < height; ++py) {
    for (int px = 0; px < width; ++px) {
      const Vec3d dir = camera.generateRay((px + 0.5) / width, (py + 0.5) / height, aspect);
      const double cosFwd = dir.dot(camera.forward);
      if (cosFwd <= 1e-8) continue;
      const TriangleHit hit = bvh.closestHit(camera.eye, dir, camera.nearZ / cosFwd, camera.farZ / cosFwd);
      if (hit.hit()) {
        ids[static_cast<std::size_t>(py) * static_cast<std::size_t>(width) + static_cast<std::size_t>(px)] =
            hit.surfaceId;
      }
    }
  }
  return ids;
}

}  // namespace atlantis::gi_reference
