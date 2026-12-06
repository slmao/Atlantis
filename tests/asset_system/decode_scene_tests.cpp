#include <atlantis/asset_system/decode_scene.h>

#include <atlantis/asset_system/asset_id.h>
#include <atlantis/asset_system/cook_scene.h>
#include <atlantis/asset_system/logical_path.h>
#include <atlantis/asset_system/scene_artifact.h>
#include <atlantis/asset_system/scene_metadata.h>
#include <atlantis/asset_system/scene_types.h>

#include <catch2/catch_test_macros.hpp>

#include <array>
#include <atomic>
#include <bit>
#include <cmath>
#include <filesystem>
#include <fstream>
#include <limits>
#include <random>
#include <sstream>
#include <string>
#include <utility>
#include <vector>

#include <atlantis/asset_system/asset_guid.h>
#include <string_view>

namespace {

// Plan 0047 M3: a deterministic, non-nil test identity per logical path, so
// a test's cross-references (scene -> mesh, material -> texture) agree.
[[nodiscard]] atlantis::asset_system::AssetGuid testAssetGuid(std::string_view key) {
  return atlantis::asset_system::deriveAssetGuid(
      atlantis::asset_system::parseAssetGuid("00470047-0047-4047-8047-004700470047").value(), key);
}

// Plan 0047 P9: distinct, non-nil EntityGuids for an artifact encoded
// directly, one per node, stable across runs.
[[nodiscard]] std::vector<atlantis::asset_system::EntityGuid> testEntityGuids(std::size_t count) {
  std::vector<atlantis::asset_system::EntityGuid> guids;
  for (std::size_t i = 0; i < count; ++i) {
    guids.push_back(atlantis::asset_system::deriveEntityGuid(
        atlantis::asset_system::parseAssetGuid("00470047-0047-4047-8047-004700470047").value(),
        "node/" + std::to_string(i + 1)));
  }
  return guids;
}

}  // namespace
using namespace atlantis::asset_system;

namespace {

namespace fs = std::filesystem;

// Per-process tag: catch_discover_tests runs each TEST_CASE in its own
// process under ctest -j, and the counter below restarts at 0 in each.
const std::string gProcessTag = std::to_string(std::random_device{}());
std::atomic<int> gScratchCounter{0};

struct TempDirGuard {
  fs::path path;
  explicit TempDirGuard(const std::string& label)
      : path(fs::temp_directory_path() / "atlantis_decode_scene_tests" /
              (label + "_" + gProcessTag + "_" + std::to_string(gScratchCounter.fetch_add(1)))) {
    fs::create_directories(path);
  }
  ~TempDirGuard() {
    std::error_code ec;
    fs::remove_all(path, ec);
  }
  TempDirGuard(const TempDirGuard&) = delete;
  TempDirGuard& operator=(const TempDirGuard&) = delete;
};

void writeFile(const fs::path& path, const std::string& content) {
  fs::create_directories(path.parent_path());
  std::ofstream out(path, std::ios::binary | std::ios::trunc);
  out << content;
}

// A hand-built, always-structurally-plausible two-node scene, encoded
// directly via encodeSceneArtifact() -- bypassing cookScene() and its
// own validation entirely, matching V9/V28's own "decode-time-injected"
// and "bypassing the cooker entirely" language. Node 0: a Renderable,
// no parent. Node 1: a Camera, parent = node 0, active camera.
[[nodiscard]] std::vector<ValidatedSceneNode> makeTwoNodes() {
  ValidatedSceneNode node0;
  node0.transform = {1.0f, 2.0f, 3.0f, 0.1f, 0.2f, 0.3f, 1.0f, 1.0f, 1.0f};
  node0.renderable = DecodedRenderable{0x0102030405060708ULL};

  ValidatedSceneNode node1;
  node1.transform = {4.0f, 5.0f, 6.0f, 0.0f, 0.0f, 0.0f, 1.0f, 1.0f, 1.0f};
  node1.camera = DecodedCamera{1.0472f, 0.1f, 100.0f};

  return {node0, node1};
}

constexpr std::string_view kValidTwoNodeTextSource =
    "atlantis_scene_source_version: 7\n"
    "node_count: 2\n"
    "active_camera: 2\n"
    "node: node_id=1 guid=e68122c6-1bb2-8f1f-b185-358f58780b05 parent=none position=1.0 2.0 3.0 rotation=0.1 0.2 0.3 scale=1.0 1.0 1.0 "
    "mesh=d27e38e4-1121-88bf-817e-97f8b83724a5\n"
    "node: node_id=2 guid=e68122c6-18b2-8f1f-b185-358f58780754 parent=1 position=4.0 5.0 6.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 "
    "camera_fov_y=1.0472 camera_near_z=0.1 camera_far_z=100.0\n";

}  // namespace

// ---------------------------------------------------------------------
// V8: full round-trip through cookScene() + decodeScene(), every field.
// ---------------------------------------------------------------------

namespace {

void putCodecU32(std::vector<std::byte>& bytes, std::size_t offset, std::uint32_t value) {
  for (unsigned i = 0; i < 4; ++i) bytes[offset + i] = static_cast<std::byte>((value >> (8 * i)) & 0xffU);
}

void checkCodecRefusal(const std::vector<std::byte>& bytes, SceneArtifactDecodeError expected) {
  const auto artifact = decodeSceneArtifact(bytes);
  REQUIRE(artifact.isErr());
  CHECK(artifact.error() == expected);
  CookedScene cooked{bytes, serializeSceneMetadata({testAssetGuid("codec"), kSceneArtifactSchemaVersion,
                                                   static_cast<std::uint32_t>((bytes.size() - kSceneArtifactHeaderSizeBytes) /
                                                                              kSceneArtifactNodeRecordSizeBytes)})};
  const auto memory = decodeScene(cooked);
  REQUIRE(memory.isErr());
  CHECK(memory.error() == expected);
  TempDirGuard dir("codec_refusal");
  const auto artifactPath = dir.path / "scene.ascene";
  const auto metadataPath = dir.path / "scene.ascene.meta.txt";
  {
    std::ofstream out(artifactPath, std::ios::binary);
    out.write(reinterpret_cast<const char*>(bytes.data()), static_cast<std::streamsize>(bytes.size()));
    REQUIRE(out.good());
  }
  const auto missingMetadata = decodeScene(artifactPath.string(), metadataPath.string());
  REQUIRE(missingMetadata.isErr());
  CHECK(missingMetadata.error() == SceneArtifactDecodeError::MetadataUnreadable);
  writeFile(metadataPath, cooked.metadataText);
  const auto file = decodeScene(artifactPath.string(), metadataPath.string());
  REQUIRE(file.isErr());
  CHECK(file.error() == expected);
  cooked.metadataText = "invalid metadata";
  const auto badMetadata = decodeScene(cooked);
  REQUIRE(badMetadata.isErr());
  CHECK(badMetadata.error() == expected);
}

void checkCodecAcceptance(const std::vector<std::byte>& bytes) {
  CHECK(decodeSceneArtifact(bytes).isOk());
  const CookedScene cooked{bytes, serializeSceneMetadata({testAssetGuid("codec"), kSceneArtifactSchemaVersion, 1})};
  CHECK(decodeScene(cooked).isOk());
}

}  // namespace

