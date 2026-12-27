#include "gltf_test_builder.h"
#include "import_command.h"

#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include <atlantis/asset_system/animation_artifact.h>
#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/mesh_artifact.h>
#include <atlantis/asset_system/texture_artifact.h>

#include <algorithm>
#include <cstdlib>
#include <filesystem>
#include <set>
#include <string>
#include <vector>

#include <atlantis/asset_system/asset_guid.h>

namespace {

// Plan 0047 P7: the GUID a test import's root takes in place of a catalog
// lookup.
[[nodiscard]] atlantis::asset_system::AssetGuid testImportRoot() {
  return atlantis::asset_system::parseAssetGuid("0047eeee-0000-4000-8000-000000000001").value();
}

}  // namespace
// Plan 0037 Milestone 3: GPU-independent importer tests over tiny glTF files
// built in memory (gltf_test_builder.h). Offsets are .amesh's 60-byte vertex
// layout (mesh_artifact.h): color at 12, tangent at 44.

namespace fs = std::filesystem;
using atlantis::gltf_importer::GltfImportError;
using atlantis::gltf_importer::importAssetGuids;
using atlantis::gltf_importer::importGltf;

namespace {

constexpr std::size_t kColorOffset = 12;
constexpr std::size_t kTangentOffset = 44;

struct ImportRun {
  fs::path outputDir;
  atlantis::Result<atlantis::gltf_importer::GltfImportSummary, GltfImportError> result;
};

ImportRun runImport(const std::string& testName, const gltf_test::PrimitiveSpec& spec,
                    const std::string& outputName = "out") {
  const fs::path dir = gltf_test::freshDirectory(testName);
  const fs::path input = gltf_test::writeGltf(dir, spec);
  const fs::path outputDir = dir / outputName;
  return ImportRun{outputDir, importGltf(input, dir, outputDir, "t", testImportRoot())};
}

atlantis::asset_system::DecodedMeshArtifactU32 decodeOnlyMesh(const fs::path& outputDir) {
  const auto decoded = atlantis::asset_system::decodeMeshArtifactU32(gltf_test::readBytes(outputDir / "t_mesh_0_0.amesh"));
  REQUIRE(decoded.isOk());
  return decoded.value();
}

bool reportContains(const atlantis::gltf_importer::GltfImportSummary& summary, const std::string& needle) {
  return std::any_of(summary.reportLines.begin(), summary.reportLines.end(),
                     [&](const std::string& line) { return line.find(needle) != std::string::npos; });
}

void requireNoOutput(const fs::path& outputDir) {
  CHECK_FALSE(fs::exists(outputDir));
  CHECK_FALSE(fs::exists(outputDir.parent_path() / (outputDir.filename().string() + ".importing")));
}

}  // namespace

TEST_CASE("8-, 16- and 32-bit index inputs decode to the same u32 indices", "[gltf_importer]") {
  for (const int componentType : {5121, 5123, 5125}) {
    auto spec = gltf_test::unitQuad();
    spec.indexComponentType = componentType;
    const ImportRun run = runImport("index_width_" + std::to_string(componentType), spec);
    REQUIRE(run.result.isOk());
    const auto mesh = decodeOnlyMesh(run.outputDir);
    CHECK(mesh.indices == std::vector<std::uint32_t>{0, 1, 2, 0, 2, 3});
    CHECK(mesh.vertexBytes.size() == 4 * 60);
  }
}

TEST_CASE("A mesh with more than 65,535 vertices round-trips as .amesh schema 5", "[gltf_importer]") {
  constexpr std::uint32_t kColumns = 256;
  constexpr std::uint32_t kRows = 257;  // 65,792 vertices
  gltf_test::PrimitiveSpec spec;
  for (std::uint32_t y = 0; y < kRows; ++y) {
    for (std::uint32_t x = 0; x < kColumns; ++x) {
      spec.positions.insert(spec.positions.end(), {static_cast<float>(x), static_cast<float>(y), 0.0f});
      spec.normals.insert(spec.normals.end(), {0.0f, 0.0f, 1.0f});
      spec.uvs.insert(spec.uvs.end(), {static_cast<float>(x) / (kColumns - 1), static_cast<float>(y) / (kRows - 1)});
    }
  }
  for (std::uint32_t y = 0; y + 1 < kRows; ++y) {
    for (std::uint32_t x = 0; x + 1 < kColumns; ++x) {
      const std::uint32_t i = y * kColumns + x;
      spec.indices.insert(spec.indices.end(), {i, i + 1, i + kColumns + 1, i, i + kColumns + 1, i + kColumns});
    }
  }
  const ImportRun run = runImport("over_u16", spec);
  REQUIRE(run.result.isOk());
  CHECK(run.result.value().meshesOverU16Range == 1);
  const auto mesh = decodeOnlyMesh(run.outputDir);
  CHECK(mesh.vertexBytes.size() == static_cast<std::size_t>(kColumns) * kRows * 60);
  CHECK(mesh.indices == spec.indices);
  CHECK(*std::max_element(mesh.indices.begin(), mesh.indices.end()) == kColumns * kRows - 1);
}

