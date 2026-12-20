#include "cornell_scene.h"

#include <algorithm>

namespace atlantis::diffuse_gi_oracle {

double CornellRect::intersect(Vec3 origin, Vec3 dir, double* outU, double* outV) const noexcept {
  const double dn = dir.dot(normal);
  if (std::abs(dn) < 1e-12) return std::numeric_limits<double>::infinity();
  const double t = (center - origin).dot(normal) / dn;
  if (t <= 0.0) return std::numeric_limits<double>::infinity();
  const Vec3 q = origin + dir * t - center;
  const double qu = q.dot(u);
  const double qv = q.dot(v);
  if (std::abs(qu) > halfU || std::abs(qv) > halfV) return std::numeric_limits<double>::infinity();
  if (outU) *outU = 0.5 + qu / (2.0 * halfU);
  if (outV) *outV = 0.5 + qv / (2.0 * halfV);
  return t;
}

bool CornellRect::overlapsVoxel(Vec3 voxelCenter, double voxelHalf) const noexcept {
  const Vec3 q = voxelCenter - center;
  if (std::abs(q.dot(normal)) > voxelHalf * normal.norm1() ||
      std::abs(q.dot(u)) > halfU + voxelHalf * u.norm1() ||
      std::abs(q.dot(v)) > halfV + voxelHalf * v.norm1()) {
    return false;
  }
  for (int i = 0; i < 3; ++i) {
    if (std::abs(q.at(i)) > voxelHalf + halfU * std::abs(u.at(i)) + halfV * std::abs(v.at(i))) {
      return false;
    }
  }
  return true;
}

bool CornellBox::paddedInside(Vec3 p, double pad) const noexcept {
  const Vec3 q = p - center();
  return std::abs(q.dot(u())) < 0.825 + pad && std::abs(q.dot(v())) < 0.825 + pad &&
         std::abs(q.y) < 0.5 * height + pad;
}

bool CornellAreaLight::containsCeilingPoint(Vec3 p, double eps) const noexcept {
  if (std::abs(p.y - kRoomHalf) > eps && std::abs(p.y - center.y) > eps) return false;
  const Vec3 q = p - center;
  return std::abs(q.dot(u)) <= halfU + 1e-6 && std::abs(q.dot(v)) <= halfV + 1e-6;
}

Vec3 CornellCamera::generateRay(double u, double v, double aspect) const noexcept {
  const Vec3 forward = (target - eye).normalized();
  const Vec3 right = forward.cross(up).normalized();
  const Vec3 camUp = right.cross(forward).normalized();
  const double tanHalfY = std::tan(0.5 * fovYRad);
  const double ndcX = 2.0 * u - 1.0;
  const double ndcY = 1.0 - 2.0 * v;
  return (forward + right * (ndcX * aspect * tanHalfY) + camUp * (ndcY * tanHalfY)).normalized();
}

std::array<float, 16> CornellCamera::viewMatrix() const noexcept {
  const Vec3 f = (target - eye).normalized();
  const Vec3 r = f.cross(up).normalized();
  const Vec3 u = r.cross(f);
  return {
      static_cast<float>(r.x),  static_cast<float>(u.x),  static_cast<float>(-f.x), 0.0f,
      static_cast<float>(r.y),  static_cast<float>(u.y),  static_cast<float>(-f.y), 0.0f,
      static_cast<float>(r.z),  static_cast<float>(u.z),  static_cast<float>(-f.z), 0.0f,
      static_cast<float>(-r.dot(eye)), static_cast<float>(-u.dot(eye)), static_cast<float>(f.dot(eye)), 1.0f,
  };
}

std::array<float, 16> CornellCamera::projectionMatrix(double aspect) const noexcept {
  const double f = 1.0 / std::tan(0.5 * fovYRad);
  const double rangeInv = 1.0 / (farZ - nearZ);
  return {
      static_cast<float>(f / aspect), 0.0f, 0.0f, 0.0f,
      0.0f, static_cast<float>(-f), 0.0f, 0.0f,
      0.0f, 0.0f, static_cast<float>(-farZ * rangeInv), -1.0f,
      0.0f, 0.0f, static_cast<float>(-farZ * nearZ * rangeInv), 0.0f,
  };
}

RayHit CornellScene::intersect(Vec3 origin, Vec3 dir, double tMin) const noexcept {
  RayHit best;
  for (const auto& rect : rects) {
    double lu = 0.0;
    double lv = 0.0;
    const double t = rect.intersect(origin, dir, &lu, &lv);
    if (t > tMin && t < best.t) {
      best = RayHit{t, rect.surfaceId, lu, lv};
    }
  }
  return best;
}

bool CornellScene::occluded(Vec3 origin, Vec3 dir, double maxT) const noexcept {
  for (const auto& rect : rects) {
    const double t = rect.intersect(origin, dir);
    if (t > 1e-4 && t < maxT - 1e-4) return true;
  }
  return false;
}

bool CornellScene::inBoxGuardBand(Vec3 p, double pad) const noexcept {
  return boxes[0].paddedInside(p, pad) || boxes[1].paddedInside(p, pad);
}

CornellScene makeCanonicalCornellScene(double thinPartitionThickness) {
  CornellScene scene;
  scene.boxes = {{{-0.98, 0.86, 3.30, 15.0 * kPi / 180.0}, {1.0, -0.98, 1.65, -18.0 * kPi / 180.0}}};

  constexpr Vec3 kX{1.0, 0.0, 0.0};
  constexpr Vec3 kY{0.0, 1.0, 0.0};
  constexpr Vec3 kZ{0.0, 0.0, 1.0};
  constexpr Vec3 kWhite{0.73, 0.73, 0.73};
  constexpr Vec3 kRed{0.65, 0.05, 0.05};
  constexpr Vec3 kGreen{0.12, 0.45, 0.10};

  int nextId = 0;
  auto addRect = [&](Vec3 c, Vec3 u, Vec3 v, Vec3 n, double hu, double hv, Vec3 albedo) -> int {
    const int id = nextId++;
    scene.rects.push_back(CornellRect{c, u, v, n, hu, hv, albedo, id});
    return id;
  };

  scene.backWallId = addRect(kZ * kRoomHalf, kX, kY, kZ * -1.0, kRoomHalf, kRoomHalf, kWhite);
  scene.redWallId = addRect(kX * -kRoomHalf, kZ, kY, kX, kRoomHalf, kRoomHalf, kRed);
  scene.greenWallId = addRect(kX * kRoomHalf, kZ, kY, kX * -1.0, kRoomHalf, kRoomHalf, kGreen);
  scene.floorId = addRect(kY * -kRoomHalf, kX, kZ, kY, kRoomHalf, kRoomHalf, kWhite);
  scene.ceilingId = addRect(kY * kRoomHalf, kX, kZ, kY * -1.0, kRoomHalf, kRoomHalf, kWhite);

  for (int bi = 0; bi < 2; ++bi) {
    const auto& b = scene.boxes[bi];
    const Vec3 u = b.u();
    const Vec3 v = b.v();
    const Vec3 c = b.center();
    const int negU = addRect(c + u * -0.825, v, kY, u * -1.0, 0.825, 0.5 * b.height, kWhite);
    const int posU = addRect(c + u * 0.825, v, kY, u, 0.825, 0.5 * b.height, kWhite);
    addRect(c + v * -0.825, u, kY, v * -1.0, 0.825, 0.5 * b.height, kWhite);
    addRect(c + v * 0.825, u, kY, v, 0.825, 0.5 * b.height, kWhite);
    addRect(c + kY * (-0.5 * b.height), u, v, kY * -1.0, 0.825, 0.825, kWhite);
    addRect(c + kY * (0.5 * b.height), u, v, kY, 0.825, 0.825, kWhite);
    if (bi == 0) {
      scene.tallBoxRedFacingId = negU;
      scene.tallBoxGreenFacingId = posU;
    } else {
      scene.shortBoxGreenFacingId = posU;
    }
  }

  if (thinPartitionThickness > 0.0) {
    const double ht = 0.5 * thinPartitionThickness;
    const Vec3 pc{0.0, -kRoomHalf + 1.0, -0.05};
    addRect(pc + kZ * -ht, kX, kY, kZ * -1.0, 0.60, 1.0, kWhite);
    addRect(pc + kZ * ht, kX, kY, kZ, 0.60, 1.0, kWhite);
    addRect(pc + kX * -0.60, kZ, kY, kX * -1.0, ht, 1.0, kWhite);
    addRect(pc + kX * 0.60, kZ, kY, kX, ht, 1.0, kWhite);
    addRect(pc + kY * -1.0, kX, kZ, kY * -1.0, 0.60, ht, kWhite);
    addRect(pc + kY * 1.0, kX, kZ, kY, 0.60, ht, kWhite);
  }

  scene.camFront = CornellCamera{
      .eye = {0.0, 0.0, -9.6},
      .target = {0.0, 0.0, 0.0},
      .up = {0.0, 1.0, 0.0},
      .fovYRad = 40.0 * kPi / 180.0,
  };
  // Positioned near the red wall looking diagonally toward +X/+Z so the red wall stays
  // strictly outside the frustum while the tall box's red-facing side fills the view.
  scene.camOffscreenRed = CornellCamera{
      .eye = {-2.45, -0.75, -1.55},
      .target = {-1.15, -1.05, 0.85},
      .up = {0.0, 1.0, 0.0},
      .fovYRad = 36.0 * kPi / 180.0,
  };
  return scene;
}

}  // namespace atlantis::diffuse_gi_oracle
