// Tests for Spec 0273 A1 R1-R3: persistent .animlib.json emission, ClipId stability across reimport,
// meshless animation-only glTF append with joint remapping, and helper/root/multi-skin diagnostics.

#include "gltf_test_builder.h"
#include "import_command.h"

#include <atlantis/asset_system/animation_artifact.h>
#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/asset_system/skeleton_library.h>
#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include <array>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <sstream>
#include <string>
#include <vector>

namespace as = atlantis::asset_system;
namespace fs = std::filesystem;
namespace gi = atlantis::gltf_importer;

namespace {

[[nodiscard]] as::AssetGuid testRootGuid() {
  return as::parseAssetGuid("0273a100-0000-4000-8000-000000000001").value();
}

struct BinBuilder {
  std::vector<std::uint8_t> bytes;
  std::string views;
  std::string accessors;
  int viewCount = 0;
  int accCount = 0;

  int appendView(const void* data, std::size_t size) {
    while (bytes.size() % 4 != 0) bytes.push_back(0);
    const std::size_t off = bytes.size();
    const auto* p = static_cast<const std::uint8_t*>(data);
    bytes.insert(bytes.end(), p, p + size);
    if (!views.empty()) views += ",";
    views += "{\"buffer\":0,\"byteOffset\":" + std::to_string(off) + ",\"byteLength\":" + std::to_string(size) + "}";
    return viewCount++;
  }

