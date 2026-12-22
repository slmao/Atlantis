#pragma once

#include <array>
#include <cstdint>
#include <vector>

#include "cornell_scene.h"

namespace atlantis::diffuse_gi_oracle {

struct RomaAxis {
  Vec3 u;
  Vec3 v;
  Vec3 w;
  double du = 0.0;
  double dv = 0.0;
  double dw = 0.0;
};

struct RomaColumn {
  std::array<std::uint32_t, 4> bits{};

  void set(int zIndex) noexcept { bits[zIndex / 32] |= (1u << (zIndex % 32)); }
  [[nodiscard]] int firstHit(int n, int start, int sign) const noexcept;
};

// Bit-packed Base Occupancy Map matching GPU uint32-column layout (z grows with bit index).
class BomGrid {
 public:
  BomGrid(int resolution, const CornellScene& scene);

  [[nodiscard]] int resolution() const noexcept { return n_; }
  [[nodiscard]] double voxelSize() const noexcept { return h_; }
  [[nodiscard]] int wordsPerColumn() const noexcept { return wordsPerColumn_; }
  [[nodiscard]] const std::vector<std::uint32_t>& packedWords() const noexcept { return words_; }
  [[nodiscard]] bool isOccupied(int x, int y, int z) const noexcept;
  [[nodiscard]] bool sample(Vec3 p) const noexcept;
  [[nodiscard]] double dda(Vec3 origin, Vec3 dir) const noexcept;

 private:
  int n_ = 0;
  int wordsPerColumn_ = 0;
  double h_ = 0.0;
  std::vector<std::uint32_t> words_;
};

struct RomaOracleStats {
  int refHits = 0;
  int refMisses = 0;
  int falseNegatives = 0;
  int falsePositives = 0;
  int lateOver2h = 0;
  int earlyOver2h = 0;
  double p50Cm = 0.0;
  double p95Cm = 0.0;
  std::array<std::array<int, kCanonicalSurfaceCount>, kCanonicalSurfaceCount> surfaceConfusion{};

  [[nodiscard]] double fnPct() const noexcept { return refHits > 0 ? 100.0 * falseNegatives / refHits : 0.0; }
  [[nodiscard]] double fpPct() const noexcept { return refMisses > 0 ? 100.0 * falsePositives / refMisses : 0.0; }
  [[nodiscard]] double latePct() const noexcept { return refHits > 0 ? 100.0 * lateOver2h / refHits : 0.0; }
  [[nodiscard]] double earlyPct() const noexcept { return refHits > 0 ? 100.0 * earlyOver2h / refHits : 0.0; }
};

struct RomaOracleReport {
  RomaOracleStats ddaVolume;
  RomaOracleStats roma1zVolume;
  RomaOracleStats roma2zVolume;
  RomaOracleStats roma2zWall15h;
  int freeSpaceProbeCount = 0;
  int wallOriginCount = 0;
};

struct FixedPointAttributionStats {
  int sampleCount = 0;
  double roma16MeanLum = 0.0;
  double dda16MeanLum = 0.0;
  double dda128MeanLum = 0.0;
  double refMeanLum = 0.0;
  double romaVsDda16PosP50 = 0.0;
  double romaVsDda16PosP95 = 0.0;
  double romaVsDda16PosP99 = 0.0;
  double dda16Vs128PosP50 = 0.0;
  double dda16Vs128PosP95 = 0.0;
  double dda16Vs128PosP99 = 0.0;
  double romaVsRefPosP95 = 0.0;
  double dda128VsRefPosP95 = 0.0;
  double stratCos4fMeanLum = 0.0;
  double stratCos4fVs128PosP95 = 0.0;
  double stratCos4fVs128PosP99 = 0.0;
};

[[nodiscard]] bool runBitScanSelfTest() noexcept;
[[nodiscard]] std::vector<RomaAxis> generateStratifiedAxes(int resolution, std::uint32_t seed = 20261220u,
                                                           int phases = 4);
[[nodiscard]] std::vector<std::uint32_t> buildAxisPackedColumns(const BomGrid& grid, const RomaAxis& axis, bool dualZ);
[[nodiscard]] double traceAxisPackedColumns(const std::vector<std::uint32_t>& packedColumns, int n,
                                            const RomaAxis& axis, Vec3 origin, int sign) noexcept;
[[nodiscard]] RomaOracleReport runCornellRomaOracle(const CornellScene& scene, int resolution,
                                                    std::uint32_t seed = 20261220u);
[[nodiscard]] FixedPointAttributionStats runCornellFixedPointAttribution(const CornellScene& scene, int resolution,
                                                                         std::uint32_t seed = 20261220u);

}  // namespace atlantis::diffuse_gi_oracle