TEST_CASE("codec 0074 rejects all conflicting component combinations and preserves single components",
          "[asset_system][scene][codec0074]") {
  for (unsigned mask = 0; mask < 8; ++mask) {
    INFO("component mask " << mask);
    ValidatedSceneNode node;
    if ((mask & 1U) != 0) node.camera = DecodedCamera{1.0f, 0.1f, 10.0f};
    if ((mask & 2U) != 0) node.renderable = DecodedRenderable{123, 456};
    if ((mask & 4U) != 0) node.light = DecodedLight{DecodedLightKind::Point, 1, 1, 1, 1, 1};
    auto bytes = encodeSceneArtifact({node}, {std::nullopt}, std::nullopt, testEntityGuids(1));
    // All nonzero flag values still mean present; inactive slots remain ignored.
    for (const auto& [bit, offset] : std::array<std::pair<unsigned, std::size_t>, 3>{{{1, 36}, {2, 92}, {4, 116}}}) {
      if ((mask & bit) != 0) putCodecU32(bytes, kSceneArtifactHeaderSizeBytes + offset, 7);
    }
    if ((mask & 2U) != 0) putCodecU32(bytes, kSceneArtifactHeaderSizeBytes + 104, 9);
    if (std::popcount(mask) > 1) {
      checkCodecRefusal(bytes, SceneArtifactDecodeError::ConflictingComponents);
    } else {
      const auto decoded = decodeSceneArtifact(bytes);
      REQUIRE(decoded.isOk());
      CHECK(decoded.value().nodes[0].camera.has_value() == node.camera.has_value());
      CHECK(decoded.value().nodes[0].renderable.has_value() == node.renderable.has_value());
      CHECK(decoded.value().nodes[0].light.has_value() == node.light.has_value());
      checkCodecAcceptance(bytes);
    }
  }
}

TEST_CASE("codec 0074 checks only active asset keys without catalog resolution", "[asset_system][scene][codec0074]") {
  for (const auto& renderable : std::array<DecodedRenderable, 5>{{{0, std::nullopt}, {0, 0}, {0, 456},
                                                               {123, 0}, {123, 456}}}) {
    ValidatedSceneNode node;
    node.renderable = renderable;
    const auto bytes = encodeSceneArtifact({node}, {std::nullopt}, std::nullopt, testEntityGuids(1));
    if (renderable.meshAsset == 0 || (renderable.materialAsset && *renderable.materialAsset == 0)) {
      checkCodecRefusal(bytes, SceneArtifactDecodeError::ZeroAssetReference);
    } else {
      checkCodecAcceptance(bytes);
    }
  }
  ValidatedSceneNode node;
  node.renderable = DecodedRenderable{123, std::nullopt};
  auto bytes = encodeSceneArtifact({node}, {std::nullopt}, std::nullopt, testEntityGuids(1));
  checkCodecAcceptance(bytes);  // absent material key zero
  putCodecU32(bytes, kSceneArtifactHeaderSizeBytes + 108, 999);  // absent material's unused slot
  checkCodecAcceptance(bytes);
  putCodecU32(bytes, kSceneArtifactHeaderSizeBytes + 92, 0);
  checkCodecAcceptance(bytes);  // absent Renderable ignores both key slots
  putCodecU32(bytes, kSceneArtifactHeaderSizeBytes + 104, 3);
  checkCodecRefusal(bytes, SceneArtifactDecodeError::MaterialWithoutRenderable);
}

TEST_CASE("codec 0074 preserves existing errors and orders new defects by node then exclusivity",
          "[asset_system][scene][codec0074]") {
  auto nodes = makeTwoNodes();
  nodes[0].renderable->meshAsset = 0;
  nodes[1].renderable = DecodedRenderable{0, std::nullopt};
  auto bytes = encodeSceneArtifact(nodes, {std::nullopt, std::nullopt}, 1, testEntityGuids(2));
  checkCodecRefusal(bytes, SceneArtifactDecodeError::ZeroAssetReference);  // first node wins
  nodes[0].camera = DecodedCamera{1, 0.1f, 10};
  bytes = encodeSceneArtifact(nodes, {std::nullopt, std::nullopt}, 1, testEntityGuids(2));
  checkCodecRefusal(bytes, SceneArtifactDecodeError::ConflictingComponents);  // same node
  const auto validBytes = bytes;
  putCodecU32(bytes, kSceneArtifactHeaderSizeBytes + kSceneArtifactNodeRecordSizeBytes, 0x7fc00000U);
  checkCodecRefusal(bytes, SceneArtifactDecodeError::NonFiniteValue);  // later node, old check
  bytes = validBytes;
  putCodecU32(bytes, 16, 2);
  checkCodecRefusal(bytes, SceneArtifactDecodeError::OutOfRangeActiveCameraIndex);  // last old phase
  bytes = validBytes;
  putCodecU32(bytes, kSceneArtifactHeaderSizeBytes + 144, 1);
  putCodecU32(bytes, kSceneArtifactHeaderSizeBytes + 148, 0);
  checkCodecRefusal(bytes, SceneArtifactDecodeError::CyclicParent);
}

TEST_CASE("codec 0074 appends decoder errors without renumbering existing outcomes", "[asset_system][scene][codec0074]") {
  const std::array oldErrors = {SceneArtifactDecodeError::ArtifactUnreadable, SceneArtifactDecodeError::MetadataUnreadable,
      SceneArtifactDecodeError::TooSmallForHeader, SceneArtifactDecodeError::BadMagic,
      SceneArtifactDecodeError::UnknownSchemaVersion, SceneArtifactDecodeError::InconsistentOffsets,
      SceneArtifactDecodeError::SizeMismatch, SceneArtifactDecodeError::EmptyScene,
      SceneArtifactDecodeError::NodeCountOutOfRange, SceneArtifactDecodeError::OutOfRangeParentIndex,
      SceneArtifactDecodeError::CyclicParent, SceneArtifactDecodeError::OutOfRangeActiveCameraIndex,
      SceneArtifactDecodeError::ActiveCameraMissingCamera, SceneArtifactDecodeError::NonFiniteValue,
      SceneArtifactDecodeError::MetadataParseFailed, SceneArtifactDecodeError::MetadataArtifactMismatch,
      SceneArtifactDecodeError::MaterialWithoutRenderable, SceneArtifactDecodeError::NilEntityGuid,
      SceneArtifactDecodeError::DuplicateEntityGuid, SceneArtifactDecodeError::TooManyLights};
  for (std::size_t i = 0; i < oldErrors.size(); ++i) CHECK(static_cast<std::size_t>(oldErrors[i]) == i);
  CHECK(static_cast<int>(SceneArtifactDecodeError::ConflictingComponents) == 20);
  CHECK(static_cast<int>(SceneArtifactDecodeError::ZeroAssetReference) == 21);
}

TEST_CASE("decodeScene reproduces every field cookScene() encoded (V8)", "[asset_system][scene]") {
  TempDirGuard dir("roundtrip");
  const fs::path sourcePath = dir.path / "scene.scene.txt";
  const fs::path artifactPath = dir.path / "scene.ascene";
  const fs::path metadataPath = dir.path / "scene.ascene.meta.txt";
  writeFile(sourcePath, std::string(kValidTwoNodeTextSource));

  REQUIRE(cookScene(sourcePath.string(), testAssetGuid("scene"), artifactPath.string(), metadataPath.string()).isOk());

  const auto result = decodeScene(artifactPath.string(), metadataPath.string());
  REQUIRE(result.isOk());
  const ValidatedSceneData& scene = result.value();

  REQUIRE(scene.nodeCount() == 2);

  CHECK(scene.node(0).transform.positionX == 1.0f);
  CHECK(scene.node(0).transform.positionY == 2.0f);
  CHECK(scene.node(0).transform.positionZ == 3.0f);
  CHECK(scene.node(0).transform.eulerXRadians == 0.1f);
  CHECK(scene.node(0).transform.eulerYRadians == 0.2f);
  CHECK(scene.node(0).transform.eulerZRadians == 0.3f);
  CHECK(scene.node(0).transform.scaleX == 1.0f);
  CHECK_FALSE(scene.node(0).camera.has_value());
  REQUIRE(scene.node(0).renderable.has_value());
  CHECK(scene.node(0).renderable->meshAsset == assetKey(testAssetGuid("meshes/minimal_cube.mesh.txt")));
  CHECK_FALSE(scene.parentOf(0).has_value());

  CHECK(scene.node(1).transform.positionX == 4.0f);
  CHECK(scene.node(1).transform.positionY == 5.0f);
  CHECK(scene.node(1).transform.positionZ == 6.0f);
  REQUIRE(scene.node(1).camera.has_value());
  CHECK(scene.node(1).camera->fovYRadians == 1.0472f);
  CHECK(scene.node(1).camera->nearZ == 0.1f);
  CHECK(scene.node(1).camera->farZ == 100.0f);
  CHECK_FALSE(scene.node(1).renderable.has_value());
  REQUIRE(scene.parentOf(1).has_value());
  CHECK(*scene.parentOf(1) == 0);

  REQUIRE(scene.activeCameraIndex().has_value());
  CHECK(*scene.activeCameraIndex() == 1);
}