TEST_CASE("Missing COLOR_0 imports as white", "[gltf_importer]") {
  const ImportRun run = runImport("color_absent", gltf_test::unitQuad());
  REQUIRE(run.result.isOk());
  const auto mesh = decodeOnlyMesh(run.outputDir);
  for (std::size_t v = 0; v < 4; ++v) {
    for (std::size_t c = 0; c < 3; ++c) CHECK(gltf_test::vertexFloat(mesh.vertexBytes, v, kColorOffset + 4 * c) == 1.0f);
  }
}

TEST_CASE("COLOR_0 as normalized VEC4 u8 keeps RGB and drops alpha, reported", "[gltf_importer]") {
  auto spec = gltf_test::unitQuad();
  spec.colorsRgbaU8 = {255, 0, 51, 7, 255, 0, 51, 7, 255, 0, 51, 7, 255, 0, 51, 7};
  const ImportRun run = runImport("color_vec4", spec);
  REQUIRE(run.result.isOk());
  CHECK(reportContains(run.result.value(), "COLOR_0 alpha dropped"));
  const auto mesh = decodeOnlyMesh(run.outputDir);
  CHECK(gltf_test::vertexFloat(mesh.vertexBytes, 2, kColorOffset + 0) == 1.0f);
  CHECK(gltf_test::vertexFloat(mesh.vertexBytes, 2, kColorOffset + 4) == 0.0f);
  CHECK(gltf_test::vertexFloat(mesh.vertexBytes, 2, kColorOffset + 8) == Catch::Approx(0.2f));
}

TEST_CASE("Unsupported or invalid primitives fail with distinct named errors and leave no output",
          "[gltf_importer]") {
  struct Case {
    const char* name;
    GltfImportError expected;
    gltf_test::PrimitiveSpec spec;
  };
  std::vector<Case> cases;
  {
    auto s = gltf_test::unitQuad();
    s.mode = 1;  // LINES
    cases.push_back({"non_triangles", GltfImportError::NonTrianglesMode, s});
  }
  {
    auto s = gltf_test::unitQuad();
    s.includeIndices = false;
    cases.push_back({"non_indexed", GltfImportError::NonIndexedPrimitive, s});
  }
  {
    auto s = gltf_test::unitQuad();
    s.includePosition = false;
    cases.push_back({"missing_position", GltfImportError::MissingPosition, s});
  }
  {
    auto s = gltf_test::unitQuad();
    s.uvs.clear();
    cases.push_back({"missing_texcoord", GltfImportError::MissingRequiredAttribute, s});
  }
  {
    auto s = gltf_test::unitQuad();
    s.indices[5] = 4;  // == vertex count
    cases.push_back({"index_out_of_range", GltfImportError::OutOfRangeIndex, s});
  }
  {
    auto s = gltf_test::unitQuad();
    s.truncatePositionViewBytes = 12;  // last position reaches past its bufferView
    cases.push_back({"accessor_out_of_range", GltfImportError::OutOfRangeAccessor, s});
  }
  {
    auto s = gltf_test::unitQuad();
    s.normals[5] = 2.0f;  // vertex 1 normal length 2
    cases.push_back({"non_unit_normal", GltfImportError::NonUnitNormal, s});
  }

  for (const Case& c : cases) {
    INFO(c.name);
    const ImportRun run = runImport(std::string("reject_") + c.name, c.spec);
    REQUIRE(run.result.isErr());
    CHECK(run.result.error() == c.expected);
    requireNoOutput(run.outputDir);
  }
}

TEST_CASE("Upstream TANGENT is discarded and replaced by regenerated tangents", "[gltf_importer]") {
  auto spec = gltf_test::unitQuad();
  spec.tangents = {0, 1, 0, -1, 0, 1, 0, -1, 0, 1, 0, -1, 0, 1, 0, -1};  // deliberately wrong
  const ImportRun run = runImport("tangent_discarded", spec);
  REQUIRE(run.result.isOk());
  CHECK(reportContains(run.result.value(), "upstream TANGENT discarded"));
  const auto mesh = decodeOnlyMesh(run.outputDir);
  for (std::size_t v = 0; v < 4; ++v) {
    CHECK(gltf_test::vertexFloat(mesh.vertexBytes, v, kTangentOffset + 0) == Catch::Approx(1.0f));
    CHECK(gltf_test::vertexFloat(mesh.vertexBytes, v, kTangentOffset + 4) == Catch::Approx(0.0f).margin(1e-6));
    CHECK(gltf_test::vertexFloat(mesh.vertexBytes, v, kTangentOffset + 12) == 1.0f);
  }
}

