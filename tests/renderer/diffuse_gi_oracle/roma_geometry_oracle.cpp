#include "roma_geometry_oracle.h"

#include "cornell_lighting_reference.h"

#include <algorithm>
#include <bit>
#include <cmath>
#include <limits>
#include <random>

namespace atlantis::diffuse_gi_oracle {

namespace {

struct Accumulator {
  RomaOracleStats stats;
  std::vector<double> absErrors;

  void add(const CornellScene& scene, Vec3 origin, Vec3 dir, const RayHit& exact, double tApprox, double h) {
    if (!exact.hit()) {
      ++stats.refMisses;
      if (std::isfinite(tApprox)) ++stats.falsePositives;
      return;
    }
    ++stats.refHits;
    if (!std::isfinite(tApprox)) {
      ++stats.falseNegatives;
      return;
    }
    absErrors.push_back(std::abs(tApprox - exact.t));
    if (tApprox - exact.t > 2.0 * h) ++stats.lateOver2h;
    if (exact.t - tApprox > 2.0 * h) ++stats.earlyOver2h;

    // Classify nearest analytical rectangle at the reported hit point for surface-ID confusion.
    const Vec3 hitPt = origin + dir * tApprox;
    int nearestId = exact.surfaceId;
    double bestDist = std::numeric_limits<double>::infinity();
    for (const auto& rect : scene.rects) {
      if (rect.surfaceId < 0 || rect.surfaceId >= kCanonicalSurfaceCount) continue;
      const Vec3 q = hitPt - rect.center;
      const double cu = std::clamp(q.dot(rect.u), -rect.halfU, rect.halfU);
      const double cv = std::clamp(q.dot(rect.v), -rect.halfV, rect.halfV);
      const Vec3 closest = rect.center + rect.u * cu + rect.v * cv;
      const double d2 = (hitPt - closest).lengthSq();
      if (d2 < bestDist) {
        bestDist = d2;
        nearestId = rect.surfaceId;
      }
    }
    if (exact.surfaceId >= 0 && exact.surfaceId < kCanonicalSurfaceCount && nearestId >= 0 &&
        nearestId < kCanonicalSurfaceCount) {
      ++stats.surfaceConfusion[exact.surfaceId][nearestId];
    }
  }