  int addAccessor(int view, int compType, std::size_t count, const char* type) {
    if (!accessors.empty()) accessors += ",";
    accessors += "{\"bufferView\":" + std::to_string(view) + ",\"componentType\":" + std::to_string(compType) +
                 ",\"count\":" + std::to_string(count) + ",\"type\":\"" + type + "\"}";
    return accCount++;
  }
};

struct CharacterGltfOpts {
  std::vector<std::string> clipNames = {"Idle", "Walk", "Run"};
  bool insertHelperBetweenHipsAndSpine = false;
  bool animateHelperNode = false;
  bool nonIdentitySkeletonRoot = false;
  bool multiSkinSharedMesh = false;
};

[[nodiscard]] fs::path writeMultiPartCharacterGltf(const fs::path& dir, const std::string& filename,
                                                   const CharacterGltfOpts& opts) {
  BinBuilder b;
  const std::vector<float> pos = {0, 0, 0, 1, 0, 0, 0, 1, 0};
  const std::vector<float> nrm = {0, 0, 1, 0, 0, 1, 0, 0, 1};
  const std::vector<float> uv = {0, 0, 1, 0, 0, 1};
  const std::vector<std::uint16_t> joints = {0, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0};
  const std::vector<float> weights = {1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0};
  const std::vector<std::uint32_t> idx = {0, 1, 2};
  // Column-major 4x4 IBMs for Hips (T=0,0,0) and Spine (T=0,1,0).
  const std::vector<float> ibms = {
      1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1,
      1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, -1, 0, 1,
  };
  const std::vector<float> times = {0.0f, 1.0f};
  const std::vector<float> animVals = {0.0f, 1.0f, 0.0f, 0.25f, 1.0f, 0.0f};

  const int aPos = b.addAccessor(b.appendView(pos.data(), pos.size() * 4), 5126, 3, "VEC3");
  const int aNrm = b.addAccessor(b.appendView(nrm.data(), nrm.size() * 4), 5126, 3, "VEC3");
  const int aUv = b.addAccessor(b.appendView(uv.data(), uv.size() * 4), 5126, 3, "VEC2");
  const int aJnt = b.addAccessor(b.appendView(joints.data(), joints.size() * 2), 5123, 3, "VEC4");
  const int aWgt = b.addAccessor(b.appendView(weights.data(), weights.size() * 4), 5126, 3, "VEC4");
  const int aIdx = b.addAccessor(b.appendView(idx.data(), idx.size() * 4), 5125, 3, "SCALAR");
  const int aIbm = b.addAccessor(b.appendView(ibms.data(), ibms.size() * 4), 5126, 2, "MAT4");
  const int aTime = b.addAccessor(b.appendView(times.data(), times.size() * 4), 5126, 2, "SCALAR");
  const int aVal = b.addAccessor(b.appendView(animVals.data(), animVals.size() * 4), 5126, 2, "VEC3");

  // Node layout:
  // 0: Hero (root), children: [1 (Hips), 3 (Body), 4 (Armor)]
  // 1: Hips, children: [2 (Spine)] OR [5 (Helper)] when insertHelperBetweenHipsAndSpine
  // 2: Spine
  // 3: Body (mesh 0, skin 0)
  // 4: Armor (mesh 1 or mesh 0 if multiSkinSharedMesh, skin 0 or skin 1)
  // 5: OffsetHelper (optional non-joint intermediate node with T=[0,0.4,0], child [2])
  std::ostringstream os;
  os << "{\"asset\":{\"version\":\"2.0\"},\"scene\":0,\"scenes\":[{\"nodes\":[0]}],";
  os << "\"nodes\":[";
  os << "{\"name\":\"Hero\",\"children\":[1,3,4]"
     << (opts.nonIdentitySkeletonRoot ? ",\"translation\":[0,2,0],\"scale\":[2,2,2]" : "") << "},";
  if (opts.insertHelperBetweenHipsAndSpine) {
    os << "{\"name\":\"Hips\",\"children\":[5]},";
    os << "{\"name\":\"Spine\",\"translation\":[0,0.6,0]},";
  } else {
    os << "{\"name\":\"Hips\",\"children\":[2]},";
    os << "{\"name\":\"Spine\",\"translation\":[0,1.0,0]},";
  }
  os << "{\"name\":\"Body\",\"mesh\":0,\"skin\":0},";
  os << "{\"name\":\"Armor\",\"mesh\":" << (opts.multiSkinSharedMesh ? "0" : "1")
     << ",\"skin\":" << (opts.multiSkinSharedMesh ? "1" : "0") << "}";
  if (opts.insertHelperBetweenHipsAndSpine) {
    os << ",{\"name\":\"OffsetHelper\",\"translation\":[0,0.4,0],\"children\":[2]}";
  }
  os << "],";

  std::string prim = "{\"attributes\":{\"POSITION\":" + std::to_string(aPos) + ",\"NORMAL\":" + std::to_string(aNrm) +
                     ",\"TEXCOORD_0\":" + std::to_string(aUv) + ",\"JOINTS_0\":" + std::to_string(aJnt) +
                     ",\"WEIGHTS_0\":" + std::to_string(aWgt) + "},\"indices\":" + std::to_string(aIdx) + "}";
  os << "\"meshes\":[{\"name\":\"BodyMesh\",\"primitives\":[" << prim << "]}";
  if (!opts.multiSkinSharedMesh) os << ",{\"name\":\"ArmorMesh\",\"primitives\":[" << prim << "]}";
  os << "],";

  os << "\"skins\":[{\"name\":\"HeroSkin\",\"joints\":[1,2],\"inverseBindMatrices\":" << aIbm << ",\"skeleton\":0}";
  if (opts.multiSkinSharedMesh) {
    os << ",{\"name\":\"AltSkin\",\"joints\":[1,2],\"inverseBindMatrices\":" << aIbm << "}";
  }
  os << "],";

  os << "\"animations\":[";
  for (std::size_t i = 0; i < opts.clipNames.size(); ++i) {
    if (i > 0) os << ",";
    os << "{\"name\":\"" << opts.clipNames[i] << "\",\"samplers\":[{\"input\":" << aTime << ",\"output\":" << aVal
       << ",\"interpolation\":\"LINEAR\"}],\"channels\":[{\"sampler\":0,\"target\":{\"node\":2,\"path\":\"translation\"}}";
    if (opts.insertHelperBetweenHipsAndSpine && opts.animateHelperNode && i == 0) {
      os << ",{\"sampler\":0,\"target\":{\"node\":5,\"path\":\"translation\"}}";
    }
    os << "]}";
  }
  os << "],";

  os << "\"buffers\":[{\"byteLength\":" << b.bytes.size() << ",\"uri\":\"data:application/octet-stream;base64,"
     << gltf_test::base64(b.bytes) << "\"}],";
  os << "\"bufferViews\":[" << b.views << "],\"accessors\":[" << b.accessors << "]}";

  const fs::path p = dir / filename;
  std::ofstream out(p, std::ios::binary);
  out << os.str();
  return p;
}

[[nodiscard]] fs::path writeAnimationOnlyGltf(const fs::path& dir, const std::string& filename,
                                              bool compatibleSkeleton, const std::string& clipName) {
  BinBuilder b;
  const std::vector<float> times = {0.0f, 0.5f};
  const std::vector<float> vals = {0.0f, 1.0f, 0.0f, 0.75f, 1.0f, 0.0f};
  const int aTime = b.addAccessor(b.appendView(times.data(), times.size() * 4), 5126, 2, "SCALAR");
  const int aVal = b.addAccessor(b.appendView(vals.data(), vals.size() * 4), 5126, 2, "VEC3");

  // Reversed joint node indices: node 0 = Spine (child of 1), node 1 = Hips (root). Zero meshes, zero skins!
  std::ostringstream os;
  os << "{\"asset\":{\"version\":\"2.0\"},\"scene\":0,\"scenes\":[{\"nodes\":[1]}],\"nodes\":[";
  if (compatibleSkeleton) {
    os << "{\"name\":\"Spine\",\"translation\":[0,1.0,0]},";
    os << "{\"name\":\"Hips\",\"children\":[0]}";
  } else {
    os << "{\"name\":\"SpineWrong\",\"translation\":[0,3.5,0]},";
    os << "{\"name\":\"Hips\",\"children\":[0]}";
  }
  os << "],\"animations\":[{\"name\":\"" << clipName << "\",\"samplers\":[{\"input\":" << aTime << ",\"output\":"
     << aVal << ",\"interpolation\":\"LINEAR\"}],\"channels\":[{\"sampler\":0,\"target\":{\"node\":0,\"path\":\"translation\"}}]}],";
  os << "\"buffers\":[{\"byteLength\":" << b.bytes.size() << ",\"uri\":\"data:application/octet-stream;base64,"
     << gltf_test::base64(b.bytes) << "\"}],\"bufferViews\":[" << b.views << "],\"accessors\":[" << b.accessors << "]}";

  const fs::path p = dir / filename;
  std::ofstream out(p, std::ios::binary);
  out << os.str();
  return p;
}

[[nodiscard]] std::string readTextFile(const fs::path& p) {
  std::ifstream in(p);
  std::ostringstream ss;
  ss << in.rdbuf();
  return ss.str();
}

}  // namespace