// ---------------------------------------------------------------------
// V9: every SceneArtifactDecodeError condition, individually triggered.
// ---------------------------------------------------------------------

TEST_CASE("decodeSceneArtifact rejects a buffer too small for the header", "[asset_system][scene]") {
  const std::vector<std::byte> tooSmall(10, std::byte{0});
  const auto result = decodeSceneArtifact(tooSmall);
  REQUIRE(result.isErr());
  CHECK(result.error() == SceneArtifactDecodeError::TooSmallForHeader);
}

TEST_CASE("decodeSceneArtifact rejects a bad magic", "[asset_system][scene]") {
  auto bytes = encodeSceneArtifact(makeTwoNodes(), {std::nullopt, 0}, 1, testEntityGuids(2));
  bytes[0] = std::byte{0x00};
  const auto result = decodeSceneArtifact(bytes);
  REQUIRE(result.isErr());
  CHECK(result.error() == SceneArtifactDecodeError::BadMagic);
}

TEST_CASE("decodeSceneArtifact rejects an unknown schema version", "[asset_system][scene]") {
  // Plan 0047: this literal must name a value still genuinely
  // unrecognized now that version 7 is the real, accepted version -- 8
  // here (the Plan 0044/0043/0031/0020/0019 precedent).
  auto bytes = encodeSceneArtifact(makeTwoNodes(), {std::nullopt, 0}, 1, testEntityGuids(2));
  bytes[4] = std::byte{0x08};  // schema_version's low byte, offset 4
  const auto result = decodeSceneArtifact(bytes);
  REQUIRE(result.isErr());
  CHECK(result.error() == SceneArtifactDecodeError::UnknownSchemaVersion);
}

TEST_CASE("decodeSceneArtifact rejects the superseded schema version 1 outright", "[asset_system][scene]") {
  // Plan 0018 Section P7 / Spec 0018 D5: version 1 is rejected outright
  // once the material slot (version 2) exists -- no dual-version reader.
  // Unchanged by Plan 0019/Plan 0031: version 1 stays rejected under
  // version 4's own check exactly as it was under version 2's/3's.
  auto bytes = encodeSceneArtifact(makeTwoNodes(), {std::nullopt, 0}, 1, testEntityGuids(2));
  bytes[4] = std::byte{0x01};
  const auto result = decodeSceneArtifact(bytes);
  REQUIRE(result.isErr());
  CHECK(result.error() == SceneArtifactDecodeError::UnknownSchemaVersion);
}

TEST_CASE("decodeSceneArtifact rejects the superseded schema version 2 outright", "[asset_system][scene]") {
  // Plan 0019 Section P4: version 2 (pre-light, no light slot) is now
  // also rejected outright, exactly like version 1 already was.
  auto bytes = encodeSceneArtifact(makeTwoNodes(), {std::nullopt, 0}, 1, testEntityGuids(2));
  bytes[4] = std::byte{0x02};
  const auto result = decodeSceneArtifact(bytes);
  REQUIRE(result.isErr());
  CHECK(result.error() == SceneArtifactDecodeError::UnknownSchemaVersion);
}

TEST_CASE("decodeSceneArtifact rejects the superseded schema version 3 outright", "[asset_system][scene]") {
  // Plan 0031: version 3 (pre-exposure, no exposure_compensation_ev
  // slot) is now also rejected outright, exactly like versions 1 and 2
  // already were.
  auto bytes = encodeSceneArtifact(makeTwoNodes(), {std::nullopt, 0}, 1, testEntityGuids(2));
  bytes[4] = std::byte{0x03};
  const auto result = decodeSceneArtifact(bytes);
  REQUIRE(result.isErr());
  CHECK(result.error() == SceneArtifactDecodeError::UnknownSchemaVersion);
}

TEST_CASE("decodeSceneArtifact rejects the superseded schema version 4 outright", "[asset_system][scene][fog]") {
  // Plan 0043: version 4 (pre-fog, 116-byte records) is now also
  // rejected outright, exactly like versions 1-3 already were.
  auto bytes = encodeSceneArtifact(makeTwoNodes(), {std::nullopt, 0}, 1, testEntityGuids(2));
  bytes[4] = std::byte{0x04};
  const auto result = decodeSceneArtifact(bytes);
  REQUIRE(result.isErr());
  CHECK(result.error() == SceneArtifactDecodeError::UnknownSchemaVersion);
}

TEST_CASE("decodeSceneArtifact rejects the superseded schema version 5 outright", "[asset_system][scene][bloom]") {
  // Plan 0044: version 5 (pre-bloom, 144-byte records) is now also
  // rejected outright, exactly like versions 1-4 already were.
  auto bytes = encodeSceneArtifact(makeTwoNodes(), {std::nullopt, 0}, 1, testEntityGuids(2));
  bytes[4] = std::byte{0x05};
  const auto result = decodeSceneArtifact(bytes);
  REQUIRE(result.isErr());
  CHECK(result.error() == SceneArtifactDecodeError::UnknownSchemaVersion);
}

TEST_CASE("decodeSceneArtifact rejects a truncated buffer (size mismatch)", "[asset_system][scene]") {
  auto bytes = encodeSceneArtifact(makeTwoNodes(), {std::nullopt, 0}, 1, testEntityGuids(2));
  bytes.pop_back();
  const auto result = decodeSceneArtifact(bytes);
  REQUIRE(result.isErr());
  CHECK(result.error() == SceneArtifactDecodeError::SizeMismatch);
}

TEST_CASE("decodeSceneArtifact rejects an out-of-range parent index", "[asset_system][scene]") {
  // parents[1] = 99: no such node in a two-node scene.
  const auto bytes = encodeSceneArtifact(makeTwoNodes(), {std::nullopt, std::size_t{99}}, 1, testEntityGuids(2));
  const auto result = decodeSceneArtifact(bytes);
  REQUIRE(result.isErr());
  CHECK(result.error() == SceneArtifactDecodeError::OutOfRangeParentIndex);
}

TEST_CASE("decodeSceneArtifact rejects a decode-time-injected parent cycle", "[asset_system][scene]") {
  // Both node 0 and node 1 name the other as parent -- a 2-cycle no
  // cookScene() would ever produce, constructed here by calling the
  // codec directly, bypassing the cooker entirely.
  const auto bytes = encodeSceneArtifact(makeTwoNodes(), {std::size_t{1}, std::size_t{0}}, std::nullopt, testEntityGuids(2));
  const auto result = decodeSceneArtifact(bytes);
  REQUIRE(result.isErr());
  CHECK(result.error() == SceneArtifactDecodeError::CyclicParent);
}