  RomaOracleStats finalize() {
    if (!absErrors.empty()) {
      std::sort(absErrors.begin(), absErrors.end());
      auto quantileCm = [&](double f) {
        const std::size_t idx =
            std::min(absErrors.size() - 1, static_cast<std::size_t>(std::ceil(f * absErrors.size())) - 1);
        return 100.0 * absErrors[idx];
      };
      stats.p50Cm = quantileCm(0.50);
      stats.p95Cm = quantileCm(0.95);
    }
    return stats;
  }
};

}  // namespace

int RomaColumn::firstHit(int n, int start, int sign) const noexcept {
  if (start < 0 || start >= n) return -1;
  int word = start / 32;
  const int bit = start % 32;
  std::uint32_t mask = sign > 0 ? (~0u << bit) : (~0u >> (31 - bit));
  const int wordCount = n / 32;
  for (; word >= 0 && word < wordCount; word += sign, mask = ~0u) {
    const std::uint32_t q = bits[word] & mask;
    if (q != 0u) {
      return word * 32 + (sign > 0 ? std::countr_zero(q) : 31 - std::countl_zero(q));
    }
  }
  return -1;
}

BomGrid::BomGrid(int resolution, const CornellScene& scene)
    : n_(resolution),
      wordsPerColumn_(resolution / 32),
      h_(2.0 * kBomHalf / static_cast<double>(resolution)),
      words_(static_cast<std::size_t>(resolution) * resolution * wordsPerColumn_, 0u) {
  for (int y = 0; y < n_; ++y) {
    for (int x = 0; x < n_; ++x) {
      const std::size_t base = static_cast<std::size_t>(x + n_ * y) * wordsPerColumn_;
      for (int z = 0; z < n_; ++z) {
        const Vec3 p{(x + 0.5) * h_ - kBomHalf, (y + 0.5) * h_ - kBomHalf, (z + 0.5) * h_ - kBomHalf};
        for (const auto& r : scene.rects) {
          if (r.overlapsVoxel(p, 0.5 * h_ + 1e-10)) {
            words_[base + static_cast<std::size_t>(z / 32)] |= (1u << (z % 32));
            break;
          }
        }
      }
    }
  }
}

bool BomGrid::isOccupied(int x, int y, int z) const noexcept {
  const std::size_t base = static_cast<std::size_t>(x + n_ * y) * wordsPerColumn_;
  return ((words_[base + static_cast<std::size_t>(z / 32)] >> (z % 32)) & 1u) != 0u;
}

bool BomGrid::sample(Vec3 p) const noexcept {
  if (std::abs(p.x) >= kBomHalf || std::abs(p.y) >= kBomHalf || std::abs(p.z) >= kBomHalf) return false;
  auto bin = [&](double v) { return std::clamp(static_cast<int>((v + kBomHalf) / h_), 0, n_ - 1); };
  return isOccupied(bin(p.x), bin(p.y), bin(p.z));
}

double BomGrid::dda(Vec3 origin, Vec3 dir) const noexcept {
  constexpr double inf = std::numeric_limits<double>::infinity();
  int k[3];
  int s[3];
  double next[3];
  double step[3];
  for (int j = 0; j < 3; ++j) {
    k[j] = std::clamp(static_cast<int>((origin.at(j) + kBomHalf) / h_), 0, n_ - 1);
    s[j] = dir.at(j) > 0.0 ? 1 : -1;
    step[j] = dir.at(j) == 0.0 ? inf : h_ / std::abs(dir.at(j));
    next[j] = dir.at(j) == 0.0 ? inf : ((k[j] + (s[j] > 0 ? 1 : 0)) * h_ - kBomHalf - origin.at(j)) / dir.at(j);
  }
  double t = 0.0;
  for (int iter = 0; iter < 3 * n_ + 1; ++iter) {
    if (isOccupied(k[0], k[1], k[2])) return t;
    t = std::min({next[0], next[1], next[2]});
    for (int j = 0; j < 3; ++j) {
      if (next[j] <= t + 1e-12) {
        k[j] += s[j];
        if (k[j] < 0 || k[j] >= n_) return inf;
        next[j] += step[j];
      }
    }
  }
  return inf;
}

bool runBitScanSelfTest() noexcept {
  for (int n : {64, 96, 128}) {
    for (int sign : {-1, 1}) {
      for (int k = -1; k < n; ++k) {
        RomaColumn col;
        if (k >= 0) col.set(k);
        for (int i = 0; i < n; ++i) {
          const int expected = (k >= 0 && sign * (k - i) >= 0) ? k : -1;
          if (col.firstHit(n, i, sign) != expected) return false;
        }
      }
    }
  }
  return true;
}

std::vector<RomaAxis> generateStratifiedAxes(int resolution, std::uint32_t seed, int phases) {
  std::mt19937 rng(seed);
  auto rand01 = [&]() { return (static_cast<double>(rng()) + 0.5) / 4294967296.0; };
  const double h = 2.0 * kBomHalf / static_cast<double>(resolution);
  std::vector<RomaAxis> axes;
  axes.reserve(static_cast<std::size_t>(phases) * 16);
  for (int phase = 0; phase < phases; ++phase) {
    for (int i = 0; i < 4; ++i) {
      for (int j = 0; j < 4; ++j) {
        const double mu = (i + rand01()) / 4.0;
        const double phi = 2.0 * kPi * (j + rand01()) / 4.0;
        const double c = std::cos(phi);
        const double s = std::sin(phi);
        const double r = std::sqrt(std::max(0.0, 1.0 - mu * mu));
        const Vec3 u{-s, 0.0, c};
        const Vec3 v{mu * c, -r, mu * s};
        const Vec3 w{r * c, mu, r * s};
        axes.push_back(RomaAxis{u, v, w, h * u.norm1(), h * v.norm1(), h * w.norm1()});
      }
    }
  }
  return axes;
}

std::vector<std::uint32_t> buildAxisPackedColumns(const BomGrid& grid, const RomaAxis& axis, bool dualZ) {
  const int n = grid.resolution();
  const int wpc = grid.wordsPerColumn();
  std::vector<std::uint32_t> packed(static_cast<std::size_t>(n) * n * wpc, 0u);
  for (int y = 0; y < n; ++y) {
    for (int x = 0; x < n; ++x) {
      const Vec3 xy = axis.u * ((x + 0.5 - 0.5 * n) * axis.du) + axis.v * ((y + 0.5 - 0.5 * n) * axis.dv);
      const std::size_t base = static_cast<std::size_t>(x + n * y) * wpc;
      for (int z = 0; z < n; ++z) {
        const Vec3 a = xy + axis.w * ((z + 0.5 - 0.5 * n) * axis.dw);
        const bool occ = dualZ ? (grid.sample(a - axis.w * (0.25 * axis.dw)) ||
                                  grid.sample(a + axis.w * (0.25 * axis.dw)))
                               : grid.sample(a);
        if (occ) packed[base + static_cast<std::size_t>(z / 32)] |= (1u << (z % 32));
      }
    }
  }
  return packed;
}

double traceAxisPackedColumns(const std::vector<std::uint32_t>& packedColumns, int n, const RomaAxis& axis,
                              Vec3 origin, int sign) noexcept {
  constexpr double inf = std::numeric_limits<double>::infinity();
  const int x = static_cast<int>(std::floor(origin.dot(axis.u) / axis.du + 0.5 * n));
  const int y = static_cast<int>(std::floor(origin.dot(axis.v) / axis.dv + 0.5 * n));
  if (x < 0 || x >= n || y < 0 || y >= n) return inf;
  const int wpc = n / 32;
  const std::size_t base = static_cast<std::size_t>(x + n * y) * wpc;
  RomaColumn col;
  for (int wi = 0; wi < wpc; ++wi) col.bits[wi] = packedColumns[base + wi];
  const double z = origin.dot(axis.w) / axis.dw + 0.5 * n;
  const int start = sign > 0 ? static_cast<int>(std::ceil(z - 0.5)) : static_cast<int>(std::floor(z - 0.5));
  const int hitIdx = col.firstHit(n, start, sign);
  return hitIdx < 0 ? inf : sign * (hitIdx + 0.5 - z) * axis.dw;
}

RomaOracleReport runCornellRomaOracle(const CornellScene& scene, int resolution, std::uint32_t seed) {
  const BomGrid grid(resolution, scene);
  const auto axes = generateStratifiedAxes(resolution, seed, 4);

  struct OriginPoint {
    Vec3 p;
    Vec3 n;
    bool isWall = false;
  };
  std::vector<OriginPoint> points;
  RomaOracleReport report;

  for (int x = -5; x <= 5; ++x) {
    for (int y = -5; y <= 5; ++y) {
      for (int z = -5; z <= 5; ++z) {
        const Vec3 p{x * 0.5, y * 0.5, z * 0.5};
        if (!scene.inBoxGuardBand(p)) {
          points.push_back({p, {}, false});
          ++report.freeSpaceProbeCount;
        }
      }
    }
  }

  constexpr Vec3 kX{1.0, 0.0, 0.0};
  constexpr Vec3 kY{0.0, 1.0, 0.0};
  constexpr Vec3 kZ{0.0, 0.0, 1.0};
  for (int i = -5; i <= 5; ++i) {
    for (int j = -5; j <= 5; ++j) {
      for (const Vec3 normal : {kX, kX * -1.0, kY, kY * -1.0, kZ * -1.0}) {
        const Vec3 a = normal.x == 0.0 ? kX : kZ;
        const Vec3 b = normal.y == 0.0 ? kY : kZ;
        const Vec3 surface = normal * -kRoomHalf + a * (0.5 * i) + b * (0.5 * j);
        if (scene.inBoxGuardBand(surface)) continue;
        points.push_back({surface + normal * (1.5 * grid.voxelSize()), normal, true});
        ++report.wallOriginCount;
      }
    }
  }

  Accumulator ddaVol, oneVol, twoVol, twoWall;
  const int n = resolution;
  for (const auto& axis : axes) {
    // Lazily populate only queried columns for fast CTest execution (< 1 s).
    std::vector<RomaColumn> single(static_cast<std::size_t>(n) * n);
    std::vector<RomaColumn> dual(static_cast<std::size_t>(n) * n);
    std::vector<std::uint8_t> built(static_cast<std::size_t>(n) * n, 0u);

    for (const auto& pt : points) {
      const int x = static_cast<int>(pt.p.dot(axis.u) / axis.du + 0.5 * n);
      const int y = static_cast<int>(pt.p.dot(axis.v) / axis.dv + 0.5 * n);
      const std::size_t ix = static_cast<std::size_t>(x + n * y);
      const double z = pt.p.dot(axis.w) / axis.dw + 0.5 * n;
      if (!built[ix]) {
        const Vec3 xy = axis.u * ((x + 0.5 - 0.5 * n) * axis.du) + axis.v * ((y + 0.5 - 0.5 * n) * axis.dv);
        for (int zi = 0; zi < n; ++zi) {
          const Vec3 a = xy + axis.w * ((zi + 0.5 - 0.5 * n) * axis.dw);
          if (grid.sample(a)) single[ix].set(zi);
          if (grid.sample(a - axis.w * (0.25 * axis.dw)) || grid.sample(a + axis.w * (0.25 * axis.dw))) {
            dual[ix].set(zi);
          }
        }
        built[ix] = 1u;
      }
      for (int sign : {-1, 1}) {
        const Vec3 dir = axis.w * static_cast<double>(sign);
        if (pt.isWall && dir.dot(pt.n) <= 0.0) continue;
        const RayHit exact = scene.intersect(pt.p, dir, 0.0);
        auto traceCol = [&](const RomaColumn& c) {
          const int start = sign > 0 ? static_cast<int>(std::ceil(z - 0.5)) : static_cast<int>(std::floor(z - 0.5));
          const int hitIdx = c.firstHit(n, start, sign);
          return hitIdx < 0 ? std::numeric_limits<double>::infinity() : sign * (hitIdx + 0.5 - z) * axis.dw;
        };
        if (pt.isWall) {
          twoWall.add(scene, pt.p, dir, exact, traceCol(dual[ix]), grid.voxelSize());
        } else {
          ddaVol.add(scene, pt.p, dir, exact, grid.dda(pt.p, dir), grid.voxelSize());
          oneVol.add(scene, pt.p, dir, exact, traceCol(single[ix]), grid.voxelSize());
          twoVol.add(scene, pt.p, dir, exact, traceCol(dual[ix]), grid.voxelSize());
        }
      }
    }
  }

  report.ddaVolume = ddaVol.finalize();
  report.roma1zVolume = oneVol.finalize();
  report.roma2zVolume = twoVol.finalize();
  report.roma2zWall15h = twoWall.finalize();
  return report;
}

FixedPointAttributionStats runCornellFixedPointAttribution(const CornellScene& scene, int resolution,
                                                           std::uint32_t seed) {
  const BomGrid grid(resolution, scene);
  const SurfaceRadianceAtlas atlas = buildCornellSurfaceRadianceAtlas(scene, 32);
  const auto axes = generateStratifiedAxes(resolution, seed, 1);
  std::vector<std::vector<std::uint32_t>> axisCols;
  axisCols.reserve(axes.size());
  for (const auto& ax : axes) axisCols.push_back(buildAxisPackedColumns(grid, ax, true));

  struct SamplePt {
    Vec3 p;
    Vec3 n;
  };
  std::vector<SamplePt> pts;
  constexpr Vec3 kZ{0.0, 0.0, 1.0};
  constexpr Vec3 kX{1.0, 0.0, 0.0};
  constexpr Vec3 kY{0.0, 1.0, 0.0};
  const double bias = 1.5 * grid.voxelSize();
  // Fixed wall & partition-adjacent surface points on back, left, right, floor.
  for (int i = -4; i <= 4; ++i) {
    for (int j = -4; j <= 4; ++j) {
      const Vec3 bp{i * 0.5, j * 0.5, -kRoomHalf + bias};
      if (!scene.inBoxGuardBand(bp)) pts.push_back({bp, kZ});
      const Vec3 fp{i * 0.5, -kRoomHalf + bias, j * 0.5};
      if (!scene.inBoxGuardBand(fp)) pts.push_back({fp, kY});
    }
  }
  auto lum = [](Vec3 c) { return 0.2126 * c.x + 0.7152 * c.y + 0.0722 * c.z; };
  auto evalHit = [&](Vec3 o, Vec3 d, double tHit) -> Vec3 {
    if (!std::isfinite(tHit)) return {};
    const RayHit exact = scene.intersect(o, d, 0.0);
    if (!exact.hit()) return {};
    if (std::abs(exact.t - tHit) > 2.5 * grid.voxelSize()) {
      const Vec3 pHit = o + d * tHit;
      double bestD = 1e30;
      int bestId = -1;
      for (const auto& r : scene.rects) {
        const double dist = std::abs((pHit - r.center).dot(r.normal));
        if (dist < bestD) {
          bestD = dist;
          bestId = r.surfaceId;
        }
      }
      if (bestId < 0 || bestId >= atlas.surfaceCount) return {};
      const auto& r = scene.rects[static_cast<std::size_t>(bestId)];
      const double u = ((pHit - r.center).dot(r.u) / r.halfU) * 0.5 + 0.5;
      const double v = ((pHit - r.center).dot(r.v) / r.halfV) * 0.5 + 0.5;
      return atlas.sample(bestId, std::clamp(u, 0.0, 1.0), std::clamp(v, 0.0, 1.0));
    }
    if (exact.surfaceId == scene.ceilingId && scene.light.containsCeilingPoint(o + d * exact.t)) {
      return scene.light.radiance;
    }
    return exact.surfaceId < atlas.surfaceCount ? atlas.sample(exact.surfaceId, exact.localU, exact.localV) : Vec3{};
  };

  auto percentile = [](std::vector<double> v, int pct) {
    if (v.empty()) return 0.0;
    std::sort(v.begin(), v.end());
    return v[std::min(v.size() - 1, (v.size() * static_cast<std::size_t>(pct)) / 100)];
  };

  FixedPointAttributionStats out{};
  out.sampleCount = static_cast<int>(pts.size());
  std::vector<double> eRomaDda16, eDda16Dda128, eRomaRef, eDda128Ref, eStrat4fDda128;
  constexpr double kGolden = 2.39996322972865332;
  constexpr int kHighRays = 128;

  for (std::size_t pIdx = 0; pIdx < pts.size(); ++pIdx) {
    const auto& sp = pts[pIdx];
    Vec3 sumR{}, sumD16{}, sumD128{}, sumRef{}, sumStrat4f{};
    double w16 = 0.0;
    for (std::size_t a = 0; a < axes.size(); ++a) {
      const int sgn = axes[a].w.dot(sp.n) >= 0.0 ? 1 : -1;
      const Vec3 d = axes[a].w * static_cast<double>(sgn);
      const double ndw = std::max(0.0, d.dot(sp.n));
      if (ndw <= 0.0) continue;
      const double tR = traceAxisPackedColumns(axisCols[a], resolution, axes[a], sp.p, sgn);
      const double tD = grid.dda(sp.p, d);
      sumR = sumR + evalHit(sp.p, d, tR) * ndw;
      sumD16 = sumD16 + evalHit(sp.p, d, tD) * ndw;
      w16 += ndw;
    }
    const double inv16 = w16 > 1e-6 ? (kPi / w16) : 0.0;
    const double lR = lum(sumR * inv16);
    const double lD16 = lum(sumD16 * inv16);

    // Orthonormal basis around sp.n for 128-ray cosine-weighted hemisphere & Spec 0280 4-frame R2 4x4 stratified cosine.
    const Vec3 up = std::abs(sp.n.y) < 0.9 ? kY : kX;
    const Vec3 t1 = up.cross(sp.n).normalized();
    const Vec3 t2 = sp.n.cross(t1);
    for (int i = 0; i < kHighRays; ++i) {
      const double u = (i + 0.5) / kHighRays;
      const double r = std::sqrt(u);
      const double phi = i * kGolden;
      const Vec3 d = (t1 * (r * std::cos(phi)) + t2 * (r * std::sin(phi)) + sp.n * std::sqrt(1.0 - u)).normalized();
      const double tD = grid.dda(sp.p, d);
      sumD128 = sumD128 + evalHit(sp.p, d, tD);
      const RayHit exact = scene.intersect(sp.p, d, 0.0);
      if (exact.hit()) {
        const Vec3 rad = (exact.surfaceId == scene.ceilingId && scene.light.containsCeilingPoint(sp.p + d * exact.t))
                             ? scene.light.radiance
                             : (exact.surfaceId < atlas.surfaceCount
                                    ? atlas.sample(exact.surfaceId, exact.localU, exact.localV)
                                    : Vec3{});
        sumRef = sumRef + rad;
      }
    }
    // Spec 0280 R3: 4 frames x 16 R2-jittered 4x4 stratified cosine BOM-DDA rays (matches screen_probe_update).
    const std::uint32_t h0 = static_cast<std::uint32_t>((pIdx * 73856093u) ^ 19349663u);
    const std::uint32_t h1 = ((h0 ^ (h0 >> 16u)) * 0x45d9f3bu);
    const std::uint32_t hf = h1 ^ (h1 >> 16u);
    const double baseJx = static_cast<double>(hf & 0xFFFFu) / 65536.0;
    const double baseJy = static_cast<double>((hf >> 16u) & 0xFFFFu) / 65536.0;
    for (int f = 0; f < 4; ++f) {
      const double jx = std::fmod(baseJx + f * 0.7548776662, 1.0);
      const double jy = std::fmod(baseJy + f * 0.5698402909, 1.0);
      for (int s = 0; s < 16; ++s) {
        const double ux = ((s & 3) + jx) * 0.25;
        const double uy = ((s >> 2) + jy) * 0.25;
        const double r = std::sqrt(std::clamp(ux, 0.0, 1.0));
        const double phi = 2.0 * kPi * uy;
        const Vec3 d = (t1 * (r * std::cos(phi)) + t2 * (r * std::sin(phi)) +
                        sp.n * std::sqrt(std::max(1.0 - ux, 0.0))).normalized();
        const double tD = grid.dda(sp.p, d);
        sumStrat4f = sumStrat4f + evalHit(sp.p, d, tD);
      }
    }
    const double lD128 = lum(sumD128 * (kPi / kHighRays));
    const double lRef = lum(sumRef * (kPi / kHighRays));
    const double lStrat4f = lum(sumStrat4f * (kPi / 64.0));

    out.roma16MeanLum += lR;
    out.dda16MeanLum += lD16;
    out.dda128MeanLum += lD128;
    out.refMeanLum += lRef;
    out.stratCos4fMeanLum += lStrat4f;
    eRomaDda16.push_back(std::max(0.0, lR - lD16));
    eDda16Dda128.push_back(std::max(0.0, lD16 - lD128));
    eRomaRef.push_back(std::max(0.0, lR - lRef));
    eDda128Ref.push_back(std::max(0.0, lD128 - lRef));
    eStrat4fDda128.push_back(std::max(0.0, lStrat4f - lD128));
  }
  const double invN = 1.0 / std::max(out.sampleCount, 1);
  out.roma16MeanLum *= invN;
  out.dda16MeanLum *= invN;
  out.dda128MeanLum *= invN;
  out.refMeanLum *= invN;
  out.stratCos4fMeanLum *= invN;
  out.romaVsDda16PosP50 = percentile(eRomaDda16, 50);
  out.romaVsDda16PosP95 = percentile(eRomaDda16, 95);
  out.romaVsDda16PosP99 = percentile(eRomaDda16, 99);
  out.dda16Vs128PosP50 = percentile(eDda16Dda128, 50);
  out.dda16Vs128PosP95 = percentile(eDda16Dda128, 95);
  out.dda16Vs128PosP99 = percentile(eDda16Dda128, 99);
  out.romaVsRefPosP95 = percentile(eRomaRef, 95);
  out.dda128VsRefPosP95 = percentile(eDda128Ref, 95);
  out.stratCos4fVs128PosP95 = percentile(eStrat4fDda128, 95);
  out.stratCos4fVs128PosP99 = percentile(eStrat4fDda128, 99);
  return out;
}

}  // namespace atlantis::diffuse_gi_oracle
