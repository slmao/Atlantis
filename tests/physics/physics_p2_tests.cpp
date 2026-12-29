#include <atlantis/physics/physics_world.h>

#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include <array>
#include <cmath>
#include <cstdint>
#include <limits>
#include <vector>

// Spec 0350 P2 T7a: native complex shapes (ConvexHull, simplified TriangleMesh, HeightField, StaticCompound),
// LocalCenter (Entity Origin vs COM), shape scaling validation, .aphysshape cache invalidation, and CPU debug lines.

namespace {

using namespace atlantis::physics;

PhysicsGuid makeGuid(std::uint8_t tag) noexcept {
  PhysicsGuid g{};
  g.bytes[0] = 0x35u;
  g.bytes[15] = tag;
  return g;
}

PhysicsCommandV3 makeStaticFloor(std::uint8_t tag, float topY = 0.0f) {
  PhysicsCommandV3 cmd{};
  cmd.kind = PhysicsCommandKind::CreateBody;
  cmd.entity = {makeGuid(tag), 1u};
  cmd.motionType = MotionType::Static;
  cmd.shapeKind = ShapeKind::Box;
  cmd.position = {0.0f, topY - 1.0f, 0.0f};
  cmd.shapeParams = {50.0f, 1.0f, 50.0f};
  return cmd;
}

std::vector<float> makeCubeVertices(float halfExtent) {
  const float h = halfExtent;
  return {
      -h, -h, -h,  +h, -h, -h,  +h, +h, -h,  -h, +h, -h,
      -h, -h, +h,  +h, -h, +h,  +h, +h, +h,  -h, +h, +h,
  };
}

// Subdivided horizontal slab mesh (NxN grid of quads at y = 0) to verify TriangleMesh & simplification.
void makeGridPlaneMesh(int subdiv, float halfSize, std::vector<float>& outVerts, std::vector<std::uint32_t>& outIdx) {
  outVerts.clear();
  outIdx.clear();
  const int stride = subdiv + 1;
  for (int z = 0; z <= subdiv; ++z) {
    const float fz = -halfSize + (2.0f * halfSize * static_cast<float>(z)) / static_cast<float>(subdiv);
    for (int x = 0; x <= subdiv; ++x) {
      const float fx = -halfSize + (2.0f * halfSize * static_cast<float>(x)) / static_cast<float>(subdiv);
      outVerts.push_back(fx);
      outVerts.push_back(0.0f);
      outVerts.push_back(fz);
    }
  }
  for (int z = 0; z < subdiv; ++z) {
    for (int x = 0; x < subdiv; ++x) {
      const std::uint32_t i00 = static_cast<std::uint32_t>(z * stride + x);
      const std::uint32_t i10 = i00 + 1u;
      const std::uint32_t i01 = i00 + static_cast<std::uint32_t>(stride);
      const std::uint32_t i11 = i01 + 1u;
      outIdx.insert(outIdx.end(), {i00, i01, i10, i10, i01, i11});
    }
  }
}

}  // namespace

