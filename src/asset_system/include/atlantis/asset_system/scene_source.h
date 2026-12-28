#pragma once

#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/asset_system/errors.h>
#include <atlantis/asset_system/scene_types.h>
#include <atlantis/result.h>

#include <cstdint>
#include <optional>
#include <string>
#include <string_view>
#include <vector>

namespace atlantis::asset_system {

// Plan 0015 Section D3: the authoring-facing, not-yet-cooked
// representation of one node -- node_id/parent are still author-
// assigned integers (not yet remapped to a dense array index, D4's own
// job), and a Renderable's mesh reference is still a logical-path
// string (not yet resolved to an AssetId, also D4's own job).
// Plan 0018 Section P6: materialLogicalPath is only ever set alongside
// meshLogicalPath -- the version-2 grammar has no token arrangement
// that produces "material without mesh" (a structural, not runtime,
// guarantee; decodeSceneArtifact() independently re-checks the same
// invariant at the binary level, since it must never trust a
// well-formed producer -- see scene_artifact.cpp's own
// MaterialWithoutRenderable check).
// Plan 0047 P9 (scene source v7): entityGuid is the node's persistent
// identity (guid=, right after node_id=); it may be nil here -- the parser
// checks syntax only, and cookScene() rejects a nil or duplicate one. The
// mesh=/material= references are AssetGuids (ADR-0097 D3).
struct ParsedSceneNode {
  std::uint32_t nodeId = 0;
  EntityGuid entityGuid;
  std::optional<std::uint32_t> parentNodeId;  // std::nullopt for "parent=none"
  DecodedTransform transform;
  std::optional<DecodedCamera> camera;
  std::optional<AssetGuid> meshAsset;
  std::optional<AssetGuid> materialAsset;
  DecodedRenderableEmissive emissiveOverride;
  bool planarReflection = false;
  std::optional<DecodedLight> light;  // Spec 0019 D3: standalone -- never
                                        // co-present with camera/mesh on the
                                        // same node, a structural grammar
                                        // guarantee (P2)
  std::string name;  // source8 label; legacy source7 maps to empty (Spec 0069)
  std::optional<AssetGuid> prefabOrigin{};  // source9, authoring only
  std::optional<std::string> prefabBaseline{};  // source10, authoring only
};

struct ParsedSceneSource {
  std::vector<ParsedSceneNode> nodes;               // declaration order
  std::optional<std::uint32_t> activeCameraNodeId;  // std::nullopt for "active_camera: none"
  std::optional<AssetGuid> environment{};  // source v11; absent inherits startup
  bool blackSkyBackground{false};
};

// Plan 0015 Section D3: parse/decode-error conditions specific to the
// authoring grammar itself -- distinct from SceneCookError (cookScene()'s
// own, coarser classification; every one of these folds into
// SceneCookError::SourceParseFailed there), mirroring
// SourceParseError's own already-Accepted relationship to CookError for
// the mesh pipeline exactly.
enum class SceneSourceParseError {
  UnknownSourceVersion,
  MissingField,
  FieldOrderMismatch,
  MalformedNumber,
  InvalidParentToken,
  InvalidComponentGroup,
  TrailingContent,
  // Spec 0019 D3/D11: a scene declaring more than 1 directional-kind or
  // more than 4 point-kind light nodes -- a whole-scene, post-node-
  // collection check, never a per-node one. A hard, structural error,
  // never a silent, deterministic truncation.
  TooManyLights,
  InvalidLocalShadowSelection,
  // Plan 0047 P9: a guid=, mesh= or material= value that is not a
  // canonical GUID (a nil mesh/material reference included).
  MalformedGuid,
  InvalidNodeName,
};

// Strict, fixed-field-order, plain-text grammar extending
// mesh_source.h's own established style (anchored-prefix field
// matching, std::from_chars numeric parsing, no general parser
// library). Never rejects node_count == 0 by itself -- that semantic
// judgment (EmptyScene) belongs to cookScene(), checked immediately
// after a successful parse (Plan 0015 Section D4), so this function
// can be tested and reasoned about purely as a grammar, independent of
// that one scene-level policy. Deliberately does NOT reject a
// non-finite (nan/inf) float value either -- unlike mesh_source.h's
// own parseMeshSource(), Plan 0015 Section D4 assigns that check to
// cookScene() itself (its own step 7, SceneCookError::NonFiniteValue),
// not to the grammar layer; a syntactically well-formed "nan"/"inf"
// token parses successfully here.
[[nodiscard]] atlantis::Result<ParsedSceneSource, SceneSourceParseError> parseSceneSource(std::string_view text);

// Plan 0049 P5 (Spec 0049 R5/R6, ruling Q2): the scene semantic version this
// serializer (source v8, bounded legacy-v7 reader) encodes -- see scene::kSemanticVersion in
// scene_semantic_schema.h. A semantic bump fails the conformance build until
// this declaration (and the format, per ADR-0045) follows.
inline constexpr std::uint32_t kSceneSourceSemanticVersion = 16;
inline constexpr std::uint32_t kSceneEnvironmentSemanticVersion = 3;
inline constexpr std::uint32_t kSceneEnvironmentSourceVersion = 11;
inline constexpr std::uint32_t kSceneLocalShadowSourceVersion = 12;
inline constexpr std::uint32_t kScenePlanarReflectionSourceVersion = 13;
inline constexpr std::uint32_t kSceneShadowGradeSourceVersion = 14;
inline constexpr std::uint32_t kSceneShadowDepthOffsetSourceVersion = 15;
inline constexpr std::uint32_t kSceneAmbientOcclusionSourceVersion = 16;
inline constexpr std::uint32_t kSceneTemporalAntialiasingSourceVersion = 17;
inline constexpr std::uint32_t kSceneScreenSpaceDiffuseGiSourceVersion = 18;
inline constexpr std::uint32_t kSceneLookLutSourceVersion = 19;
inline constexpr std::uint32_t kSceneDepthOfFieldSourceVersion = 20;
inline constexpr std::uint32_t kSceneShadowCoverageSourceVersion = 21;
inline constexpr std::uint32_t kSceneBlackSkySourceVersion = 22;
inline constexpr std::uint32_t kSceneShadowPcfSourceVersion = 23;
inline constexpr std::uint32_t kSceneLensSourceVersion = 24;
inline constexpr std::uint32_t kSceneAmbientOcclusionParamsSourceVersion = 25;
inline constexpr std::uint32_t kSceneShadowCascadesSourceVersion = 26;
inline constexpr std::uint32_t kSceneAreaLightEmissiveSourceVersion = 27;

// Serializes back to the exact grammar parseSceneSource() accepts. Lossless
// since Plan 0065 P1 (Spec 0065 Correction 2026-10-22; fixes Plan 0049 F5):
// every float is written in its shortest round-trip form (std::to_chars), and
// a camera's fog and bloom groups each unless it equals the no-group default,
// compared bit for bit (Spec 0065 second Correction), so parsing the text gives
// back every value bit for bit. It writes at most one
// of a node's mesh, camera and light -- the grammar's exclusivity; a source
// holding two is narrowed, which cookSceneToMemory() refuses
// (NotRepresentableInSource). Used by the glTF importer's overlay lines, the
// in-memory cook and save (ADR-0129 D4, ADR-0131 D2).
[[nodiscard]] std::string serializeSceneSource(const ParsedSceneSource& source);

}  // namespace atlantis::asset_system