TEST_CASE("A1 R1+R2: multi-part import emits .animlib.json, shares palette groups, and preserves ClipIds across reimport",
          "[gltf_importer][animation][a1]") {
  const fs::path dir = gltf_test::freshDirectory("a1_multipart_reimport");
  const fs::path srcV1 = writeMultiPartCharacterGltf(dir, "hero_v1.gltf", {.clipNames = {"Idle", "Walk", "Run"}});
  const fs::path outV1 = dir / "out_v1";

  const auto r1 = gi::importGltf(srcV1, dir, outV1, "hero", testRootGuid());
  REQUIRE(r1.isOk());
  const fs::path libV1Path = outV1 / "hero.animlib.json";
  REQUIRE(fs::exists(libV1Path));

  const auto parsedV1 = as::parseAnimationLibraryManifest(readTextFile(libV1Path));
  REQUIRE(parsedV1.isOk());
  const auto& lib1 = parsedV1.value();
  CHECK(lib1.skeleton.signature.starts_with("skel_"));
  REQUIRE(lib1.parts.size() == 2u);
  CHECK(lib1.parts[0].paletteShareGroup == 0u);
  CHECK(lib1.parts[1].paletteShareGroup == 0u);
  REQUIRE(lib1.clips.size() == 3u);
  const std::string idleId = lib1.clips[0].clipId;
  const std::string walkId = lib1.clips[1].clipId;
  const std::string runId = lib1.clips[2].clipId;

  // Report documents animation limits (256 joints, 4 influences, 128 clips).
  const std::string report = readTextFile(outV1 / "import_report.txt");
  CHECK(report.find("256") != std::string::npos);
  CHECK(report.find("128") != std::string::npos);

  // Reimport with reversed clip array order; ClipIds must remain identical!
  const fs::path srcV2 = writeMultiPartCharacterGltf(dir, "hero_v2.gltf", {.clipNames = {"Run", "Walk", "Idle"}});
  const fs::path outV2 = dir / "out_v2";
  const auto r2 = gi::importGltf(srcV2, dir, outV2, "hero", testRootGuid(), std::nullopt, false, false, false, libV1Path);
  REQUIRE(r2.isOk());
  const auto parsedV2 = as::parseAnimationLibraryManifest(readTextFile(outV2 / "hero.animlib.json"));
  REQUIRE(parsedV2.isOk());
  const auto& lib2 = parsedV2.value();
  REQUIRE(lib2.clips.size() == 3u);
  CHECK(lib2.clips[0].name == "Run");
  CHECK(lib2.clips[0].clipId == runId);
  CHECK(lib2.clips[1].name == "Walk");
  CHECK(lib2.clips[1].clipId == walkId);
  CHECK(lib2.clips[2].name == "Idle");
  CHECK(lib2.clips[2].clipId == idleId);

  const fs::path diffPath = outV2 / "hero.reimport_diff.json";
  REQUIRE(fs::exists(diffPath));
  const std::string diffJson = readTextFile(diffPath);
  CHECK(diffJson.find("\"reordered\"") != std::string::npos);
  CHECK(diffJson.find("\"blocksPublish\": false") != std::string::npos);
}

