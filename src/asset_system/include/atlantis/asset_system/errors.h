#pragma once

namespace atlantis::asset_system {

// Plan 0012 Section D6. Every recoverable error this module returns is
// one of these enumerators, wrapped in atlantis::Result<T, E> -- never
// an exception. I/O failure, version incompatibility, and content
// failure are always distinct enumerators, never collapsed together.

enum class LogicalPathError {
  EmptyPath,
  AbsolutePathRejected,
  DriveLetterRejected,
  EscapesAssetRoot,
  DisallowedCharacter,
};

enum class SourceParseError {
  UnknownSourceVersion,
  MissingField,
  FieldOrderMismatch,
  MalformedNumber,
  NonFiniteFloat,
  CountMismatch,
  IndexOutOfRange,
  IndexCountNotMultipleOfThree,
  VertexCountOutOfRange,
  TrailingContent,
  // Plan 0020 Section P7/Spec 0020 D3: a normal vector's own three
  // components are all finite (NonFiniteFloat, above, already covers
  // NaN/Inf) but its own length-squared falls outside [0.9801, 1.0201]
  // -- a genuinely new failure kind no existing enumerator represents
  // ("finite but wrong magnitude"), confirmed by direct inspection of
  // every enumerator above before adding this one.
  NonUnitNormal,
};

enum class MetadataParseError {
  UnknownMetadataVersion,
  WrongLineCount,
  FieldNameMismatch,
  MalformedValue,
};

enum class ArtifactDecodeError {
  TooSmallForHeader,
  BadMagic,
  UnknownSchemaVersion,
  UnsupportedVertexStride,
  InconsistentOffsets,
  SizeMismatch,
  VertexCountOutOfRange,
  IndexCountNotMultipleOfThree,
  IndexOutOfRange,
  NonFiniteFloat,
  // Plan 0020 Section P7/Spec 0020 D3: the decode-time twin of
  // SourceParseError::NonUnitNormal above -- independently re-derived
  // from the artifact's own bytes, never trusting a well-formed cooker.
  NonUnitNormal,
  // Plan 0029 Section P2/ADR-0073 Decision item 6: the decode-time
  // twins of the tangent attribute's own three well-formedness checks
  // -- independently re-derived from the artifact's own bytes, never
  // trusting a well-formed cooker.
  NonUnitTangent,
  NonOrthogonalTangent,
  InvalidTangentHandedness,
};

enum class AssetLoadError {
  ArtifactFileUnreadable,
  MetadataFileUnreadable,
  ArtifactDecodeFailed,
  MetadataParseFailed,
  MetadataArtifactMismatch,
  // Spec 0039 ruling O1 / ADR-0086 Decision item 6: a schema-5 artifact
  // whose vertex count would allow an index value above
  // kMaxDrawableVertexCount's ceiling. Named, not folded into
  // ArtifactDecodeFailed, because the artifact is perfectly well-formed
  // -- it is simply larger than the index range the engine guarantees it
  // can draw, and a caller should be able to tell those apart.
  IndexValueExceedsDrawableRange,
};

enum class CookError {
  SourceFileUnreadable,
  SourceParseFailed,
  LogicalPathInvalid,
  ArtifactWriteFailed,
  MetadataWriteFailed,
  // Plan 0029 Section P2/ADR-0073 Decision items 4a/5: generateTangents()'s
  // whole-mesh failure causes. DegenerateTangentBasis is no longer
  // returned: since ADR-0073's Amendment of 2026-09-19 a vertex whose
  // accumulated tangent fails the orthogonalization epsilon takes the
  // item 4a axis fallback instead. The enumerator is kept so existing
  // exhaustive switches (the cooker's message table) stay unchanged.
  // TangentHandednessConflict fires when two valid (geometrically- and
  // UV-non-degenerate) contributions at the same vertex disagree in
  // h_face sign -- a real chirality conflict, never an artifact of a
  // degenerate triangle's own arbitrary tie-broken sign (ADR-0073's own
  // Accepted Correction, 2026-09-06).
  DegenerateTangentBasis,
  TangentHandednessConflict,
};

// Plan 0015 Section D2 / ADR-0053 (including its own Human Review
// Correction, 2026-08-23): cookScene()'s own validation conditions.
// EmptyScene (node_count == 0) is checked before any of the
// per-node/reference conditions below -- ValidatedSceneData has no
// public default constructor, so this is the check that makes an
// "empty but valid" scene structurally unreachable.
enum class SceneCookError {
  SourceFileUnreadable,
  SourceParseFailed,
  EmptyScene,
  DuplicateNodeId,
  UndeclaredParentReference,
  ParentCycle,
  UndeclaredActiveCameraReference,
  ActiveCameraMissingCamera,
  NonFiniteValue,
  ArtifactWriteFailed,
  MetadataWriteFailed,
  // Plan 0047 P9 (ADR-0097 D5): a node's EntityGuid is nil, or two nodes
  // of one scene share one.
  NilEntityGuid,
  DuplicateEntityGuid,
  // Plan 0065 P1 (Spec 0065 Correction 2026-10-22): cookSceneToMemory() only --
  // the document does not come back unchanged from its own source text (for
  // example a camera and a light on one node, which the grammar cannot hold),
  // so it is refused rather than narrowed.
  NotRepresentableInSource,
  // Spec 0074: the parsed scene exceeds the existing artifact capacity.
  NodeCountOutOfRange,
};

// decodeScene()'s own conditions -- never assumes a well-formed cooker
// output, independently re-derives every SceneCookError condition from
// the artifact's own bytes. Combines ArtifactDecodeError's own
// binary-decode granularity with AssetLoadError's own I/O/metadata-
// cross-check granularity into one enum, because decodeScene() is a
// single function playing both roles at once.
enum class SceneArtifactDecodeError {
  ArtifactUnreadable,
  MetadataUnreadable,
  TooSmallForHeader,
  BadMagic,
  UnknownSchemaVersion,
  InconsistentOffsets,
  SizeMismatch,
  EmptyScene,
  NodeCountOutOfRange,
  OutOfRangeParentIndex,
  CyclicParent,
  OutOfRangeActiveCameraIndex,
  ActiveCameraMissingCamera,
  NonFiniteValue,
  MetadataParseFailed,
  MetadataArtifactMismatch,
  // Plan 0018 Section P7: has_material != 0 && has_renderable == 0 -- a
  // structurally-impossible combination of two independent flags no
  // existing enumerator covers. cookScene() itself can never produce
  // this (the grammar has no token arrangement that yields "material
  // without mesh," Plan 0018 Section P6), but decodeSceneArtifact()
  // must never trust a well-formed producer -- mirrors
  // hasCycleByIndex()'s own "never trust the cooker" ethos.
  MaterialWithoutRenderable,
  // Plan 0047 P9 (ADR-0097 D5): every node's EntityGuid is non-nil and
  // unique within its scene, re-checked from the artifact's own bytes.
  NilEntityGuid,
  DuplicateEntityGuid,
  // Spec 0019 D3/D11: the decode-time twin of
  // SceneSourceParseError::TooManyLights above -- independently
  // re-derived from the artifact's own bytes, never trusting a
  // well-formed cooker.
  TooManyLights,
  // Spec 0074: existing component exclusivity and reserved-zero reference
  // contracts, checked after the preceding artifact validations.
  ConflictingComponents,
  ZeroAssetReference,
  InvalidEnvironmentGuid,
  InvalidLocalShadowSelection,
};

// Plan 0016 Section D8: cookTexture()'s own validation conditions --
// mirrors cookStaticMesh()'s own established set (Spec 0016 Human
// Review item 9's own explicit checked-arithmetic requirement is what
// SourceOverflow guards). A single AtomicWriteFailed, unlike CookError's
// own separate Artifact/MetadataWriteFailed pair -- cookTexture()'s own
// two atomic writes (artifact, metadata) are not independently
// distinguished by this enum. LogicalPathInvalid added by Plan 0016's
// own "Human Review Correction -- 2026-08-24": cookTexture() now
// normalizes its own logicalPathInput exactly like cookStaticMesh()
// does, so it needs the matching rejection case -- named to match
// CookError::LogicalPathInvalid exactly, not a new naming convention.
enum class TextureCookError {
  InvalidLookLut,
  ZeroDimension,
  DimensionExceedsMaximum,
  SourceOverflow,
  LogicalPathInvalid,
  AtomicWriteFailed,
  // Spec 0038: BC7 block-compressed texture cooking (cookTextureBc7()).
  NonAlignedDimensions,   // base mip width/height not a multiple of 4
  BlockDataSizeMismatch,  // blockByteCount != the mip chain's byte count
  // Spec 0045: mipCount 0, or more levels than the dimensions have.
  InvalidMipCount,
  // Spec 0336: Texture2DArray layer count outside 1..kMaxTextureArrayLayers.
  InvalidArrayLayerCount,
};

// decodeTextureArtifact()'s own conditions -- never assumes a
// well-formed cooker output, independently re-derives every
// TextureCookError-adjacent condition from the artifact's own bytes.
enum class TextureArtifactDecodeError {
  BadMagic,
  UnsupportedSchemaVersion,
  TruncatedHeader,
  InconsistentPixelDataSize,
  DimensionExceedsMaximum,
  UnknownFormat,
  UnsupportedMipCount,  // 0, or more levels than the dimensions have (Spec 0045)
  // Spec 0038 (schema v2's appended data_layout field).
  UnknownDataLayout,
  NonAlignedDimensions,  // Bc7 layout with a non-4-aligned base mip
  UnsupportedArrayLayerCount,
};

enum class TextureLoadError {
  ArtifactDecodeFailed,  // wraps TextureArtifactDecodeError, including a
                          // failed artifact file read
  MetadataParseFailed,
  MetadataArtifactMismatch,
  MetadataReadFailed,
};

enum class EnvironmentArtifactDecodeError {
  TruncatedHeader,
  BadMagic,
  UnsupportedSchemaVersion,
  InvalidDimensions,
  InvalidMipCount,
  InconsistentPayloadLayout,
  SizeOverflow,
  NonFiniteValue,
};

enum class EnvironmentLoadError {
  ArtifactFileUnreadable,
  MetadataFileUnreadable,
  ArtifactDecodeFailed,
  MetadataParseFailed,
  MetadataArtifactMismatch,
};

enum class EnvironmentCookError {
  LogicalPathInvalid,
  InvalidSourceDimensions,
  SourceSizeOverflow,
  NonFiniteSourceValue,
  NegativeSourceValue,
  OutputValueOverflow,
  AtomicWriteFailed,
};

// Plan 0018 Section P2: cookMaterial()'s own validation conditions --
// mirrors TextureCookError's own shape exactly. LogicalPathInvalid is a
// reused name, matching CookError/TextureCookError's own precedent of a
// same-named enumerator per format.
//
// Deviation from Plan 0018 Section P2 (mechanical, disclosed, no
// architectural effect): the Plan's own error-domain accounting also
// named a cook-time UnknownMaterialKind. Implementation found this
// enumerator is never actually reachable -- parseMaterialSource()
// already rejects any unrecognized "kind:" token at the grammar level
// (MaterialSourceParseError::UnknownKind) before a ParsedMaterialSource
// is ever constructed, and MaterialKind has exactly one enumerator this
// round, so cookMaterial() can never observe an "unknown" MaterialKind
// value. Kept out per this codebase's own "no speculative abstraction"
// convention (AGENTS.md) rather than shipped as untestable dead code;
// the decode-time MaterialArtifactDecodeError::UnknownMaterialKind
// below is genuinely reachable (an untrusted artifact byte buffer) and
// is unaffected.
// BaseColorFactorOutOfRange/MaterialFactorOutOfRange added by Plan 0023
// Milestone 1 (ADR-0066 item 5): baseColorFactor's four components and
// metallicFactor/roughnessFactor must each be finite and in [0, 1] --
// checked at cook time here, and independently re-checked at decode
// time (MaterialArtifactDecodeError, below) against the artifact's own
// decoded bytes, never trusted from a well-formed cooker output alone.
enum class MaterialCookError {
  SourceFileUnreadable,
  SourceParseFailed,
  LogicalPathInvalid,
  AtomicWriteFailed,
  BaseColorFactorOutOfRange,
  MaterialFactorOutOfRange,
  // Plan 0041 Milestone 1 (Spec 0041 R2, ADR-0089 Decision 2): an
  // emissive_factor component that is not finite or lies outside
  // [0, 65504] -- its own error because its range is not [0, 1].
  EmissiveFactorOutOfRange,
};

// decodeMaterialArtifact()'s own conditions -- never assumes a
// well-formed cooker output, independently re-derives every
// MaterialCookError-adjacent condition from the artifact's own bytes.
// UnexpectedSize is new: unlike the texture artifact's own variable
// pixel payload, Material's record is fixed-size (56 bytes, Plan 0023
// Milestone 1) by schema version alone, so any size other than exactly
// 56 is corruption, not merely "too small" -- including a real, old,
// 32-byte schema-version-1 artifact. BaseColorFactorOutOfRange/
// MaterialFactorOutOfRange (Plan 0023 Milestone 1, ADR-0066 item 5)
// mirror MaterialCookError's own two new enumerators, independently
// re-checked here against the decoded bytes.
enum class MaterialArtifactDecodeError {
  BadMagic,
  UnsupportedSchemaVersion,
  TruncatedHeader,
  UnexpectedSize,
  UnknownMaterialKind,
  UnknownFilter,
  UnknownAddressMode,
  BaseColorFactorOutOfRange,
  MaterialFactorOutOfRange,
  // Plan 0041 Milestone 1: mirrors MaterialCookError::EmissiveFactorOutOfRange,
  // independently re-checked against the decoded bytes.
  EmissiveFactorOutOfRange,
  // Plan 0042 Milestone 1: an alpha_mode field that is not 0/1/2
  // (Opaque/Mask/Blend), mirroring UnknownMaterialKind. An out-of-range
  // alpha_cutoff is MaterialFactorOutOfRange.
  UnknownAlphaMode,
};

enum class MaterialLoadError {
  ArtifactFileUnreadable,
  MetadataFileUnreadable,
  ArtifactDecodeFailed,
  MetadataParseFailed,
  MetadataArtifactMismatch,
};

}  // namespace atlantis::asset_system
