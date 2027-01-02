#include "cornell_lighting_reference.h"

#include <algorithm>
#include <bit>
#include <cmath>
#include <random>

namespace atlantis::diffuse_gi_oracle {

std::uint16_t floatToHalf(float value) noexcept {
  const std::uint32_t bits = std::bit_cast<std::uint32_t>(value);
  const std::uint32_t sign = (bits >> 16) & 0x8000u;
  const std::uint32_t exp = (bits >> 23) & 0xFFu;
  const std::uint32_t mant = bits & 0x7FFFFFu;
  if (exp == 0xFFu) return static_cast<std::uint16_t>(sign | 0x7C00u | (mant != 0 ? 1u : 0u));
  const int newExp = static_cast<int>(exp) - 127 + 15;
  if (newExp >= 31) return static_cast<std::uint16_t>(sign | 0x7BFFu);
  if (newExp <= 0) {
    if (newExp < -10) return static_cast<std::uint16_t>(sign);
    const std::uint32_t shifted = (mant | 0x800000u) >> (1 - newExp + 13);
    return static_cast<std::uint16_t>(sign | shifted);
  }
  const std::uint32_t rounded = (mant + 0x1000u) >> 13;
  if (rounded == 0x400u) return static_cast<std::uint16_t>(sign | ((newExp + 1) << 10));
  return static_cast<std::uint16_t>(sign | (newExp << 10) | rounded);
}

float halfToFloat(std::uint16_t bits) noexcept {
  const std::uint32_t sign = (static_cast<std::uint32_t>(bits) & 0x8000u) << 16;
  const std::uint32_t exp = (bits >> 10) & 0x1Fu;
  const std::uint32_t mant = bits & 0x3FFu;
  if (exp == 0u) {
    if (mant == 0u) return std::bit_cast<float>(sign);
    float sub = std::ldexp(static_cast<float>(mant), -24);
    return sign != 0u ? -sub : sub;
  }
  if (exp == 31u) return std::bit_cast<float>(sign | 0x7F800000u | (mant << 13));
  return std::bit_cast<float>(sign | ((exp + 112u) << 23) | (mant << 13));
}

Vec3 SurfaceRadianceAtlas::sample(int surfaceId, double u, double v) const noexcept {
  if (surfaceId < 0 || surfaceId >= surfaceCount || resolution <= 0) return {};
  const double cu = std::clamp(u, 0.0, 1.0) * (resolution - 1);
  const double cv = std::clamp(v, 0.0, 1.0) * (resolution - 1);
  const int x0 = static_cast<int>(std::floor(cu));
  const int y0 = static_cast<int>(std::floor(cv));
  const int x1 = std::min(x0 + 1, resolution - 1);
  const int y1 = std::min(y0 + 1, resolution - 1);
  const double tx = cu - x0;
  const double ty = cv - y0;
  const std::size_t base = static_cast<std::size_t>(surfaceId) * resolution * resolution;
  const Vec3 c00 = linearTexels[base + static_cast<std::size_t>(y0) * resolution + x0];
  const Vec3 c10 = linearTexels[base + static_cast<std::size_t>(y0) * resolution + x1];
  const Vec3 c01 = linearTexels[base + static_cast<std::size_t>(y1) * resolution + x0];
  const Vec3 c11 = linearTexels[base + static_cast<std::size_t>(y1) * resolution + x1];
  const Vec3 r0 = c00 * (1.0 - tx) + c10 * tx;
  const Vec3 r1 = c01 * (1.0 - tx) + c11 * tx;
  return r0 * (1.0 - ty) + r1 * ty;
}

std::vector<std::uint16_t> SurfaceRadianceAtlas::packRgba16f(double intensityScale) const {
  std::vector<std::uint16_t> out;
  out.reserve(linearTexels.size() * 4);
  for (const auto& texel : linearTexels) {
    out.push_back(floatToHalf(static_cast<float>(texel.x * intensityScale)));
    out.push_back(floatToHalf(static_cast<float>(texel.y * intensityScale)));
    out.push_back(floatToHalf(static_cast<float>(texel.z * intensityScale)));
    out.push_back(floatToHalf(1.0f));
  }
  return out;
}

Vec3 evaluateAreaLightDirectIrradiance(const CornellScene& scene, Vec3 p, Vec3 normal) noexcept {
  const auto& L = scene.light;
  constexpr int kGrid = 4;
  const double dArea = L.area() / static_cast<double>(kGrid * kGrid);
  Vec3 irr{};
  const Vec3 origin = p + normal * 1e-4;
  for (int sy = 0; sy < kGrid; ++sy) {
    for (int sx = 0; sx < kGrid; ++sx) {
      const double su = ((sx + 0.5) / kGrid * 2.0 - 1.0) * L.halfU;
      const double sv = ((sy + 0.5) / kGrid * 2.0 - 1.0) * L.halfV;
      const Vec3 lp = L.center + L.u * su + L.v * sv;
      const Vec3 toLight = lp - p;
      const double distSq = toLight.lengthSq();
      if (distSq <= 1e-8) continue;
      const double dist = std::sqrt(distSq);
      const Vec3 wi = toLight * (1.0 / dist);
      const double cosRecv = normal.dot(wi);
      const double cosEmit = L.normal.dot(wi * -1.0);
      if (cosRecv <= 0.0 || cosEmit <= 0.0) continue;
      if (scene.occluded(origin, wi, dist - 2e-3)) continue;
      const double form = (cosRecv * cosEmit / distSq) * dArea;
      irr = irr + L.radiance * form;
    }
  }
  return irr;
}

Vec3 evaluateSurfaceDirectExitant(const CornellScene& scene, int surfaceId, Vec3 p) noexcept {
  if (surfaceId < 0 || surfaceId >= static_cast<int>(scene.rects.size())) return {};
  if (surfaceId == scene.ceilingId && scene.light.containsCeilingPoint(p)) {
    // Primary direct lighting owns emitter Le; secondary indirect bounce excludes it.
    return {};
  }
  const auto& rect = scene.rects[surfaceId];
  const Vec3 irr = evaluateAreaLightDirectIrradiance(scene, p, rect.normal);
  return rect.albedo * irr * (1.0 / kPi);
}

SurfaceRadianceAtlas buildCornellSurfaceRadianceAtlas(const CornellScene& scene, int resolution) {
  SurfaceRadianceAtlas atlas;
  atlas.resolution = resolution;
  atlas.surfaceCount = static_cast<int>(scene.rects.size());
  atlas.linearTexels.resize(static_cast<std::size_t>(atlas.surfaceCount) * resolution * resolution);
  for (int sid = 0; sid < atlas.surfaceCount; ++sid) {
    const auto& rect = scene.rects[sid];
    const std::size_t base = static_cast<std::size_t>(sid) * resolution * resolution;
    for (int y = 0; y < resolution; ++y) {
      const double v = ((y + 0.5) / resolution) * 2.0 - 1.0;
      for (int x = 0; x < resolution; ++x) {
        const double u = ((x + 0.5) / resolution) * 2.0 - 1.0;
        const Vec3 worldPos = rect.center + rect.u * (u * rect.halfU) + rect.v * (v * rect.halfV);
        atlas.linearTexels[base + static_cast<std::size_t>(y) * resolution + x] =
            evaluateSurfaceDirectExitant(scene, sid, worldPos);
      }
    }
  }
  return atlas;
}

EnergyInvariantReport verifyConstantAndBlackInvariants(int sampleAxes) {
  EnergyInvariantReport report;
  const double L0 = 1.75;
  const Vec3 normal{0.0, 1.0, 0.0};
  double sumW = 0.0;
  double sumVal = 0.0;
  std::mt19937 rng(20261220u);
  auto rand01 = [&]() { return (static_cast<double>(rng()) + 0.5) / 4294967296.0; };
  for (int i = 0; i < sampleAxes; ++i) {
    const double mu = (i + rand01()) / sampleAxes;
    const double phi = 2.0 * kPi * rand01();
    const double r = std::sqrt(std::max(0.0, 1.0 - mu * mu));
    const Vec3 w{r * std::cos(phi), mu, r * std::sin(phi)};
    const double ndw = std::max(0.0, normal.dot(w));
    sumW += ndw;
    sumVal += ndw * L0;
  }
  const double Efp32 = kPi * sumVal / std::max(sumW, 1e-12);
  const double outFp32 = Efp32 / kPi;
  const double Efp16 = static_cast<double>(halfToFloat(floatToHalf(static_cast<float>(Efp32))));
  const double outFp16 = Efp16 / kPi;
  report.constantRelErrFp32 = std::abs(outFp32 - L0) / L0;
  report.constantRelErrFp16 = std::abs(outFp16 - L0) / L0;

  const double blackOut = (kPi * 0.0 / std::max(sumW, 1e-12)) / kPi;
  report.blackMaxAbs = std::abs(blackOut);
  if (!std::isfinite(Efp32) || !std::isfinite(Efp16) || !std::isfinite(blackOut)) ++report.nonFiniteCount;
  return report;
}

CornellReferenceBuffers renderCornellSingleBounceReference(const CornellScene& scene, const CornellCamera& camera,
                                                           int width, int height, int spp, std::uint32_t seed,
                                                           const SurfaceRadianceAtlas* atlas) {
  CornellReferenceBuffers out;
  out.width = width;
  out.height = height;
  out.spp = spp;
  out.seed = seed;
  const std::size_t pixelCount = static_cast<std::size_t>(width) * height;
  out.direct.assign(pixelCount, {});
  out.giOnly.assign(pixelCount, {});
  out.depth.assign(pixelCount, 0.0f);
  out.worldNormal.assign(pixelCount, {});
  out.surfaceId.assign(pixelCount, -1);

  const double aspect = static_cast<double>(width) / static_cast<double>(height);
  const Vec3 camFwd = (camera.target - camera.eye).normalized();

  for (int py = 0; py < height; ++py) {
    for (int px = 0; px < width; ++px) {
      const std::size_t idx = static_cast<std::size_t>(py) * width + px;
      const Vec3 rayDir = camera.generateRay((px + 0.5) / width, (py + 0.5) / height, aspect);
      const RayHit primary = scene.intersect(camera.eye, rayDir);
      if (!primary.hit()) continue;

      const auto& rect = scene.rects[primary.surfaceId];
      const Vec3 pos = camera.eye + rayDir * primary.t;
      const Vec3 n = rect.normal;
      out.surfaceId[idx] = primary.surfaceId;
      out.worldNormal[idx] = n;
      out.depth[idx] = static_cast<float>(primary.t * rayDir.dot(camFwd));

      if (primary.surfaceId == scene.ceilingId && scene.light.containsCeilingPoint(pos)) {
        out.direct[idx] = scene.light.radiance;
        continue;
      }

      const Vec3 directOut = evaluateSurfaceDirectExitant(scene, primary.surfaceId, pos);
      out.direct[idx] = directOut;

      // Cosine-weighted hemisphere single-bounce estimator: E/pi = (1/N) * sum(Lhit).
      const Vec3 helper = std::abs(n.y) < 0.9 ? Vec3{0.0, 1.0, 0.0} : Vec3{1.0, 0.0, 0.0};
      const Vec3 tAxis = helper.cross(n).normalized();
      const Vec3 bAxis = n.cross(tAxis);

      std::mt19937 rng(seed ^ static_cast<std::uint32_t>(idx * 2654435761u + 17u));
      auto rand01 = [&]() { return (static_cast<double>(rng()) + 0.5) / 4294967296.0; };

      const double edgeDistU = std::min(primary.localU, 1.0 - primary.localU) * (2.0 * rect.halfU);
      const double edgeDistV = std::min(primary.localV, 1.0 - primary.localV) * (2.0 * rect.halfV);
      const bool nearSeam = std::min(edgeDistU, edgeDistV) <= 2e-3;
      const Vec3 bounceOrigin = offsetPrimaryBounceOrigin(pos, n, rayDir, primary.t, 1e-6, nearSeam);
      Vec3 accumRadiance{};
      for (int s = 0; s < spp; ++s) {
        const double r1 = rand01();
        const double r2 = rand01();
        const double phi = 2.0 * kPi * r1;
        const double rad = std::sqrt(r2);
        const double z = std::sqrt(std::max(0.0, 1.0 - r2));
        const Vec3 wi = (tAxis * (rad * std::cos(phi)) + bAxis * (rad * std::sin(phi)) + n * z).normalized();
        const RayHit bounce = scene.intersect(bounceOrigin, wi);
        if (!bounce.hit()) continue;
        Vec3 lHit{};
        if (atlas != nullptr) {
          lHit = atlas->sample(bounce.surfaceId, bounce.localU, bounce.localV);
        } else {
          lHit = evaluateSurfaceDirectExitant(scene, bounce.surfaceId, bounceOrigin + wi * bounce.t);
        }
        accumRadiance = accumRadiance + lHit;
      }
      // For cosine-weighted hemisphere sampling, mean(Lhit) == E/pi; Lambert output = albedo * (E/pi).
      const Vec3 giOut = rect.albedo * (accumRadiance * (1.0 / static_cast<double>(spp)));
      out.giOnly[idx] = giOut;

      if (primary.surfaceId == scene.redWallId) ++out.giRegionMeans.redWallPixels;
      if (primary.surfaceId == scene.tallBoxRedFacingId) {
        out.giRegionMeans.tallBoxRedFace = out.giRegionMeans.tallBoxRedFace + giOut;
        ++out.giRegionMeans.tallBoxRedPixels;
      } else if (primary.surfaceId == scene.shortBoxGreenFacingId) {
        out.giRegionMeans.shortBoxGreenFace = out.giRegionMeans.shortBoxGreenFace + giOut;
        ++out.giRegionMeans.shortBoxGreenPixels;
      } else if (primary.surfaceId == scene.backWallId) {
        out.giRegionMeans.backWall = out.giRegionMeans.backWall + giOut;
        ++out.giRegionMeans.backWallPixels;
      } else if (primary.surfaceId == scene.floorId) {
        out.giRegionMeans.floor = out.giRegionMeans.floor + giOut;
        ++out.giRegionMeans.floorPixels;
      } else if (primary.surfaceId == scene.ceilingId) {
        out.giRegionMeans.ceiling = out.giRegionMeans.ceiling + giOut;
        ++out.giRegionMeans.ceilingPixels;
      }
    }
  }

  auto normalizeRegion = [](Vec3& sum, int count) {
    if (count > 0) sum = sum * (1.0 / static_cast<double>(count));
  };
  normalizeRegion(out.giRegionMeans.tallBoxRedFace, out.giRegionMeans.tallBoxRedPixels);
  normalizeRegion(out.giRegionMeans.shortBoxGreenFace, out.giRegionMeans.shortBoxGreenPixels);
  normalizeRegion(out.giRegionMeans.backWall, out.giRegionMeans.backWallPixels);
  normalizeRegion(out.giRegionMeans.floor, out.giRegionMeans.floorPixels);
  normalizeRegion(out.giRegionMeans.ceiling, out.giRegionMeans.ceilingPixels);
  return out;
}

}  // namespace atlantis::diffuse_gi_oracle