TEST_CASE("decodeSceneArtifact rejects an out-of-range active-camera index", "[asset_system][scene]") {
  const auto bytes = encodeSceneArtifact(makeTwoNodes(), {std::nullopt, 0}, std::size_t{99}, testEntityGuids(2));
  const auto result = decodeSceneArtifact(bytes);
  REQUIRE(result.isErr());
  CHECK(result.error() == SceneArtifactDecodeError::OutOfRangeActiveCameraIndex);
}

TEST_CASE("decodeSceneArtifact rejects a decode-time-injected active-camera-missing-Camera case",
          "[asset_system][scene]") {
  // Node 0 has a Renderable, not a Camera -- pointing active_camera at
  // it directly via the codec (never reachable through cookScene()'s
  // own D4 step 6) exercises this decode-side re-check independently.
  const auto bytes = encodeSceneArtifact(makeTwoNodes(), {std::nullopt, 0}, std::size_t{0}, testEntityGuids(2));
  const auto result = decodeSceneArtifact(bytes);
  REQUIRE(result.isErr());
  CHECK(result.error() == SceneArtifactDecodeError::ActiveCameraMissingCamera);
}

TEST_CASE("decodeSceneArtifact rejects a non-finite transform value", "[asset_system][scene]") {
  auto nodes = makeTwoNodes();
  nodes[0].transform.positionX = std::nanf("");
  const auto bytes = encodeSceneArtifact(nodes, {std::nullopt, 0}, 1, testEntityGuids(2));
  const auto result = decodeSceneArtifact(bytes);
  REQUIRE(result.isErr());
  CHECK(result.error() == SceneArtifactDecodeError::NonFiniteValue);
}

TEST_CASE("decodeSceneArtifact rejects a non-finite camera value", "[asset_system][scene]") {
  auto nodes = makeTwoNodes();
  nodes[1].camera->nearZ = std::numeric_limits<float>::infinity();
  const auto bytes = encodeSceneArtifact(nodes, {std::nullopt, 0}, 1, testEntityGuids(2));
  const auto result = decodeSceneArtifact(bytes);
  REQUIRE(result.isErr());
  CHECK(result.error() == SceneArtifactDecodeError::NonFiniteValue);
}

TEST_CASE("decodeScene rejects an unreadable artifact file", "[asset_system][scene]") {
  TempDirGuard dir("artifact_unreadable");
  writeFile(dir.path / "scene.ascene.meta.txt",
            "atlantis_scene_metadata_version: 2\nasset_guid: 01234567-89ab-4def-8123-456789abcdef\n"
            "schema_version: 1\nnode_count: 1\n");
  const auto result =
      decodeScene((dir.path / "does_not_exist.ascene").string(), (dir.path / "scene.ascene.meta.txt").string());
  REQUIRE(result.isErr());
  CHECK(result.error() == SceneArtifactDecodeError::ArtifactUnreadable);
}

TEST_CASE("decodeScene rejects an unreadable metadata file", "[asset_system][scene]") {
  TempDirGuard dir("metadata_unreadable");
  const auto bytes = encodeSceneArtifact(makeTwoNodes(), {std::nullopt, 0}, 1, testEntityGuids(2));
  const fs::path artifactPath = dir.path / "scene.ascene";
  {
    std::ofstream out(artifactPath, std::ios::binary | std::ios::trunc);
    out.write(reinterpret_cast<const char*>(bytes.data()), static_cast<std::streamsize>(bytes.size()));
  }
  const auto result = decodeScene(artifactPath.string(), (dir.path / "does_not_exist.meta.txt").string());
  REQUIRE(result.isErr());
  CHECK(result.error() == SceneArtifactDecodeError::MetadataUnreadable);
}

TEST_CASE("decodeScene rejects a malformed metadata file", "[asset_system][scene]") {
  TempDirGuard dir("metadata_malformed");
  const fs::path sourcePath = dir.path / "scene.scene.txt";
  const fs::path artifactPath = dir.path / "scene.ascene";
  const fs::path metadataPath = dir.path / "scene.ascene.meta.txt";
  writeFile(sourcePath, std::string(kValidTwoNodeTextSource));
  REQUIRE(cookScene(sourcePath.string(), testAssetGuid("scene"), artifactPath.string(), metadataPath.string()).isOk());

  writeFile(metadataPath, "not valid metadata\n");
  const auto result = decodeScene(artifactPath.string(), metadataPath.string());
  REQUIRE(result.isErr());
  CHECK(result.error() == SceneArtifactDecodeError::MetadataParseFailed);
}

TEST_CASE("decodeScene rejects a metadata/artifact node_count mismatch", "[asset_system][scene]") {
  TempDirGuard dir("metadata_mismatch");
  const fs::path sourcePath = dir.path / "scene.scene.txt";
  const fs::path artifactPath = dir.path / "scene.ascene";
  const fs::path metadataPath = dir.path / "scene.ascene.meta.txt";
  writeFile(sourcePath, std::string(kValidTwoNodeTextSource));
  REQUIRE(cookScene(sourcePath.string(), testAssetGuid("scene"), artifactPath.string(), metadataPath.string()).isOk());

  writeFile(metadataPath,
            "atlantis_scene_metadata_version: 2\nasset_guid: 01234567-89ab-4def-8123-456789abcdef\n"
            "schema_version: 1\nnode_count: 99\n");
  const auto result = decodeScene(artifactPath.string(), metadataPath.string());
  REQUIRE(result.isErr());
  CHECK(result.error() == SceneArtifactDecodeError::MetadataArtifactMismatch);
}

// ---------------------------------------------------------------------
// V10: implausibly large node_count rejected before allocation.
// ---------------------------------------------------------------------

TEST_CASE("decodeSceneArtifact rejects an implausibly large node_count before allocating (V10)",
          "[asset_system][scene]") {
  std::vector<std::byte> bytes(24, std::byte{0});
  bytes[0] = std::byte{'A'};
  bytes[1] = std::byte{'S'};
  bytes[2] = std::byte{'C'};
  bytes[3] = std::byte{'N'};
  bytes[4] = std::byte{0x07};  // schema_version = 7 (Plan 0047)
  // node_count at offset 8, a huge value: 0xFFFFFFFF.
  bytes[8] = std::byte{0xFF};
  bytes[9] = std::byte{0xFF};
  bytes[10] = std::byte{0xFF};
  bytes[11] = std::byte{0xFF};

  const auto result = decodeSceneArtifact(bytes);
  REQUIRE(result.isErr());
  CHECK(result.error() == SceneArtifactDecodeError::NodeCountOutOfRange);
}

// ---------------------------------------------------------------------
// Plan 0018 Section P7: the new material slot.
// ---------------------------------------------------------------------

TEST_CASE("encodeSceneArtifact then decodeSceneArtifact round-trips a node's materialAsset",
          "[asset_system][scene][material]") {
  ValidatedSceneNode node;
  node.transform = {1.0f, 2.0f, 3.0f, 0.0f, 0.0f, 0.0f, 1.0f, 1.0f, 1.0f};
  node.renderable = DecodedRenderable{0x0102030405060708ULL, std::optional<AssetId>(0x1122334455667788ULL)};

  const auto bytes = encodeSceneArtifact({node}, {std::nullopt}, std::nullopt, testEntityGuids(1));
  REQUIRE(bytes.size() == kSceneArtifactHeaderSizeBytes + kSceneArtifactNodeRecordSizeBytes);

  const auto result = decodeSceneArtifact(bytes);
  REQUIRE(result.isOk());
  REQUIRE(result.value().nodes[0].renderable.has_value());
  CHECK(result.value().nodes[0].renderable->meshAsset == 0x0102030405060708ULL);
  REQUIRE(result.value().nodes[0].renderable->materialAsset.has_value());
  CHECK(*result.value().nodes[0].renderable->materialAsset == 0x1122334455667788ULL);
}