TEST_CASE("A failed import leaves no output or staging directory behind", "[gltf_importer]") {
  // The normal check runs after staging has been created, so this exercises
  // the staging cleanup rather than an early structural rejection.
  auto spec = gltf_test::unitQuad();
  spec.normals[11] = 0.5f;
  const ImportRun run = runImport("failed_import_clean", spec);
  REQUIRE(run.result.isErr());
  requireNoOutput(run.outputDir);
}

TEST_CASE("Importing the same input twice produces byte-identical output", "[gltf_importer]") {
  const fs::path dir = gltf_test::freshDirectory("determinism");
  const fs::path input = gltf_test::writeGltf(dir, gltf_test::unitQuad());
  REQUIRE(importGltf(input, dir, dir / "a", "t", testImportRoot()).isOk());
  REQUIRE(importGltf(input, dir, dir / "b", "t", testImportRoot()).isOk());
  std::vector<std::string> names;
  for (const auto& entry : fs::recursive_directory_iterator(dir / "a")) {
    if (entry.is_regular_file()) names.push_back(fs::relative(entry.path(), dir / "a").generic_string());
  }
  std::sort(names.begin(), names.end());
  CHECK(names == std::vector<std::string>{"cook_manifest.txt", "import_report.txt", "t/t.scene.txt",
                                          "t_mesh_0_0.amesh", "t_mesh_0_0.amesh.catalog.txt",
                                          "t_mesh_0_0.amesh.meta.txt"});
  for (const std::string& name : names) {
    INFO(name);
    CHECK(gltf_test::readBytes(dir / "a" / name) == gltf_test::readBytes(dir / "b" / name));
  }
}

TEST_CASE("A mirrored-UV handedness conflict is resolved by the vertex split", "[gltf_importer]") {
  // Two triangles sharing vertices 0 and 2: the first maps UVs with
  // handedness +1, the second mirrors them (handedness -1). Without the split
  // ADR-0073's generator rejects the whole mesh.
  gltf_test::PrimitiveSpec spec;
  spec.positions = {0, 0, 0, 1, 0, 0, 1, 1, 0, 0, 1, 0};
  spec.normals = {0, 0, 1, 0, 0, 1, 0, 0, 1, 0, 0, 1};
  spec.uvs = {0, 0, 1, 0, 1, 1, 2, 1};
  spec.indices = {0, 1, 2, 0, 2, 3};
  const ImportRun run = runImport("handedness_split", spec);
  REQUIRE(run.result.isOk());
  const auto& summary = run.result.value();
  CHECK(summary.splitVertices == 2);
  CHECK(summary.meshesSplit == 1);
  CHECK(summary.maxSplitGrowth == Catch::Approx(0.5));
  CHECK(reportContains(summary, "handedness split duplicated 2 of 4 vertices (+50.00%)"));

  const auto mesh = decodeOnlyMesh(run.outputDir);
  REQUIRE(mesh.vertexBytes.size() == 6 * 60);
  // Duplicates of vertices 0 and 2 are appended as 4 and 5; the mirrored
  // triangle is rewritten to use them.
  CHECK(mesh.indices == std::vector<std::uint32_t>{0, 1, 2, 4, 5, 3});
  const float expectedW[] = {1.0f, 1.0f, 1.0f, -1.0f, -1.0f, -1.0f};
  for (std::size_t v = 0; v < 6; ++v) {
    INFO("vertex " << v);
    CHECK(gltf_test::vertexFloat(mesh.vertexBytes, v, kTangentOffset + 12) == expectedW[v]);
  }
}

