#include "import_command.h"

#include <atlantis/asset_system/asset_guid.h>

#include <filesystem>
#include <iostream>
#include <optional>
#include <string>

namespace fs = std::filesystem;

namespace {

[[nodiscard]] bool parseArgumentValue(int argc, char** argv, const std::string& name, std::string& valueOut) {
  const std::string prefix = "--" + name + "=";
  for (int i = 1; i < argc; ++i) {
    const std::string argument = argv[i];
    if (argument.rfind(prefix, 0) == 0) {
      valueOut = argument.substr(prefix.size());
      return true;
    }
  }
  return false;
}

}  // namespace

int main(int argc, char** argv) {
  std::string input;
  std::string outputDir;
  std::string name;
  std::string contentRoot;
  std::string catalogSource;
  std::string appendLib;
  const bool isAppendOnly = parseArgumentValue(argc, argv, "append-to-library", appendLib);
  std::string sourceGuidArg;
  const bool hasSourceGuid = parseArgumentValue(argc, argv, "source-guid", sourceGuidArg);
  if (!parseArgumentValue(argc, argv, "input", input) || !parseArgumentValue(argc, argv, "output-dir", outputDir) ||
      !parseArgumentValue(argc, argv, "name", name) || !parseArgumentValue(argc, argv, "content-root", contentRoot) ||
      (!parseArgumentValue(argc, argv, "catalog-source", catalogSource) && !(isAppendOnly && hasSourceGuid))) {
    std::cerr << "usage: atlantis_gltf_importer --input=<file.gltf> --output-dir=<dir> --name=<slug>"
                 " --content-root=<dir> --catalog-source=<asset_catalog.txt> [--overlay=<file.scene.txt>]\n";
    return 2;
  }
  if (isAppendOnly) {
    atlantis::asset_system::AssetGuid appendSourceGuid{};
    if (hasSourceGuid) {
      const auto parsed = atlantis::asset_system::parseAssetGuid(sourceGuidArg);
      if (parsed.isErr()) {
        std::cerr << "atlantis_gltf_importer: invalid --source-guid: " << sourceGuidArg << "\n";
        return 2;
      }
      appendSourceGuid = parsed.value();
    } else {
      const auto importRoot =
          atlantis::gltf_importer::resolveImportRoot(fs::path(catalogSource), fs::path(input), fs::path(contentRoot));
      if (importRoot.isErr()) {
        std::cerr << "atlantis_gltf_importer: " << atlantis::gltf_importer::gltfImportErrorMessage(importRoot.error())
                  << "\n";
        return 1;
      }
      appendSourceGuid = importRoot.value();
    }
    const auto appendRes = atlantis::gltf_importer::importAnimationOnlyGltf(
        fs::path(input), fs::path(contentRoot), fs::path(appendLib), fs::path(outputDir), name, appendSourceGuid);
    if (appendRes.isErr()) {
      std::cerr << "atlantis_gltf_importer: " << atlantis::gltf_importer::gltfImportErrorMessage(appendRes.error())
                << "\n";
      return 1;
    }
    std::cout << "atlantis_gltf_importer: animation-only append (" << appendRes.value().animationClipCount
              << " clips, skeleton=" << appendRes.value().skeletonSignature << ") -> " << outputDir << "\n";
    return 0;
  }
  // Plan 0047 P7: the glTF's own GUID, from its catalog-source entry.
  const auto importRoot =
      atlantis::gltf_importer::resolveImportRoot(fs::path(catalogSource), fs::path(input), fs::path(contentRoot));
  if (importRoot.isErr()) {
    std::cerr << "atlantis_gltf_importer: " << atlantis::gltf_importer::gltfImportErrorMessage(importRoot.error())
              << "\n";
    return 1;
  }
  // Plan 0046 Milestone 2 (ADR-0094 Decision 3): optional.
  std::string overlay;
  std::optional<fs::path> overlayPath;
  if (parseArgumentValue(argc, argv, "overlay", overlay)) overlayPath = fs::path(overlay);

  std::string managed;
  const bool managedStaticMesh = parseArgumentValue(argc, argv, "managed-static-mesh", managed);
  if (managedStaticMesh && managed != "on") return 2;
  std::string keyed;
  const bool stableKeys = parseArgumentValue(argc, argv, "managed-stable-keys", keyed);
  if (stableKeys && (!managedStaticMesh || keyed != "on")) return 2;
  std::string textured;
  const bool texturedGroup = parseArgumentValue(argc, argv, "managed-textured", textured);
  if (texturedGroup && (!stableKeys || textured != "on")) return 2;
  std::string existingLib;
  std::optional<fs::path> existingLibPath;
  if (parseArgumentValue(argc, argv, "existing-library", existingLib)) existingLibPath = fs::path(existingLib);

  const auto result = atlantis::gltf_importer::importGltf(fs::path(input), fs::path(contentRoot),
                                                                fs::path(outputDir), name, importRoot.value(),
                                                                overlayPath, managedStaticMesh, stableKeys, texturedGroup,
                                                                existingLibPath);
  if (result.isErr()) {
    std::cerr << "atlantis_gltf_importer: " << atlantis::gltf_importer::gltfImportErrorMessage(result.error())
              << "\n";
    return 1;
  }
  const auto& summary = result.value();
  std::cout << "atlantis_gltf_importer: " << summary.meshCount << " meshes, " << summary.totalVertices
            << " vertices, " << summary.totalIndices << " indices (" << summary.meshesOverU16Range
            << " over u16 range); handedness split: " << summary.splitVertices << " vertices duplicated in "
            << summary.meshesSplit << " meshes; degenerate-basis fallback: " << summary.degenerateFallbackVertices
            << " vertices in " << summary.meshesWithDegenerateFallback << " meshes; " << summary.materialCount
            << " materials (" << summary.materialsSpecGlossFormula << " spec-gloss formula, "
            << summary.materialsSpecGlossTextureFallback << " spec-gloss texture fallback, "
            << summary.materialsMetallicRoughness << " metallic-roughness; " << summary.materialsTransmission
            << " transmission, " << summary.materialsWhiteFallback << " white fallback), "
            << summary.texturesReferenced << " textures, " << summary.colorSpaceWarnings
            << " colour-space overrides; scene: " << summary.sceneNodeLines << " node lines (" << summary.sceneMeshLines
            << " mesh, " << summary.sceneLightLines << " light, " << summary.overlayNodeLines << " overlay), depth " << summary.sceneMaxDepth << " -> " << outputDir
            << "\n";
  return 0;
}