TEST_CASE("P2 T7a: ConvexHull deterministic cook, cache invalidation & dynamic simulation", "[physics][p2][t7a]") {
  REQUIRE(isPhysicsBackendAvailable());
  REQUIRE(physicsShapeCacheFingerprint() != 0u);

  const std::vector<float> cubeVerts = makeCubeVertices(0.5f);
  ShapeCookDesc desc{};
  desc.kind = ShapeKind::ConvexHull;
  desc.verticesXyz = cubeVerts;
  desc.convexHullMaxError = 0.02f;
  desc.sourceContentSha256[0] = 0xABu;
  desc.configSha256[31] = 0xCDu;

  auto blob1 = cookShapeToBlob(desc);
  REQUIRE(blob1.isOk());
  auto blob2 = cookShapeToBlob(desc);
  REQUIRE(blob2.isOk());
  REQUIRE(blob1.value() == blob2.value());

  auto info = inspectShapeBlob(blob1.value());
  REQUIRE(info.isOk());
  CHECK(info.value().schemaVersion == 1u);
  CHECK(info.value().joltFingerprint == physicsShapeCacheFingerprint());
  CHECK(info.value().shapeKind == ShapeKind::ConvexHull);
  CHECK(info.value().isDynamicCompatible);
  CHECK(info.value().sourceContentSha256[0] == 0xABu);
  CHECK(info.value().configSha256[31] == 0xCDu);

  // Cache invalidation: stale fingerprint, wrong schema version, corrupt payload, truncated blob.
  {
    auto staleFp = blob1.value();
    staleFp[16] ^= 0x01u;
    auto r = inspectShapeBlob(staleFp);
    REQUIRE(r.isErr());
    CHECK(r.error().code == PhysicsErrorCode::Refused);
  }
  {
    auto badVer = blob1.value();
    badVer[8] = 99u;
    auto r = inspectShapeBlob(badVer);
    REQUIRE(r.isErr());
    CHECK(r.error().code == PhysicsErrorCode::Refused);
  }
  {
    auto corrupt = blob1.value();
    corrupt.back() ^= 0xFFu;
    auto r = inspectShapeBlob(corrupt);
    REQUIRE(r.isErr());
    CHECK(r.error().code == PhysicsErrorCode::InvalidArgument);
  }
  {
    auto truncated = blob1.value();
    truncated.pop_back();
    auto r = inspectShapeBlob(truncated);
    REQUIRE(r.isErr());
    CHECK(r.error().code == PhysicsErrorCode::InvalidArgument);
  }

  auto worldRes = PhysicsWorld::create({});
  REQUIRE(worldRes.isOk());
  PhysicsWorld& world = *worldRes.value();

  auto shapeRes = world.createShapeFromBlob(blob1.value());
  REQUIRE(shapeRes.isOk());
  const ShapeHandle hullHandle = shapeRes.value();

  PhysicsCommandV3 hullCmd{};
  hullCmd.kind = PhysicsCommandKind::CreateBody;
  hullCmd.entity = {makeGuid(1u), 1u};
  hullCmd.motionType = MotionType::Dynamic;
  hullCmd.shapeKind = ShapeKind::ConvexHull;
  hullCmd.shapeHandle = hullHandle;
  hullCmd.position = {0.0f, 3.0f, 0.0f};
  hullCmd.mass = 2.0f;

  std::array<PhysicsCommandV3, 2> cmds = {makeStaticFloor(2u, 0.0f), hullCmd};
  std::array<BodyHandle, 2> handles{};
  REQUIRE(world.applyCommandsV3(cmds, handles).isOk());

  // Destroying the ShapeHandle after body creation keeps existing body simulating (ShapeRefC ref-counted).
  REQUIRE(world.destroyShape(hullHandle).isOk());
  CHECK(world.destroyShape(hullHandle).isErr());

  // Creating a new body with the destroyed ShapeHandle fails with NotFound.
  std::uint32_t failedIdx = 99u;
  auto badCreate = world.applyCommandsV3(std::span<const PhysicsCommandV3>(&hullCmd, 1u), {}, &failedIdx);
  REQUIRE(badCreate.isErr());
  CHECK(badCreate.error().code == PhysicsErrorCode::NotFound);
  CHECK(failedIdx == 0u);

  for (std::uint64_t t = 1u; t <= 240u; ++t) {
    REQUIRE(world.step(1.0f / 60.0f, t).isOk());
  }
  auto com = world.getBodyCenterOfMass(handles[1]);
  REQUIRE(com.isOk());
  CHECK(com.value()[1] == Catch::Approx(0.5f).margin(0.03f));
}