namespace {

std::string buildAnimatedGltfJson(bool skinned, bool mirroredUvSplit) {
  std::vector<std::uint8_t> buf;
  std::string views, accessors;
  int viewCount = 0, accCount = 0;

  auto addView = [&](const void* data, std::size_t size) {
    while (buf.size() % 4 != 0) buf.push_back(0);
    const std::size_t off = buf.size();
    const auto* p = static_cast<const std::uint8_t*>(data);
    buf.insert(buf.end(), p, p + size);
    if (!views.empty()) views += ",";
    views += "{\"buffer\":0,\"byteOffset\":" + std::to_string(off) + ",\"byteLength\":" + std::to_string(size) + "}";
    return viewCount++;
  };
  auto addAcc = [&](int view, int compType, std::size_t count, const char* type) {
    if (!accessors.empty()) accessors += ",";
    accessors += "{\"bufferView\":" + std::to_string(view) + ",\"componentType\":" + std::to_string(compType) +
                 ",\"count\":" + std::to_string(count) + ",\"type\":\"" + type + "\"}";
    return accCount++;
  };

  const float pos[] = {0, 0, 0,  1, 0, 0,  1, 1, 0,  0, 1, 0};
  const float nrm[] = {0, 0, 1,  0, 0, 1,  0, 0, 1,  0, 0, 1};
  const float uvNormal[] = {0, 0,  1, 0,  1, 1,  0, 1};
  const float uvMirror[] = {0, 0,  1, 0,  1, 1,  2, 1};
  const std::uint32_t idx[] = {0, 1, 2, 0, 2, 3};

  const int aPos = addAcc(addView(pos, sizeof(pos)), 5126, 4, "VEC3");
  const int aNrm = addAcc(addView(nrm, sizeof(nrm)), 5126, 4, "VEC3");
  const int aUv = addAcc(addView(mirroredUvSplit ? uvMirror : uvNormal, sizeof(uvNormal)), 5126, 4, "VEC2");
  const int aIdx = addAcc(addView(idx, sizeof(idx)), 5125, 6, "SCALAR");

  std::string attrs = "\"POSITION\":" + std::to_string(aPos) + ",\"NORMAL\":" + std::to_string(aNrm) +
                      ",\"TEXCOORD_0\":" + std::to_string(aUv);
  std::string skinsJson;
  std::string nodesJson;
  std::string rootsJson;
  int animTargetNode = 0;

  if (skinned) {
    const std::uint8_t joints[] = {
        0, 0, 0, 0,
        0, 1, 0, 0,
        1, 0, 0, 0,
        1, 0, 0, 0,
    };
    const float weights[] = {
        1.0f, 0.0f, 0.0f, 0.0f,
        0.5f, 0.5f, 0.0f, 0.0f,
        1.0f, 0.0f, 0.0f, 0.0f,
        1.0f, 0.0f, 0.0f, 0.0f,
    };
    const float ibms[] = {
        1, 0, 0, 0,  0, 1, 0, 0,  0, 0, 1, 0,  0, 0, 0, 1,
        1, 0, 0, 0,  0, 1, 0, 0,  0, 0, 1, 0,  0, -1, 0, 1,
    };
    const int aJoints = addAcc(addView(joints, sizeof(joints)), 5121, 4, "VEC4");
    const int aWeights = addAcc(addView(weights, sizeof(weights)), 5126, 4, "VEC4");
    const int aIbm = addAcc(addView(ibms, sizeof(ibms)), 5126, 2, "MAT4");
    attrs += ",\"JOINTS_0\":" + std::to_string(aJoints) + ",\"WEIGHTS_0\":" + std::to_string(aWeights);
    skinsJson = ",\"skins\":[{\"joints\":[1,2],\"inverseBindMatrices\":" + std::to_string(aIbm) + "}]";
    nodesJson = "[{\"name\":\"Hero\",\"mesh\":0,\"skin\":0},{\"name\":\"Root\",\"children\":[2]},{\"name\":\"Tip\",\"translation\":[0,1,0]}]";
    rootsJson = "[0,1]";
    animTargetNode = 2;
  } else {
    nodesJson = "[{\"name\":\"Crystal\",\"mesh\":0}]";
    rootsJson = "[0]";
    animTargetNode = 0;
  }

  const float times[] = {0.0f, 1.0f};
  const float transOut[] = {0.0f, 1.0f, 0.0f,  2.0f, 1.0f, 0.0f};
  const int aTime = addAcc(addView(times, sizeof(times)), 5126, 2, "SCALAR");
  const int aOut = addAcc(addView(transOut, sizeof(transOut)), 5126, 2, "VEC3");
  const std::string animsJson =
      ",\"animations\":[{\"name\":\"Wave\",\"samplers\":[{\"input\":" + std::to_string(aTime) +
      ",\"interpolation\":\"LINEAR\",\"output\":" + std::to_string(aOut) +
      "}],\"channels\":[{\"sampler\":0,\"target\":{\"node\":" + std::to_string(animTargetNode) +
      ",\"path\":\"translation\"}}]}]";

  return "{\"asset\":{\"version\":\"2.0\"},\"scene\":0,\"scenes\":[{\"nodes\":" + rootsJson +
         "}],\"nodes\":" + nodesJson + ",\"meshes\":[{\"primitives\":[{\"attributes\":{" + attrs +
         "},\"indices\":" + std::to_string(aIdx) + ",\"mode\":4}]}]" + skinsJson + animsJson +
         ",\"accessors\":[" + accessors + "],\"bufferViews\":[" + views +
         "],\"buffers\":[{\"byteLength\":" + std::to_string(buf.size()) +
         ",\"uri\":\"data:application/octet-stream;base64," + gltf_test::base64(buf) + "\"}]}";
}

}  // namespace