TEST_CASE("encodeSceneArtifact then decodeSceneArtifact round-trips a renderable with no material",
          "[asset_system][scene][material]") {
  ValidatedSceneNode node;
  node.transform = {0.0f, 0.0f, 0.0f, 0.0f, 0.0f, 0.0f, 1.0f, 1.0f, 1.0f};
  node.renderable = DecodedRenderable{0x0102030405060708ULL};

  const auto bytes = encodeSceneArtifact({node}, {std::nullopt}, std::nullopt, testEntityGuids(1));
  const auto result = decodeSceneArtifact(bytes);
  REQUIRE(result.isOk());
  REQUIRE(result.value().nodes[0].renderable.has_value());
  CHECK_FALSE(result.value().nodes[0].renderable->materialAsset.has_value());
}

TEST_CASE("decodeSceneArtifact rejects a hand-crafted material-without-renderable record",
          "[asset_system][scene][material]") {
  // cookScene() itself can never produce this (Plan 0018 Section P6's
  // own grammar-structural guarantee) -- this proves
  // decodeSceneArtifact()'s own independent, never-trust-the-cooker
  // check catches it anyway.
  ValidatedSceneNode node;
  node.transform = {0.0f, 0.0f, 0.0f, 0.0f, 0.0f, 0.0f, 1.0f, 1.0f, 1.0f};
  // No renderable set -- has_renderable will encode as 0.
  auto bytes = encodeSceneArtifact({node}, {std::nullopt}, std::nullopt, testEntityGuids(1));

  // Corrupt: set has_material (Plan 0044: record offset 104, i.e.
  // kSceneArtifactHeaderSizeBytes + 104) to 1, leaving has_renderable
  // (record offset 92) at 0.
  const std::size_t hasMaterialOffset = kSceneArtifactHeaderSizeBytes + 104;
  bytes[hasMaterialOffset] = std::byte{0x01};

  const auto result = decodeSceneArtifact(bytes);
  REQUIRE(result.isErr());
  CHECK(result.error() == SceneArtifactDecodeError::MaterialWithoutRenderable);
}

// ---------------------------------------------------------------------
// V28 (decode-side): a hand-crafted, artificially-empty artifact is
// rejected independently of the cooker.
// ---------------------------------------------------------------------

TEST_CASE("decodeSceneArtifact rejects a hand-crafted empty artifact (V28, decode-side)", "[asset_system][scene]") {
  const auto bytes = encodeSceneArtifact({}, {}, std::nullopt, testEntityGuids(0));
  const auto result = decodeSceneArtifact(bytes);
  REQUIRE(result.isErr());
  CHECK(result.error() == SceneArtifactDecodeError::EmptyScene);
}

// ---------------------------------------------------------------------
// Plan 0019 Milestone 3 (P4): the light slot's own exact byte layout,
// pinned-byte encode test, and independent decode-time re-validation.
// ---------------------------------------------------------------------

TEST_CASE("encodeSceneArtifact matches an independently-computed expected byte vector for a one-node, "
          "light-bearing scene",
          "[asset_system][scene][light]") {
  // Pins the little-endian contract at the 168-byte node stride (Plan
  // 0047: the 16-byte entity_guid appended after parent_index)
  // (Plan 0031: an exposure_compensation_ev slot inserted after
  // far_z, before has_renderable; Plan 0043: the 28-byte fog slot
  // after it, holding the fog-off defaults for a camera-less node;
  // Plan 0044: the 8-byte bloom slot after that, likewise defaulted).
  // Independently computed (.NET's own
  // BitConverter.GetBytes(), not transcribed from memory), matching
  // mesh_artifact_tests.cpp's own established discipline exactly --
  // this test never calls encodeSceneArtifact() to produce its own
  // expected value.
  ValidatedSceneNode node;
  node.transform = {1.0f, 2.0f, 3.0f, 0.0f, 0.0f, 0.0f, 1.0f, 1.0f, 1.0f};
  node.light = DecodedLight{DecodedLightKind::Directional, 0.5f, 0.25f, 0.75f, 2.0f, 0.0f};

  const std::vector<std::byte> expected = {
      // Magic "ASCN"
      std::byte{0x41}, std::byte{0x53}, std::byte{0x43}, std::byte{0x4E},
      // schema_version = 7
      std::byte{0x07}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00},
      // node_count = 1
      std::byte{0x01}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00},
      // has_active_camera = 0
      std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00},
      // active_camera_index = 0
      std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00},
      // reserved = 0
      std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00},
      // position (1.0, 2.0, 3.0)
      std::byte{0x00}, std::byte{0x00}, std::byte{0x80}, std::byte{0x3F}, std::byte{0x00}, std::byte{0x00},
      std::byte{0x00}, std::byte{0x40}, std::byte{0x00}, std::byte{0x00}, std::byte{0x40}, std::byte{0x40},
      // rotation (0, 0, 0)
      std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00},
      std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00},
      // scale (1.0, 1.0, 1.0)
      std::byte{0x00}, std::byte{0x00}, std::byte{0x80}, std::byte{0x3F}, std::byte{0x00}, std::byte{0x00},
      std::byte{0x80}, std::byte{0x3F}, std::byte{0x00}, std::byte{0x00}, std::byte{0x80}, std::byte{0x3F},
      // has_camera = 0, fov_y/near_z/far_z = 0
      std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00},
      std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00},
      std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00},
      // exposure_compensation_ev = 0.0
      std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00},
      // fog_color (1.0, 1.0, 1.0) -- the defaults, no camera
      std::byte{0x00}, std::byte{0x00}, std::byte{0x80}, std::byte{0x3F}, std::byte{0x00}, std::byte{0x00},
      std::byte{0x80}, std::byte{0x3F}, std::byte{0x00}, std::byte{0x00}, std::byte{0x80}, std::byte{0x3F},
      // fog_density/fog_height/fog_height_falloff = 0.0
      std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00},
      std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00},
      // fog_max_opacity = 1.0
      std::byte{0x00}, std::byte{0x00}, std::byte{0x80}, std::byte{0x3F},
      // bloom_strength = 0.0, bloom_threshold = 1.0 -- the defaults, no camera
      std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00},
      std::byte{0x80}, std::byte{0x3F},
      // has_renderable = 0, mesh_asset_id = 0 (u64)
      std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00},
      std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00},
      // has_material = 0, material_asset_id = 0 (u64)
      std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00},
      std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00},
      // has_light = 1
      std::byte{0x01}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00},
      // light_kind = 0 (Directional)
      std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00},
      // color (0.5, 0.25, 0.75)
      std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x3F}, std::byte{0x00}, std::byte{0x00},
      std::byte{0x80}, std::byte{0x3E}, std::byte{0x00}, std::byte{0x00}, std::byte{0x40}, std::byte{0x3F},
      // intensity = 2.0
      std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x40},
      // range = 0.0
      std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00},
      // has_parent = 0, parent_index = 0
      std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00}, std::byte{0x00},
      std::byte{0x00}, std::byte{0x00},
      // entity_guid e68122c6-1bb2-8f1f-b185-358f58780b05 (testEntityGuids(1)[0]), text byte order
      std::byte{0xE6}, std::byte{0x81}, std::byte{0x22}, std::byte{0xC6}, std::byte{0x1B}, std::byte{0xB2},
      std::byte{0x8F}, std::byte{0x1F}, std::byte{0xB1}, std::byte{0x85}, std::byte{0x35}, std::byte{0x8F},
      std::byte{0x58}, std::byte{0x78}, std::byte{0x0B}, std::byte{0x05},
  };
  REQUIRE(expected.size() == 192);  // 24-byte header + 168-byte node record

  const std::vector<std::byte> actual = encodeSceneArtifact({node}, {std::nullopt}, std::nullopt, testEntityGuids(1));
  CHECK(actual == expected);
}

