#include "roma_geometry_oracle.h"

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

}  // namespace atlantis::diffuse_gi_oracle