TEST_CASE("Rigged glTF exports .askin/.aanim and preserves skin weights across handedness split",
          "[gltf_importer][animation]") {
  const fs::path dir = gltf_test::freshDirectory("skinned_handedness_split");
  const fs::path input = dir / "rigged.gltf";
  std::ofstream(input, std::ios::binary) << buildAnimatedGltfJson(/*skinned=*/true, /*mirroredUvSplit=*/true);

  const fs::path outDir = dir / "out";
  const auto res = importGltf(input, dir, outDir, "hero", testImportRoot());
  REQUIRE(res.isOk());
  CHECK(res.value().skinnedMeshCount == 1);
  CHECK(res.value().animationClipCount == 1);
  CHECK(res.value().splitVertices == 2);

  const fs::path skinPath = outDir / "hero_mesh_0_0.amesh.askin";
  const fs::path meshAnimPath = outDir / "hero_mesh_0_0.amesh.aanim";
  const fs::path sceneAnimPath = outDir / "hero.aanim";
  REQUIRE(fs::is_regular_file(skinPath));
  REQUIRE(fs::is_regular_file(meshAnimPath));
  REQUIRE(fs::is_regular_file(sceneAnimPath));

  const auto skinDecoded = atlantis::asset_system::decodeSkinArtifact(gltf_test::readBytes(skinPath));
  REQUIRE(skinDecoded.isOk());
  REQUIRE(skinDecoded.value().joints.size() == 2);
  CHECK(skinDecoded.value().joints[0].name == "Root");
  CHECK(skinDecoded.value().joints[0].parentIndex == -1);
  CHECK(skinDecoded.value().joints[1].name == "Tip");
  CHECK(skinDecoded.value().joints[1].parentIndex == 0);
  // 4 original vertices + 2 duplicated vertices (copies of 0 and 2) = 6 influences.
  REQUIRE(skinDecoded.value().vertices.size() == 6);
  CHECK(skinDecoded.value().vertices[4].joints[0] == skinDecoded.value().vertices[0].joints[0]);
  CHECK(skinDecoded.value().vertices[4].weights[0] == Catch::Approx(skinDecoded.value().vertices[0].weights[0]));
  CHECK(skinDecoded.value().vertices[5].joints[0] == skinDecoded.value().vertices[2].joints[0]);
  CHECK(skinDecoded.value().vertices[5].weights[0] == Catch::Approx(skinDecoded.value().vertices[2].weights[0]));

  const auto animDecoded = atlantis::asset_system::decodeAnimationArtifact(gltf_test::readBytes(meshAnimPath));
  REQUIRE(animDecoded.isOk());
  REQUIRE(animDecoded.value().clips.size() == 1);
  CHECK(animDecoded.value().clips[0].name == "Wave");
  REQUIRE(animDecoded.value().clips[0].channels.size() == 1);
  CHECK(animDecoded.value().clips[0].channels[0].targetKind == atlantis::asset_system::AnimationTargetKind::SkinJoint);
  CHECK(animDecoded.value().clips[0].channels[0].targetJointIndex == 1);
}

TEST_CASE("Rigid animated glTF exports .aanim without .askin", "[gltf_importer][animation]") {
  const fs::path dir = gltf_test::freshDirectory("rigid_scene_anim");
  const fs::path input = dir / "rigid.gltf";
  std::ofstream(input, std::ios::binary) << buildAnimatedGltfJson(/*skinned=*/false, /*mirroredUvSplit=*/false);

  const fs::path outDir = dir / "out";
  const auto res = importGltf(input, dir, outDir, "prop", testImportRoot());
  REQUIRE(res.isOk());
  CHECK(res.value().skinnedMeshCount == 0);
  CHECK(res.value().animationClipCount == 1);
  CHECK_FALSE(fs::exists(outDir / "prop_mesh_0_0.amesh.askin"));
  REQUIRE(fs::is_regular_file(outDir / "prop_mesh_0_0.amesh.aanim"));
  REQUIRE(fs::is_regular_file(outDir / "prop.aanim"));

  const auto animDecoded = atlantis::asset_system::decodeAnimationArtifact(
      gltf_test::readBytes(outDir / "prop_mesh_0_0.amesh.aanim"));
  REQUIRE(animDecoded.isOk());
  REQUIRE(animDecoded.value().clips.size() == 1);
  REQUIRE(animDecoded.value().clips[0].channels.size() == 1);
  CHECK(animDecoded.value().clips[0].channels[0].targetKind == atlantis::asset_system::AnimationTargetKind::SceneNode);
  CHECK(animDecoded.value().clips[0].channels[0].targetNodeName == "Crystal");
}