TEST_CASE("decodeSceneArtifact independently re-validates a camera's own non-finite exposure field, never "
          "trusting the cooker",
          "[asset_system][scene]") {
  ValidatedSceneNode node;
  node.camera = DecodedCamera{1.0472f, 0.1f, 100.0f, 0.0f};
  auto bytes = encodeSceneArtifact({node}, {std::nullopt}, std::nullopt, testEntityGuids(1));
  // exposure_compensation_ev at record offset 52, absolute offset
  // 24 + 52 = 76.
  const auto exposureBytes = std::bit_cast<std::array<std::byte, 4>>(std::numeric_limits<float>::infinity());
  for (std::size_t i = 0; i < 4; ++i) bytes[76 + i] = exposureBytes[i];

  const auto result = decodeSceneArtifact(bytes);
  REQUIRE(result.isErr());
  CHECK(result.error() == SceneArtifactDecodeError::NonFiniteValue);
}

TEST_CASE("decodeSceneArtifact independently re-validates a camera's own out-of-range exposure field, never "
          "trusting the cooker",
          "[asset_system][scene]") {
  ValidatedSceneNode node;
  node.camera = DecodedCamera{1.0472f, 0.1f, 100.0f, 0.0f};
  auto bytes = encodeSceneArtifact({node}, {std::nullopt}, std::nullopt, testEntityGuids(1));
  const auto exposureBytes = std::bit_cast<std::array<std::byte, 4>>(16.0001f);
  for (std::size_t i = 0; i < 4; ++i) bytes[76 + i] = exposureBytes[i];

  const auto result = decodeSceneArtifact(bytes);
  REQUIRE(result.isErr());
  CHECK(result.error() == SceneArtifactDecodeError::NonFiniteValue);
}

TEST_CASE("decodeSceneArtifact round-trips a camera's own non-zero exposure field", "[asset_system][scene]") {
  ValidatedSceneNode node;
  node.camera = DecodedCamera{1.0472f, 0.1f, 100.0f, 1.5f};
  const auto bytes = encodeSceneArtifact({node}, {std::nullopt}, std::nullopt, testEntityGuids(1));
  const auto result = decodeSceneArtifact(bytes);
  REQUIRE(result.isOk());
  REQUIRE(result.value().nodes[0].camera.has_value());
  CHECK(result.value().nodes[0].camera->exposureCompensationEv == 1.5f);
}

TEST_CASE("decodeSceneArtifact round-trips a light-bearing node through encode+decode", "[asset_system][scene][light]") {
  ValidatedSceneNode node;
  node.transform = {0.0f, 0.0f, 0.0f, 0.0f, 0.0f, 0.0f, 1.0f, 1.0f, 1.0f};
  node.light = DecodedLight{DecodedLightKind::Point, 0.1f, 0.2f, 0.3f, 4.0f, 12.5f};

  const auto bytes = encodeSceneArtifact({node}, {std::nullopt}, std::nullopt, testEntityGuids(1));
  const auto result = decodeSceneArtifact(bytes);
  REQUIRE(result.isOk());
  REQUIRE(result.value().nodes.size() == 1);
  REQUIRE(result.value().nodes[0].light.has_value());
  CHECK(result.value().nodes[0].light->kind == DecodedLightKind::Point);
  CHECK(result.value().nodes[0].light->colorR == 0.1f);
  CHECK(result.value().nodes[0].light->colorG == 0.2f);
  CHECK(result.value().nodes[0].light->colorB == 0.3f);
  CHECK(result.value().nodes[0].light->intensity == 4.0f);
  CHECK(result.value().nodes[0].light->range == 12.5f);
}

TEST_CASE("decodeSceneArtifact rejects a scene declaring a second directional light (TooManyLights)",
          "[asset_system][scene][light]") {
  ValidatedSceneNode node0;
  node0.light = DecodedLight{DecodedLightKind::Directional, 1.0f, 1.0f, 1.0f, 1.0f, 0.0f};
  ValidatedSceneNode node1;
  node1.light = DecodedLight{DecodedLightKind::Directional, 1.0f, 1.0f, 1.0f, 1.0f, 0.0f};

  const auto bytes = encodeSceneArtifact({node0, node1}, {std::nullopt, std::nullopt}, std::nullopt, testEntityGuids(2));
  const auto result = decodeSceneArtifact(bytes);
  REQUIRE(result.isErr());
  CHECK(result.error() == SceneArtifactDecodeError::TooManyLights);
}

// Plan 0040 Milestone 1: the cap is kMaxPointLightsPerScene (64, was 4).
// Both sides of the boundary are asserted against the shared constant, so
// this gate cannot drift from parseSceneSource()'s.
namespace {
[[nodiscard]] std::vector<std::byte> encodePointLightScene(std::uint32_t pointLightCount) {
  std::vector<ValidatedSceneNode> nodes;
  std::vector<std::optional<std::size_t>> parents;
  for (std::uint32_t i = 0; i < pointLightCount; ++i) {
    ValidatedSceneNode node;
    node.light = DecodedLight{DecodedLightKind::Point, 1.0f, 1.0f, 1.0f, 1.0f, 5.0f};
    nodes.push_back(node);
    parents.push_back(std::nullopt);
  }
  return encodeSceneArtifact(nodes, parents, std::nullopt, testEntityGuids(parents.size()));
}
}  // namespace

TEST_CASE("decodeSceneArtifact rejects kMaxPointLightsPerScene + 1 point lights (TooManyLights)",
          "[asset_system][scene][light]") {
  const auto result = decodeSceneArtifact(encodePointLightScene(kMaxPointLightsPerScene + 1));
  REQUIRE(result.isErr());
  CHECK(result.error() == SceneArtifactDecodeError::TooManyLights);
}

TEST_CASE("decodeSceneArtifact accepts exactly kMaxPointLightsPerScene point lights", "[asset_system][scene][light]") {
  const auto result = decodeSceneArtifact(encodePointLightScene(kMaxPointLightsPerScene));
  REQUIRE(result.isOk());
  CHECK(result.value().nodes.size() == kMaxPointLightsPerScene);
}

TEST_CASE("decodeSceneArtifact independently re-validates a light's own out-of-range color, never trusting the "
          "cooker",
          "[asset_system][scene][light]") {
  // A real, hand-corrupted artifact byte buffer -- never merely
  // re-running the parse-time NonUnitNormal-shaped case.
  ValidatedSceneNode node;
  node.light = DecodedLight{DecodedLightKind::Directional, 0.5f, 0.5f, 0.5f, 1.0f, 0.0f};
  auto bytes = encodeSceneArtifact({node}, {std::nullopt}, std::nullopt, testEntityGuids(1));
  // color_r at record offset 124, absolute offset 24 + 124 = 148. Corrupt
  // to 2.0f (out of [0, 1]).
  const auto colorRBytes = std::bit_cast<std::array<std::byte, 4>>(2.0f);
  for (std::size_t i = 0; i < 4; ++i) bytes[148 + i] = colorRBytes[i];

  const auto result = decodeSceneArtifact(bytes);
  REQUIRE(result.isErr());
  CHECK(result.error() == SceneArtifactDecodeError::NonFiniteValue);
}

TEST_CASE("decodeSceneArtifact independently re-validates a light's own negative intensity, never trusting the "
          "cooker",
          "[asset_system][scene][light]") {
  ValidatedSceneNode node;
  node.light = DecodedLight{DecodedLightKind::Directional, 0.5f, 0.5f, 0.5f, 1.0f, 0.0f};
  auto bytes = encodeSceneArtifact({node}, {std::nullopt}, std::nullopt, testEntityGuids(1));
  // intensity at record offset 136, absolute offset 24 + 136 = 160.
  const auto intensityBytes = std::bit_cast<std::array<std::byte, 4>>(-1.0f);
  for (std::size_t i = 0; i < 4; ++i) bytes[160 + i] = intensityBytes[i];

  const auto result = decodeSceneArtifact(bytes);
  REQUIRE(result.isErr());
  CHECK(result.error() == SceneArtifactDecodeError::NonFiniteValue);
}