TEST_CASE("A1 R2: meshless animation-only glTF appends onto AnimationLibrary with joint remap and rejects mismatch",
          "[gltf_importer][animation][a1]") {
  const fs::path dir = gltf_test::freshDirectory("a1_anim_only_append");
  const fs::path charSrc = writeMultiPartCharacterGltf(dir, "hero.gltf", {.clipNames = {"Idle"}});
  const fs::path outDir = dir / "out";
  REQUIRE(gi::importGltf(charSrc, dir, outDir, "hero", testRootGuid()).isOk());

  const fs::path libPath = outDir / "hero.animlib.json";
  const fs::path animOnlyOk = writeAnimationOnlyGltf(dir, "attack.gltf", true, "Attack");
  const fs::path appendOutOk = dir / "out_attack";
  const auto appendOk = gi::importAnimationOnlyGltf(animOnlyOk, dir, libPath, appendOutOk, "attack", testRootGuid());
  REQUIRE(appendOk.isOk());
  CHECK(appendOk.value().animationClipCount == 1u);

  const auto updatedLib = as::parseAnimationLibraryManifest(readTextFile(appendOutOk / "attack.animlib.json"));
  REQUIRE(updatedLib.isOk());
  REQUIRE(updatedLib.value().clips.size() == 2u);
  CHECK(updatedLib.value().clips[1].name == "Attack");
  CHECK(updatedLib.value().clips[1].skeletonSignature == updatedLib.value().skeleton.signature);

  // Verify remapped channel inside .aanim targets Spine (primary joint 1, not node 0 from the reversed source!).
  const auto aanimBytes = gltf_test::readBytes(appendOutOk / "attack.aanim");
  const auto decodedClips = as::decodeAnimationArtifact(aanimBytes);
  REQUIRE(decodedClips.isOk());
  REQUIRE(decodedClips.value().clips.size() == 1u);
  CHECK(decodedClips.value().clips[0].name == "Attack");
  REQUIRE(decodedClips.value().clips[0].channels.size() == 1u);
  CHECK(decodedClips.value().clips[0].channels[0].targetJointIndex == 1u);

  // Incompatible skeleton fails with IncompatibleSkeleton without creating output.
  const fs::path animOnlyBad = writeAnimationOnlyGltf(dir, "bad.gltf", false, "Broken");
  const fs::path appendOutBad = dir / "out_bad";
  const auto appendBad = gi::importAnimationOnlyGltf(animOnlyBad, dir, libPath, appendOutBad, "bad", testRootGuid());
  REQUIRE(appendBad.isErr());
  CHECK(appendBad.error() == gi::GltfImportError::IncompatibleSkeleton);
  CHECK_FALSE(fs::exists(appendOutBad));
}

TEST_CASE("A1 R3: importer normalizes static helper ancestors and reports animated helper, non-identity root, and multi-skin mesh",
          "[gltf_importer][animation][a1]") {
  const fs::path dir = gltf_test::freshDirectory("a1_helper_diagnostics");
  const fs::path src = writeMultiPartCharacterGltf(dir, "diag.gltf", {
      .clipNames = {"Idle"},
      .insertHelperBetweenHipsAndSpine = true,
      .animateHelperNode = true,
      .nonIdentitySkeletonRoot = true,
      .multiSkinSharedMesh = true,
  });
  const fs::path outDir = dir / "out";
  const auto res = gi::importGltf(src, dir, outDir, "diag", testRootGuid());
  REQUIRE(res.isOk());

  // Verify Spine parent normalized across OffsetHelper to Hips (0) with composed bind Y = 0.4 + 0.6 = 1.0!
  const auto skinDecoded = as::decodeSkinArtifact(gltf_test::readBytes(outDir / "diag_mesh_0_0.amesh.askin"));
  REQUIRE(skinDecoded.isOk());
  REQUIRE(skinDecoded.value().joints.size() == 2u);
  CHECK(skinDecoded.value().joints[1].parentIndex == 0);
  CHECK(skinDecoded.value().joints[1].bindTranslation[1] == Catch::Approx(1.0f).margin(1e-4f));

  const auto lib = as::parseAnimationLibraryManifest(readTextFile(outDir / "diag.animlib.json"));
  REQUIRE(lib.isOk());
  auto hasCode = [&](const std::string& code) {
    for (const auto& d : lib.value().diagnostics) {
      if (d.code == code) return true;
    }
    return false;
  };
  CHECK(hasCode("NormalizedHelperAncestor"));
  CHECK(hasCode("AnimatedHelperNode"));
  CHECK(hasCode("NonIdentitySkeletonRoot"));
  CHECK(hasCode("MultiSkinSharedMesh"));
}