namespace {

struct GlbFixtureOptions {
  std::vector<std::uint8_t> image0Bytes;
  std::string image0Mime = "image/png";
  std::vector<std::uint8_t> image1Bytes;
  std::string image1Mime = "image/png";
  bool dualRoleSameImage = false;
  bool riggedAndAnimated = false;
  bool outOfRangeImageView = false;
};

std::vector<std::uint8_t> buildGlbWithEmbeddedImages(const GlbFixtureOptions& opts) {
  std::vector<std::uint8_t> buf;
  std::string views;
  std::string accessors;
  int viewCount = 0;
  int accCount = 0;

  auto addView = [&](const void* data, std::size_t size, std::size_t overrideByteLength = 0) {
    while (buf.size() % 4 != 0) buf.push_back(0);
    const std::size_t offset = buf.size();
    const auto* p = static_cast<const std::uint8_t*>(data);
    buf.insert(buf.end(), p, p + size);
    const std::size_t declaredLen = overrideByteLength > 0 ? overrideByteLength : size;
    if (!views.empty()) views += ",";
    views += "{\"buffer\":0,\"byteOffset\":" + std::to_string(offset) +
             ",\"byteLength\":" + std::to_string(declaredLen) + "}";
    return viewCount++;
  };
  auto addAcc = [&](int view, int compType, std::size_t count, const char* type) {
    if (!accessors.empty()) accessors += ",";
    accessors += "{\"bufferView\":" + std::to_string(view) + ",\"componentType\":" + std::to_string(compType) +
                 ",\"count\":" + std::to_string(count) + ",\"type\":\"" + type + "\"}";
    return accCount++;
  };

  const float pos[] = {0, 0, 0,  1, 0, 0,  1, 1, 0,  0, 1, 0};
  const float nrm[] = {0, 0, 1,  0, 0, 1,  0, 0, 1,  0, 0, 1};
  const float uvs[] = {0, 0,  1, 0,  1, 1,  0, 1};
  const std::uint16_t idx[] = {0, 1, 2,  0, 2, 3};

  const int aPos = addAcc(addView(pos, sizeof(pos)), 5126, 4, "VEC3");
  const int aNrm = addAcc(addView(nrm, sizeof(nrm)), 5126, 4, "VEC3");
  const int aUv = addAcc(addView(uvs, sizeof(uvs)), 5126, 4, "VEC2");
  const int aIdx = addAcc(addView(idx, sizeof(idx)), 5123, 6, "SCALAR");

  std::string attrs = "\"POSITION\":" + std::to_string(aPos) + ",\"NORMAL\":" + std::to_string(aNrm) +
                      ",\"TEXCOORD_0\":" + std::to_string(aUv);
  std::string skinsJson;
  std::string animsJson;
  std::string nodesJson = "[{\"name\":\"Quad\",\"mesh\":0}]";
  std::string rootsJson = "[0]";

  if (opts.riggedAndAnimated) {
    const std::uint8_t joints[] = {0, 0, 0, 0,  0, 0, 0, 0,  1, 0, 0, 0,  1, 0, 0, 0};
    const float weights[] = {1, 0, 0, 0,  1, 0, 0, 0,  1, 0, 0, 0,  1, 0, 0, 0};
    const float ibms[] = {
        1, 0, 0, 0,  0, 1, 0, 0,  0, 0, 1, 0,  0, 0, 0, 1,
        1, 0, 0, 0,  0, 1, 0, 0,  0, 0, 1, 0,  0, -1, 0, 1,
    };
    const int aJoints = addAcc(addView(joints, sizeof(joints)), 5121, 4, "VEC4");
    const int aWeights = addAcc(addView(weights, sizeof(weights)), 5126, 4, "VEC4");
    const int aIbm = addAcc(addView(ibms, sizeof(ibms)), 5126, 2, "MAT4");
    attrs += ",\"JOINTS_0\":" + std::to_string(aJoints) + ",\"WEIGHTS_0\":" + std::to_string(aWeights);
    skinsJson = ",\"skins\":[{\"joints\":[1,2],\"inverseBindMatrices\":" + std::to_string(aIbm) + "}]";
    nodesJson = "[{\"name\":\"Guard\",\"mesh\":0,\"skin\":0},{\"name\":\"Root\",\"children\":[2]},{\"name\":\"Tip\",\"translation\":[0,1,0]}]";
    rootsJson = "[0,1]";

    const float times[] = {0.0f, 1.0f};
    const float transOut[] = {0.0f, 1.0f, 0.0f,  0.5f, 1.0f, 0.0f};
    const int aTime = addAcc(addView(times, sizeof(times)), 5126, 2, "SCALAR");
    const int aOut = addAcc(addView(transOut, sizeof(transOut)), 5126, 2, "VEC3");
    animsJson = ",\"animations\":[{\"name\":\"Idle\",\"samplers\":[{\"input\":" + std::to_string(aTime) +
                ",\"interpolation\":\"LINEAR\",\"output\":" + std::to_string(aOut) +
                "}],\"channels\":[{\"sampler\":0,\"target\":{\"node\":2,\"path\":\"translation\"}}]}]";
  }

  std::string imagesJson;
  std::string texturesJson;
  std::string matBody = "\"pbrMetallicRoughness\":{\"metallicFactor\":0.0,\"roughnessFactor\":0.8";
  if (!opts.image0Bytes.empty()) {
    const int vImg0 = addView(opts.image0Bytes.data(), opts.image0Bytes.size(),
                              opts.outOfRangeImageView ? (opts.image0Bytes.size() + 4096) : 0);
    imagesJson = "{\"bufferView\":" + std::to_string(vImg0) +
                 (opts.image0Mime.empty() ? "" : ",\"mimeType\":\"" + opts.image0Mime + "\"") + "}";
    texturesJson = "{\"source\":0}";
    matBody += ",\"baseColorTexture\":{\"index\":0}";
  }
  matBody += "}";
  if (opts.dualRoleSameImage && !opts.image0Bytes.empty()) {
    matBody += ",\"normalTexture\":{\"index\":0}";
  } else if (!opts.image1Bytes.empty()) {
    const int vImg1 = addView(opts.image1Bytes.data(), opts.image1Bytes.size());
    imagesJson += ",{\"bufferView\":" + std::to_string(vImg1) +
                  (opts.image1Mime.empty() ? "" : ",\"mimeType\":\"" + opts.image1Mime + "\"") + "}";
    texturesJson += ",{\"source\":1}";
    matBody += ",\"normalTexture\":{\"index\":1}";
  }

  std::string mediaJson = ",\"materials\":[{" + matBody + "}]";
  if (!texturesJson.empty()) mediaJson += ",\"textures\":[" + texturesJson + "]";
  if (!imagesJson.empty()) mediaJson += ",\"images\":[" + imagesJson + "]";

  std::string json = "{\"asset\":{\"version\":\"2.0\"},\"scene\":0,\"scenes\":[{\"nodes\":" + rootsJson +
                     "}],\"nodes\":" + nodesJson + ",\"meshes\":[{\"primitives\":[{\"attributes\":{" + attrs +
                     "},\"indices\":" + std::to_string(aIdx) + ",\"material\":0,\"mode\":4}]}]" + skinsJson +
                     animsJson + mediaJson + ",\"accessors\":[" + accessors + "],\"bufferViews\":[" + views +
                     "],\"buffers\":[{\"byteLength\":" + std::to_string(buf.size()) + "}]}";
  return gltf_test::packGlb(std::move(json), std::move(buf));
}

}  // namespace