TEST_CASE("decodeSceneArtifact independently re-validates a point light's own non-positive range, never trusting "
          "the cooker",
          "[asset_system][scene][light]") {
  ValidatedSceneNode node;
  node.light = DecodedLight{DecodedLightKind::Point, 0.5f, 0.5f, 0.5f, 1.0f, 5.0f};
  auto bytes = encodeSceneArtifact({node}, {std::nullopt}, std::nullopt, testEntityGuids(1));
  // range at record offset 140, absolute offset 24 + 140 = 164.
  const auto rangeBytes = std::bit_cast<std::array<std::byte, 4>>(0.0f);
  for (std::size_t i = 0; i < 4; ++i) bytes[164 + i] = rangeBytes[i];

  const auto result = decodeSceneArtifact(bytes);
  REQUIRE(result.isErr());
  CHECK(result.error() == SceneArtifactDecodeError::NonFiniteValue);
}

TEST_CASE("decodeSceneArtifact rejects an out-of-range index for the moved parent slot (offset 144/148)",
          "[asset_system][scene][light]") {
  // Confirms the moved parent-slot offset (Plan 0019 P4: 76/80 -> 104/108;
  // Plan 0031: 104/108 -> 108/112; Plan 0043: 108/112 -> 136/140;
  // Plan 0044: 136/140 -> 144/148) is the real, current one this decoder
  // actually reads -- not a stale offset.
  ValidatedSceneNode node0;
  ValidatedSceneNode node1;
  auto bytes = encodeSceneArtifact({node0, node1}, {std::nullopt, std::size_t{0}}, std::nullopt, testEntityGuids(2));
  // node1's own record starts at 24 + 168 = 192 (Plan 0047: 168-byte
  // records); its own has_parent/parent_index are at relative 144/148,
  // absolute 336/340.
  const auto outOfRangeIndex = std::bit_cast<std::array<std::byte, 4>>(std::uint32_t{99});
  for (std::size_t i = 0; i < 4; ++i) bytes[340 + i] = outOfRangeIndex[i];

  const auto result = decodeSceneArtifact(bytes);
  REQUIRE(result.isErr());
  CHECK(result.error() == SceneArtifactDecodeError::OutOfRangeParentIndex);
}

// ---------------------------------------------------------------------
// Plan 0043 P4: the 28-byte camera fog slot (artifact schema 5).
// ---------------------------------------------------------------------

namespace {

[[nodiscard]] ValidatedSceneNode fogCameraNode() {
  ValidatedSceneNode node;
  DecodedCamera camera;
  camera.fovYRadians = 1.0472f;
  camera.nearZ = 0.1f;
  camera.farZ = 100.0f;
  camera.fog.colorR = 0.5f;
  camera.fog.colorG = 0.75f;
  camera.fog.colorB = 3.0f;
  camera.fog.density = 0.05f;
  camera.fog.height = -2.0f;
  camera.fog.heightFalloff = 0.25f;
  camera.fog.maxOpacity = 0.9f;
  node.camera = camera;
  return node;
}

void writeFloatAt(std::vector<std::byte>& bytes, std::size_t offset, float value) {
  const auto valueBytes = std::bit_cast<std::array<std::byte, 4>>(value);
  for (std::size_t i = 0; i < 4; ++i) bytes[offset + i] = valueBytes[i];
}

}  // namespace

TEST_CASE("encodeSceneArtifact then decodeSceneArtifact round-trips a camera's fog slot",
          "[asset_system][scene][fog]") {
  const auto bytes = encodeSceneArtifact({fogCameraNode()}, {std::nullopt}, 0, testEntityGuids(1));
  REQUIRE(bytes.size() == kSceneArtifactHeaderSizeBytes + kSceneArtifactNodeRecordSizeBytes);
  REQUIRE(kSceneArtifactNodeRecordSizeBytes == 168);
  // The slot sits at record offset 56, right after exposure (52):
  // fog_color_r there, fog_max_opacity at 80.
  CHECK(std::bit_cast<float>(std::array<std::byte, 4>{bytes[24 + 56], bytes[24 + 57], bytes[24 + 58],
                                                      bytes[24 + 59]}) == 0.5f);
  CHECK(std::bit_cast<float>(std::array<std::byte, 4>{bytes[24 + 80], bytes[24 + 81], bytes[24 + 82],
                                                      bytes[24 + 83]}) == 0.9f);

  const auto result = decodeSceneArtifact(bytes);
  REQUIRE(result.isOk());
  REQUIRE(result.value().nodes[0].camera.has_value());
  const DecodedCameraFog& fog = result.value().nodes[0].camera->fog;
  CHECK(fog.colorR == 0.5f);
  CHECK(fog.colorG == 0.75f);
  CHECK(fog.colorB == 3.0f);
  CHECK(fog.density == 0.05f);
  CHECK(fog.height == -2.0f);
  CHECK(fog.heightFalloff == 0.25f);
  CHECK(fog.maxOpacity == 0.9f);
}

TEST_CASE("decodeSceneArtifact independently re-validates a camera's fog slot, never trusting the cooker",
          "[asset_system][scene][fog]") {
  struct Corruption {
    std::size_t recordOffset;
    float value;
  };
  const Corruption corruptions[] = {
      {56, -0.5f},                                     // colour < 0
      {64, 65600.0f},                                  // colour > 65504
      {60, std::numeric_limits<float>::quiet_NaN()},  // colour non-finite
      {68, -0.01f},                                    // density < 0
      {72, std::numeric_limits<float>::infinity()},   // height non-finite
      {76, -1.0f},                                     // falloff < 0
      {80, 1.5f},                                      // maxOpacity > 1
  };
  for (const Corruption& c : corruptions) {
    DYNAMIC_SECTION("record offset " << c.recordOffset << " = " << c.value) {
      auto bytes = encodeSceneArtifact({fogCameraNode()}, {std::nullopt}, 0, testEntityGuids(1));
      writeFloatAt(bytes, kSceneArtifactHeaderSizeBytes + c.recordOffset, c.value);
      const auto result = decodeSceneArtifact(bytes);
      REQUIRE(result.isErr());
      CHECK(result.error() == SceneArtifactDecodeError::NonFiniteValue);
    }
  }
}

TEST_CASE("decodeSceneArtifact ignores the fog slot of a node without a camera", "[asset_system][scene][fog]") {
  // Like the camera fields themselves: has_camera = 0 means the slot is
  // not a value, so it is neither checked nor decoded.
  ValidatedSceneNode node;
  auto bytes = encodeSceneArtifact({node}, {std::nullopt}, std::nullopt, testEntityGuids(1));
  writeFloatAt(bytes, kSceneArtifactHeaderSizeBytes + 68, -1.0f);
  const auto result = decodeSceneArtifact(bytes);
  REQUIRE(result.isOk());
  CHECK_FALSE(result.value().nodes[0].camera.has_value());
}

// ---------------------------------------------------------------------
// Plan 0044 P4: the 8-byte camera bloom slot (artifact schema 6).
// ---------------------------------------------------------------------