TEST_CASE("P2 T7a: Simplified StaticTriangleMesh & HeightField are Static-only and support Dynamic balls",
          "[physics][p2][t7a]") {
  auto worldRes = PhysicsWorld::create({});
  REQUIRE(worldRes.isOk());
  PhysicsWorld& world = *worldRes.value();

  // 1. Subdivided static TriangleMesh (with simplification ratio 0.5).
  std::vector<float> verts;
  std::vector<std::uint32_t> indices;
  makeGridPlaneMesh(8, 10.0f, verts, indices);

  ShapeCookDesc meshDesc{};
  meshDesc.kind = ShapeKind::TriangleMesh;
  meshDesc.verticesXyz = verts;
  meshDesc.indices = indices;
  meshDesc.simplifyTargetRatio = 0.5f;
  auto meshBlob = cookShapeToBlob(meshDesc);
  REQUIRE(meshBlob.isOk());
  auto meshInfo = inspectShapeBlob(meshBlob.value());
  REQUIRE(meshInfo.isOk());
  CHECK(!meshInfo.value().isDynamicCompatible);

  auto meshShapeRes = world.createShapeFromBlob(meshBlob.value());
  REQUIRE(meshShapeRes.isOk());

  // TriangleMesh on Dynamic body must be refused.
  PhysicsCommandV3 badDynMesh{};
  badDynMesh.kind = PhysicsCommandKind::CreateBody;
  badDynMesh.entity = {makeGuid(10u), 1u};
  badDynMesh.motionType = MotionType::Dynamic;
  badDynMesh.shapeKind = ShapeKind::TriangleMesh;
  badDynMesh.shapeHandle = meshShapeRes.value();
  auto dynReject = world.applyCommandsV3(std::span<const PhysicsCommandV3>(&badDynMesh, 1u));
  REQUIRE(dynReject.isErr());
  CHECK(dynReject.error().code == PhysicsErrorCode::Refused);

  // 2. HeightField 8x8 flat terrace at y = 2.0 (centered around x=30, z=0).
  constexpr std::uint32_t kSamples = 8u;
  std::vector<float> heights(kSamples * kSamples, 1.0f);
  ShapeCookDesc hfDesc{};
  hfDesc.kind = ShapeKind::HeightField;
  hfDesc.heightSamples = heights;
  hfDesc.heightOffset = {-7.0f, 0.0f, -7.0f};
  hfDesc.heightScale = {2.0f, 2.0f, 2.0f};  // y = 0 + 2 * 1.0 = 2.0
  hfDesc.heightSampleCount = kSamples;
  hfDesc.heightBlockSize = 2u;
  auto hfBlob = cookShapeToBlob(hfDesc);
  REQUIRE(hfBlob.isOk());
  auto hfInfo = inspectShapeBlob(hfBlob.value());
  REQUIRE(hfInfo.isOk());
  CHECK(!hfInfo.value().isDynamicCompatible);

  auto hfShapeRes = world.createShapeFromBlob(hfBlob.value());
  REQUIRE(hfShapeRes.isOk());

  // HeightField on Kinematic body must be refused.
  PhysicsCommandV3 badKinHf{};
  badKinHf.kind = PhysicsCommandKind::CreateBody;
  badKinHf.entity = {makeGuid(11u), 1u};
  badKinHf.motionType = MotionType::Kinematic;
  badKinHf.shapeKind = ShapeKind::HeightField;
  badKinHf.shapeHandle = hfShapeRes.value();
  REQUIRE(world.applyCommandsV3(std::span<const PhysicsCommandV3>(&badKinHf, 1u)).isErr());

  // Spawn Static TriangleMesh at (0,0,0), Static HeightField at (30,0,0), and two Dynamic spheres above each.
  PhysicsCommandV3 staticMesh{};
  staticMesh.kind = PhysicsCommandKind::CreateBody;
  staticMesh.entity = {makeGuid(12u), 1u};
  staticMesh.motionType = MotionType::Static;
  staticMesh.shapeKind = ShapeKind::TriangleMesh;
  staticMesh.shapeHandle = meshShapeRes.value();

  PhysicsCommandV3 staticHf{};
  staticHf.kind = PhysicsCommandKind::CreateBody;
  staticHf.entity = {makeGuid(13u), 1u};
  staticHf.motionType = MotionType::Static;
  staticHf.shapeKind = ShapeKind::HeightField;
  staticHf.shapeHandle = hfShapeRes.value();
  staticHf.position = {30.0f, 0.0f, 0.0f};

  PhysicsCommandV3 ballMesh{};
  ballMesh.kind = PhysicsCommandKind::CreateBody;
  ballMesh.entity = {makeGuid(14u), 1u};
  ballMesh.motionType = MotionType::Dynamic;
  ballMesh.shapeKind = ShapeKind::Sphere;
  ballMesh.shapeParams = {0.5f, 0.0f, 0.0f};
  ballMesh.position = {0.0f, 3.0f, 0.0f};

  PhysicsCommandV3 ballHf = ballMesh;
  ballHf.entity = {makeGuid(15u), 1u};
  ballHf.position = {30.0f, 5.0f, 0.0f};

  std::array<PhysicsCommandV3, 4> cmds = {staticMesh, staticHf, ballMesh, ballHf};
  std::array<BodyHandle, 4> handles{};
  REQUIRE(world.applyCommandsV3(cmds, handles).isOk());

  for (std::uint64_t t = 1u; t <= 240u; ++t) {
    REQUIRE(world.step(1.0f / 60.0f, t).isOk());
  }

  auto comMeshBall = world.getBodyCenterOfMass(handles[2]);
  auto comHfBall = world.getBodyCenterOfMass(handles[3]);
  REQUIRE(comMeshBall.isOk());
  REQUIRE(comHfBall.isOk());
  CHECK(comMeshBall.value()[1] == Catch::Approx(0.5f).margin(0.03f));
  CHECK(comHfBall.value()[1] == Catch::Approx(2.5f).margin(0.03f));
}