TEST_CASE("Binary GLB with embedded PNG textures, skin, and animation imports and cooks via cook-manifest (Spec 0240 R3)",
          "[gltf_importer][glb]") {
  const fs::path dir = gltf_test::freshDirectory("glb_embedded_png_full");
  const fs::path contentDir = dir / "guard";
  fs::create_directories(contentDir);

  GlbFixtureOptions opts;
  opts.image0Bytes = gltf_test::tinyWhitePng();
  opts.image1Bytes = gltf_test::tinyWhitePng();
  opts.riggedAndAnimated = true;
  const fs::path glbPath = gltf_test::writeBinaryFile(contentDir / "guard.glb", buildGlbWithEmbeddedImages(opts));

  const auto root = testImportRoot();
  const auto predictedGuids = importAssetGuids(glbPath, root, false, false);
  REQUIRE(predictedGuids.isOk());

  const fs::path importDir = dir / "import";
  const fs::path cookedDir = dir / "cooked";
  fs::create_directories(cookedDir);
  const auto imported = importGltf(glbPath, contentDir, importDir, "guard", root);
  REQUIRE(imported.isOk());
  CHECK(imported.value().meshCount == 1);
  CHECK(imported.value().skinnedMeshCount == 1);
  CHECK(imported.value().animationClipCount == 1);
  CHECK(imported.value().materialCount == 1);
  CHECK(imported.value().texturesReferenced == 2);

  CHECK(fs::is_regular_file(importDir / "guard/_importer/embedded_image_0.png"));
  CHECK(fs::is_regular_file(importDir / "guard/_importer/embedded_image_1.png"));
  CHECK(fs::is_regular_file(importDir / "guard_mesh_0_0.amesh.askin"));
  CHECK(fs::is_regular_file(importDir / "guard_mesh_0_0.amesh.aanim"));

  const auto expectedAlbedoGuid = atlantis::asset_system::deriveAssetGuid(root, "embedded_image/0");
  const auto expectedNormalGuid = atlantis::asset_system::deriveAssetGuid(root, "embedded_image/1");
  CHECK(std::find(predictedGuids.value().begin(), predictedGuids.value().end(), expectedAlbedoGuid) !=
        predictedGuids.value().end());
  CHECK(std::find(predictedGuids.value().begin(), predictedGuids.value().end(), expectedNormalGuid) !=
        predictedGuids.value().end());

  // Execute unmodified atlantis_asset_cooker --kind=cook-manifest end to end.
  std::string cmd = "\"" + std::string(ATLANTIS_ASSET_COOKER_EXECUTABLE) +
                    "\" --kind=cook-manifest --import-dir=\"" + importDir.string() +
                    "\" --cooked-dir=\"" + cookedDir.string() +
                    "\" --content-parent=\"" + dir.string() + "\"";
#ifdef _WIN32
  cmd = "\"" + cmd + "\"";
#endif
  REQUIRE(std::system(cmd.c_str()) == 0);

  std::ifstream catIn(importDir / "import.catalog.txt", std::ios::binary);
  const std::string catText((std::istreambuf_iterator<char>(catIn)), {});
  const auto records = atlantis::asset_system::parseAssetCatalogRecords(catText);
  REQUIRE(records.isOk());

  std::set<atlantis::asset_system::AssetGuid> cookedGuids;
  bool sawSrgb = false;
  bool sawUnorm = false;
  for (const auto& rec : records.value()) {
    cookedGuids.insert(rec.guid);
    if (rec.guid == expectedAlbedoGuid) {
      CHECK(rec.source.subKey == "embedded_image/0");
      const auto decoded = atlantis::asset_system::decodeTextureArtifact(gltf_test::readBytes(rec.artifact));
      REQUIRE(decoded.isOk());
      CHECK(decoded.value().colorSpace == atlantis::asset_system::TextureColorSpace::Srgb);
      sawSrgb = true;
    } else if (rec.guid == expectedNormalGuid) {
      CHECK(rec.source.subKey == "embedded_image/1");
      const auto decoded = atlantis::asset_system::decodeTextureArtifact(gltf_test::readBytes(rec.artifact));
      REQUIRE(decoded.isOk());
      CHECK(decoded.value().colorSpace == atlantis::asset_system::TextureColorSpace::Unorm);
      sawUnorm = true;
    }
  }
  CHECK(sawSrgb);
  CHECK(sawUnorm);
  const std::set<atlantis::asset_system::AssetGuid> predictedSet(predictedGuids.value().begin(),
                                                                 predictedGuids.value().end());
  CHECK(cookedGuids == predictedSet);
}