TEST_CASE("encodeSceneArtifact then decodeSceneArtifact round-trips a camera's bloom slot at record offsets 84/88",
          "[asset_system][scene][bloom]") {
  ValidatedSceneNode node = fogCameraNode();
  node.camera->bloom.strength = 0.25f;
  node.camera->bloom.threshold = 2.5f;
  const auto bytes = encodeSceneArtifact({node}, {std::nullopt}, 0, testEntityGuids(1));
  REQUIRE(bytes.size() == kSceneArtifactHeaderSizeBytes + 168);
  CHECK(std::bit_cast<float>(std::array<std::byte, 4>{bytes[24 + 84], bytes[24 + 85], bytes[24 + 86],
                                                      bytes[24 + 87]}) == 0.25f);
  CHECK(std::bit_cast<float>(std::array<std::byte, 4>{bytes[24 + 88], bytes[24 + 89], bytes[24 + 90],
                                                      bytes[24 + 91]}) == 2.5f);

  const auto result = decodeSceneArtifact(bytes);
  REQUIRE(result.isOk());
  REQUIRE(result.value().nodes[0].camera.has_value());
  CHECK(result.value().nodes[0].camera->bloom.strength == 0.25f);
  CHECK(result.value().nodes[0].camera->bloom.threshold == 2.5f);
  CHECK(result.value().nodes[0].camera->fog.density == 0.05f);  // the fog slot before it is intact
}

TEST_CASE("decodeSceneArtifact independently re-validates a camera's bloom slot, never trusting the cooker",
          "[asset_system][scene][bloom]") {
  struct Corruption {
    std::size_t recordOffset;
    float value;
  };
  const Corruption corruptions[] = {
      {84, -0.5f},
      {84, 1.5f},
      {84, std::numeric_limits<float>::quiet_NaN()},
      {88, -1.0f},
      {88, std::numeric_limits<float>::infinity()},
  };
  for (const Corruption& c : corruptions) {
    DYNAMIC_SECTION("record offset " << c.recordOffset << " = " << c.value) {
      auto bytes = encodeSceneArtifact({fogCameraNode()}, {std::nullopt}, 0, testEntityGuids(1));
      writeFloatAt(bytes, kSceneArtifactHeaderSizeBytes + c.recordOffset, c.value);
      const auto result = decodeSceneArtifact(bytes);
      REQUIRE(result.isErr());
      CHECK(result.error() == SceneArtifactDecodeError::NonFiniteValue);
    }
  }
}

TEST_CASE("shadow grade persists while Off and legacy artifacts keep their camera defaults",
          "[asset_system][scene][shadow_grade]") {
  auto node = fogCameraNode();
  const auto legacy = decodeSceneArtifact(encodeSceneArtifact({node}, {std::nullopt}, 0, testEntityGuids(1)));
  REQUIRE(legacy.isOk());
  CHECK(legacy.value().nodes[0].camera->shadowGrade.isDefault());

  node.camera->shadowGrade = {false, 0.82f, 0.030f, 0.110f};
  auto bytes = encodeSceneArtifact({node}, {std::nullopt}, 0, testEntityGuids(1));
  const auto decoded = decodeSceneArtifact(bytes);
  REQUIRE(decoded.isOk());
  const auto& grade = decoded.value().nodes[0].camera->shadowGrade;
  CHECK_FALSE(grade.enabled);
  CHECK(grade.strength == 0.82f);
  CHECK(grade.lower == 0.030f);
  CHECK(grade.upper == 0.110f);

  writeFloatAt(bytes, kSceneArtifactHeaderSizeBytes + kSceneArtifactNodeRecordSizeBytes + 12, grade.lower);
  CHECK(decodeSceneArtifact(bytes).error() == SceneArtifactDecodeError::NonFiniteValue);
}

TEST_CASE("ambient occlusion is opt-in and preserves legacy camera records", "[asset_system][scene][ambient_occlusion]") {
  auto node = fogCameraNode();
  const auto legacyBytes = encodeSceneArtifact({node}, {std::nullopt}, 0, testEntityGuids(1));
  const auto legacy = decodeSceneArtifact(legacyBytes);
  REQUIRE(legacy.isOk());
  REQUIRE(legacy.value().nodes[0].camera.has_value());
  CHECK_FALSE(legacy.value().nodes[0].camera->ambientOcclusion);

  node.camera->ambientOcclusion = true;
  node.camera->shadowGrade = {true, 0.5f, 0.03f, 0.11f};
  auto bytes = encodeSceneArtifact({node}, {std::nullopt}, 0, testEntityGuids(1));
  const auto on = decodeSceneArtifact(bytes);
  REQUIRE(on.isOk());
  REQUIRE(on.value().nodes[0].camera.has_value());
  CHECK(on.value().nodes[0].camera->ambientOcclusion);
  CHECK(on.value().nodes[0].camera->shadowGrade.enabled);

  bytes[bytes.size() - 4] = std::byte{2};
  CHECK(decodeSceneArtifact(bytes).error() == SceneArtifactDecodeError::NonFiniteValue);
  node.camera = legacy.value().nodes[0].camera;
  CHECK(encodeSceneArtifact({node}, {std::nullopt}, 0, testEntityGuids(1)) == legacyBytes);
}

TEST_CASE("temporal antialiasing preserves legacy records and round-trips with AO", "[asset_system][scene][taa]") {
  auto node = fogCameraNode();
  node.camera->ambientOcclusion = true;
  node.camera->shadowGrade = {true, 0.5f, 0.03f, 0.11f};
  const auto aoBytes = encodeSceneArtifact({node}, {std::nullopt}, 0, testEntityGuids(1));
  const auto ao = decodeSceneArtifact(aoBytes);
  REQUIRE(ao.isOk());
  CHECK_FALSE(ao.value().nodes[0].camera->temporalAntialiasing);

  node.camera->temporalAntialiasing = true;
  auto bytes = encodeSceneArtifact({node}, {std::nullopt}, 0, testEntityGuids(1));
  const auto both = decodeSceneArtifact(bytes);
  REQUIRE(both.isOk());
  CHECK(both.value().nodes[0].camera->temporalAntialiasing);
  CHECK(both.value().nodes[0].camera->ambientOcclusion);
  CHECK(both.value().nodes[0].camera->shadowGrade.enabled);
  bytes[bytes.size() - 4] = std::byte{2};
  CHECK(decodeSceneArtifact(bytes).error() == SceneArtifactDecodeError::NonFiniteValue);
  node.camera->temporalAntialiasing = false;
  CHECK(encodeSceneArtifact({node}, {std::nullopt}, 0, testEntityGuids(1)) == aoBytes);
}

TEST_CASE("screen-space diffuse GI preserves the v14 layout and combines with AO and TAA",
          "[asset_system][scene][ssgi]") {
  auto node = fogCameraNode();
  node.camera->ambientOcclusion = true;
  node.camera->temporalAntialiasing = true;
  const auto legacy = encodeSceneArtifact({node}, {std::nullopt}, 0, testEntityGuids(1));
  const auto decoded = decodeSceneArtifact(legacy);
  REQUIRE(decoded.isOk());
  CHECK_FALSE(decoded.value().nodes[0].camera->screenSpaceDiffuseGi);
  node.camera->screenSpaceDiffuseGi = true;
  auto bytes = encodeSceneArtifact({node}, {std::nullopt}, 0, testEntityGuids(1));
  const auto combined = decodeSceneArtifact(bytes);
  REQUIRE(combined.isOk());
  CHECK(combined.value().nodes[0].camera->screenSpaceDiffuseGi);
  CHECK(combined.value().nodes[0].camera->temporalAntialiasing);
  CHECK(combined.value().nodes[0].camera->ambientOcclusion);
  bytes[bytes.size() - 4] = std::byte{2};
  CHECK(decodeSceneArtifact(bytes).error() == SceneArtifactDecodeError::NonFiniteValue);
  node.camera->screenSpaceDiffuseGi = false;
  CHECK(encodeSceneArtifact({node}, {std::nullopt}, 0, testEntityGuids(1)) == legacy);
}