TEST_CASE("P2 T7a: LocalCenter (Origin vs COM), positive shape scaling, and StaticCompound", "[physics][p2][t7a]") {
  auto worldRes = PhysicsWorld::create({});
  REQUIRE(worldRes.isOk());
  PhysicsWorld& world = *worldRes.value();

  // 1. LocalCenter separates Entity Origin from COM: box halfExtent 0.5 shifted +1.0 along Y.
  PhysicsCommandV3 offsetBox{};
  offsetBox.kind = PhysicsCommandKind::CreateBody;
  offsetBox.entity = {makeGuid(20u), 1u};
  offsetBox.motionType = MotionType::Dynamic;
  offsetBox.shapeKind = ShapeKind::Box;
  offsetBox.shapeParams = {0.5f, 0.5f, 0.5f};
  offsetBox.localCenter = {0.0f, 1.0f, 0.0f};
  offsetBox.position = {0.0f, 3.0f, 0.0f};

  // 2. Non-uniformly scaled Static Box at x=10: halfExtents=(0.5,0.5,0.5) * scale=(4,2,1) -> halfX=2.0, halfY=1.0.
  PhysicsCommandV3 scaledBox{};
  scaledBox.kind = PhysicsCommandKind::CreateBody;
  scaledBox.entity = {makeGuid(21u), 1u};
  scaledBox.motionType = MotionType::Static;
  scaledBox.shapeKind = ShapeKind::Box;
  scaledBox.shapeParams = {0.5f, 0.5f, 0.5f};
  scaledBox.scale = {4.0f, 2.0f, 1.0f};
  scaledBox.position = {10.0f, 1.0f, 0.0f};

  // 3. Uniformly scaled Sphere (2,2,2) succeeds; non-uniform Sphere/Capsule & negative/zero scale rejected.
  PhysicsCommandV3 scaledSphere{};
  scaledSphere.kind = PhysicsCommandKind::CreateBody;
  scaledSphere.entity = {makeGuid(22u), 1u};
  scaledSphere.motionType = MotionType::Static;
  scaledSphere.shapeKind = ShapeKind::Sphere;
  scaledSphere.shapeParams = {0.5f, 0.0f, 0.0f};
  scaledSphere.scale = {2.0f, 2.0f, 2.0f};
  scaledSphere.position = {20.0f, 1.0f, 0.0f};

  std::array<PhysicsCommandV3, 4> setup = {makeStaticFloor(19u, 0.0f), offsetBox, scaledBox, scaledSphere};
  std::array<BodyHandle, 4> handles{};
  REQUIRE(world.applyCommandsV3(setup, handles).isOk());

  // Before stepping: Origin is (0, 3, 0) while COM is (0, 4, 0).
  auto initialCom = world.getBodyCenterOfMass(handles[1]);
  REQUIRE(initialCom.isOk());
  CHECK(initialCom.value()[1] == Catch::Approx(4.0f).margin(1e-3f));

  // Verify invalid scale rejections (non-uniform Sphere, non-uniform Capsule, zero scale, negative scale).
  {
    PhysicsCommandV3 bad = scaledSphere;
    bad.entity = {makeGuid(23u), 1u};
    bad.scale = {2.0f, 1.0f, 1.0f};
    CHECK(world.applyCommandsV3(std::span<const PhysicsCommandV3>(&bad, 1u)).isErr());

    bad.shapeKind = ShapeKind::Capsule;
    bad.shapeParams = {0.3f, 0.5f, 0.0f};
    CHECK(world.applyCommandsV3(std::span<const PhysicsCommandV3>(&bad, 1u)).isErr());

    bad.shapeKind = ShapeKind::Box;
    bad.scale = {-1.0f, 1.0f, 1.0f};
    CHECK(world.applyCommandsV3(std::span<const PhysicsCommandV3>(&bad, 1u)).isErr());

    bad.scale = {0.0f, 1.0f, 1.0f};
    CHECK(world.applyCommandsV3(std::span<const PhysicsCommandV3>(&bad, 1u)).isErr());
  }

  // Raycast confirms scaledBox reaches x=12.0 (10 + 0.5*4) and scaledSphere reaches x=21.0 (20 + 0.5*2).
  PhysicsQuery rayScaledBox{};
  rayScaledBox.kind = PhysicsQueryKind::Raycast;
  rayScaledBox.origin = {15.0f, 1.0f, 0.0f};
  rayScaledBox.direction = {-1.0f, 0.0f, 0.0f};
  rayScaledBox.maxDistance = 10.0f;
  rayScaledBox.flags = toMask(PhysicsQueryFlags::ClosestOnly);

  PhysicsQuery rayScaledSphere = rayScaledBox;
  rayScaledSphere.origin = {25.0f, 1.0f, 0.0f};

  std::array<PhysicsQuery, 2> qs = {rayScaledBox, rayScaledSphere};
  std::array<PhysicsQueryHit, 4> hits{};
  std::array<PhysicsQueryRange, 2> ranges{};
  auto qRes = world.queryBatch(qs, hits, ranges);
  REQUIRE(qRes.isOk());
  REQUIRE(ranges[0].count == 1u);
  CHECK(hits[ranges[0].offset].distance == Catch::Approx(3.0f).margin(0.02f));  // 15 -> 12
  REQUIRE(ranges[1].count == 1u);
  CHECK(hits[ranges[1].offset].distance == Catch::Approx(4.0f).margin(0.02f));  // 25 -> 21

  // Step until offsetBox settles: COM settles at y = +0.5, Entity Origin settles at y = -0.5!
  std::array<BodyState, 8> changes{};
  float lastOriginY = 3.0f;
  for (std::uint64_t t = 1u; t <= 240u; ++t) {
    REQUIRE(world.step(1.0f / 60.0f, t).isOk());
    auto cRes = world.readChanges(changes);
    REQUIRE(cRes.isOk());
    for (std::uint32_t k = 0; k < cRes.value(); ++k) {
      if (changes[k].handle == handles[1]) lastOriginY = changes[k].position[1];
    }
  }
  auto settledCom = world.getBodyCenterOfMass(handles[1]);
  REQUIRE(settledCom.isOk());
  CHECK(settledCom.value()[1] == Catch::Approx(0.5f).margin(0.03f));
  CHECK(lastOriginY == Catch::Approx(-0.5f).margin(0.03f));

  // 4. Dynamic StaticCompound (Box + Sphere sub-shapes) + CPU debug wireframe extraction.
  std::array<SubShapeCookDesc, 2> subs{};
  subs[0].kind = ShapeKind::Box;
  subs[0].subColliderId = 101u;
  subs[0].localPosition = {0.0f, 0.0f, 0.0f};
  subs[0].shapeParams = {0.5f, 0.25f, 0.5f};
  subs[1].kind = ShapeKind::Sphere;
  subs[1].subColliderId = 102u;
  subs[1].localPosition = {0.0f, 0.75f, 0.0f};
  subs[1].shapeParams = {0.25f, 0.0f, 0.0f};

  ShapeCookDesc compDesc{};
  compDesc.kind = ShapeKind::Compound;
  compDesc.compoundChildren = subs;
  auto compBlob = cookShapeToBlob(compDesc);
  REQUIRE(compBlob.isOk());
  auto compShapeRes = world.createShapeFromBlob(compBlob.value());
  REQUIRE(compShapeRes.isOk());

  PhysicsCommandV3 compCmd{};
  compCmd.kind = PhysicsCommandKind::CreateBody;
  compCmd.entity = {makeGuid(25u), 1u};
  compCmd.motionType = MotionType::Dynamic;
  compCmd.shapeKind = ShapeKind::Compound;
  compCmd.shapeHandle = compShapeRes.value();
  compCmd.position = {-5.0f, 3.0f, 0.0f};
  REQUIRE(world.applyCommandsV3(std::span<const PhysicsCommandV3>(&compCmd, 1u)).isOk());

  // Verify CPU debug segment extraction: BufferTooSmall reread + deterministic segment count.
  DebugDrawOptions dbgOpts{};
  dbgOpts.flags = toMask(DebugDrawFlags::Default) | toMask(DebugDrawFlags::CenterOfMass);
  std::uint32_t required = 0u;
  std::array<DebugLineSegment, 4> tiny{};
  auto smallRes = world.extractDebugSegments(dbgOpts, tiny, &required);
  REQUIRE(smallRes.isErr());
  CHECK(smallRes.error().code == PhysicsErrorCode::BufferTooSmall);
  REQUIRE(required > 20u);

  std::vector<DebugLineSegment> segs1(required);
  std::vector<DebugLineSegment> segs2(required);
  auto full1 = world.extractDebugSegments(dbgOpts, segs1, &required);
  auto full2 = world.extractDebugSegments(dbgOpts, segs2, &required);
  REQUIRE(full1.isOk());
  REQUIRE(full2.isOk());
  REQUIRE(full1.value() == full2.value());
  for (std::uint32_t i = 0; i < full1.value(); ++i) {
    CHECK(segs1[i].a == segs2[i].a);
    CHECK(segs1[i].b == segs2[i].b);
    CHECK(segs1[i].color == segs2[i].color);
  }
}