TEST_CASE("Binary GLB embedded image rejection guards and managed-path isolation (Spec 0240 R3)",
          "[gltf_importer][glb]") {
  const auto root = testImportRoot();

  SECTION("Dual Color + Data usage of one embedded image is rejected") {
    const fs::path dir = gltf_test::freshDirectory("glb_dual_role");
    GlbFixtureOptions opts;
    opts.image0Bytes = gltf_test::tinyWhitePng();
    opts.dualRoleSameImage = true;
    const fs::path glbPath = gltf_test::writeBinaryFile(dir / "dual.glb", buildGlbWithEmbeddedImages(opts));
    const auto res = importGltf(glbPath, dir, dir / "out", "dual", root);
    REQUIRE(res.isErr());
    CHECK(res.error() == GltfImportError::UnsupportedTextureFeature);
  }

  SECTION("Corrupt / non-PNG-JPEG embedded bytes are rejected") {
    const fs::path dir = gltf_test::freshDirectory("glb_bad_magic");
    GlbFixtureOptions opts;
    opts.image0Bytes = {'R', 'I', 'F', 'F', 0, 0, 0, 0, 'W', 'E', 'B', 'P'};
    opts.image0Mime = "image/webp";
    const fs::path glbPath = gltf_test::writeBinaryFile(dir / "bad.glb", buildGlbWithEmbeddedImages(opts));
    const auto res = importGltf(glbPath, dir, dir / "out", "bad", root);
    REQUIRE(res.isErr());
    CHECK(res.error() == GltfImportError::UnsupportedTextureFeature);
  }

  SECTION("MIME/magic mismatch is rejected") {
    const fs::path dir = gltf_test::freshDirectory("glb_mime_mismatch");
    GlbFixtureOptions opts;
    opts.image0Bytes = gltf_test::tinyWhitePng();
    opts.image0Mime = "image/jpeg";
    const fs::path glbPath = gltf_test::writeBinaryFile(dir / "mismatch.glb", buildGlbWithEmbeddedImages(opts));
    const auto res = importGltf(glbPath, dir, dir / "out", "mismatch", root);
    REQUIRE(res.isErr());
    CHECK(res.error() == GltfImportError::UnsupportedTextureFeature);
  }

  SECTION("Out-of-range embedded image bufferView is rejected") {
    const fs::path dir = gltf_test::freshDirectory("glb_oob_view");
    GlbFixtureOptions opts;
    opts.image0Bytes = gltf_test::tinyWhitePng();
    opts.outOfRangeImageView = true;
    const fs::path glbPath = gltf_test::writeBinaryFile(dir / "oob.glb", buildGlbWithEmbeddedImages(opts));
    const auto res = importGltf(glbPath, dir, dir / "out", "oob", root);
    REQUIRE(res.isErr());
    CHECK((res.error() == GltfImportError::MalformedGltf || res.error() == GltfImportError::OutOfRangeAccessor));
  }

  SECTION("Managed static-mesh import still rejects binary .glb") {
    const fs::path dir = gltf_test::freshDirectory("glb_managed_reject");
    GlbFixtureOptions opts;
    opts.image0Bytes = gltf_test::tinyWhitePng();
    const fs::path glbPath = gltf_test::writeBinaryFile(dir / "managed.glb", buildGlbWithEmbeddedImages(opts));
    const auto res = importGltf(glbPath, dir, dir / "out", "managed", root, std::nullopt,
                                /*managedStaticMesh=*/true, /*stableKeys=*/false, /*textured=*/false);
    REQUIRE(res.isErr());
    CHECK(res.error() == GltfImportError::MalformedGltf);
  }
}
