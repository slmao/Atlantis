#include <atlantis/asset_system/asset_system_schema.h>

#include <array>
#include <cstddef>
#include <cstdint>
#include <string_view>
#include <type_traits>

#include <atlantis/asset_system/entity_ref.h>
#include <atlantis/asset_system/material_types.h>
#include <atlantis/asset_system/scene_semantic_types.h>

namespace atlantis::asset_system {

namespace {

using schema::EnumConstantDescriptor;
using schema::FieldDescriptor;
using schema::FieldFlags;
using schema::PrimitiveKind;
using schema::TypeDescriptor;
using schema::TypeKind;

// Byte offsets are only meaningful for standard-layout types (Spec 0048
// Non-functional). Checked here so the Android build verifies them too.
static_assert(std::is_standard_layout_v<MaterialAssetData>);
static_assert(std::is_standard_layout_v<EntityRef>);
static_assert(std::is_standard_layout_v<scene::Transform>);
static_assert(std::is_standard_layout_v<scene::CameraFog>);
static_assert(std::is_standard_layout_v<scene::CameraBloom>);
static_assert(std::is_standard_layout_v<scene::CameraShadowGrade>);
static_assert(std::is_standard_layout_v<scene::CameraAmbientOcclusion>);
static_assert(std::is_standard_layout_v<scene::Camera>);
static_assert(std::is_standard_layout_v<scene::Light>);
static_assert(std::is_standard_layout_v<scene::Renderable>);

// Plan 0048 P6 (rulings J2, J3): every field is Serializable; none is
// Editable (a cooked load result and a reference value); the material
// texture references use the 0 = none sentinel and are not Optional.
constexpr FieldFlags kData = FieldFlags::Serializable;
constexpr FieldFlags kAssetRef = FieldFlags::Serializable | FieldFlags::AssetReference;

constexpr FieldDescriptor primitive(std::string_view owner, std::string_view name, PrimitiveKind kind,
                                    FieldFlags flags, std::size_t offset, std::string_view targetAssetType = {}) {
  return {schema::fieldId(owner, name), name,  TypeKind::Primitive, kind,
          schema::TypeId{},             flags, static_cast<std::uint32_t>(offset), targetAssetType};
}

constexpr FieldDescriptor enumField(std::string_view owner, std::string_view name, std::string_view enumType,
                                    std::size_t offset) {
  return {schema::fieldId(owner, name), name,  TypeKind::Enum, PrimitiveKind{},
          schema::typeId(enumType),     kData, static_cast<std::uint32_t>(offset)};
}

constexpr TypeDescriptor structType(std::string_view name, std::span<const FieldDescriptor> fields,
                                    std::uint32_t version = 1) {
  return {schema::typeId(name), name, TypeKind::Struct, version, fields, {}};
}

constexpr TypeDescriptor enumType(std::string_view name, std::span<const EnumConstantDescriptor> constants) {
  return {schema::typeId(name), name, TypeKind::Enum, 1, {}, constants};
}

template <typename Enum>
constexpr EnumConstantDescriptor constant(std::string_view name, Enum value) {
  return {name, static_cast<std::int64_t>(value)};
}

constexpr std::string_view kMaterial = "asset_system::MaterialAssetData";
constexpr std::string_view kMaterialKind = "asset_system::MaterialKind";
constexpr std::string_view kTerrainTilingSpace = "asset_system::MaterialTerrainTilingSpace";
constexpr std::string_view kMirrorSwitch = "asset_system::MirrorBackfaceSwitch";
constexpr std::string_view kAlphaMode = "asset_system::MaterialAlphaMode";
constexpr std::string_view kSamplerFilter = "asset_system::MaterialSamplerFilter";
constexpr std::string_view kAddressMode = "asset_system::MaterialSamplerAddressMode";
constexpr std::string_view kEntityRef = "asset_system::EntityRef";

using M = MaterialAssetData;
constexpr std::array kMaterialFields{
    enumField(kMaterial, "kind", kMaterialKind, offsetof(M, kind)),
    primitive(kMaterial, "textureAsset", PrimitiveKind::UInt64, kAssetRef, offsetof(M, textureAsset)),
    enumField(kMaterial, "filter", kSamplerFilter, offsetof(M, filter)),
    enumField(kMaterial, "addressMode", kAddressMode, offsetof(M, addressMode)),
    primitive(kMaterial, "baseColorFactor", PrimitiveKind::Vec4Float32, kData, offsetof(M, baseColorFactor)),
    primitive(kMaterial, "metallicFactor", PrimitiveKind::Float32, kData, offsetof(M, metallicFactor)),
    primitive(kMaterial, "roughnessFactor", PrimitiveKind::Float32, kData, offsetof(M, roughnessFactor)),
    primitive(kMaterial, "normalMapTexture", PrimitiveKind::UInt64, kAssetRef, offsetof(M, normalMapTexture)),
    primitive(kMaterial, "clearcoatFactor", PrimitiveKind::Float32, kData, offsetof(M, clearcoatFactor)),
    primitive(kMaterial, "clearcoatRoughness", PrimitiveKind::Float32, kData, offsetof(M, clearcoatRoughness)),
    primitive(kMaterial, "sheenColor", PrimitiveKind::Vec3Float32, kData, offsetof(M, sheenColor)),
    primitive(kMaterial, "sheenRoughness", PrimitiveKind::Float32, kData, offsetof(M, sheenRoughness)),
    primitive(kMaterial, "anisotropyFactor", PrimitiveKind::Float32, kData, offsetof(M, anisotropyFactor)),
    primitive(kMaterial, "anisotropyRotation", PrimitiveKind::Float32, kData, offsetof(M, anisotropyRotation)),
    primitive(kMaterial, "emissiveFactor", PrimitiveKind::Vec3Float32, kData, offsetof(M, emissiveFactor)),
    enumField(kMaterial, "alphaMode", kAlphaMode, offsetof(M, alphaMode)),
    primitive(kMaterial, "alphaCutoff", PrimitiveKind::Float32, kData, offsetof(M, alphaCutoff)),
    primitive(kMaterial, "emissiveTexture", PrimitiveKind::UInt64, kAssetRef, offsetof(M, emissiveTexture)),
    primitive(kMaterial, "metallicRoughnessMap", PrimitiveKind::UInt64, kAssetRef, offsetof(M, metallicRoughnessMap)),
    primitive(kMaterial, "occlusionMap", PrimitiveKind::UInt64, kAssetRef, offsetof(M, occlusionMap)),
    enumField(kMaterial, "mirrorBackfaceNormal", kMirrorSwitch, offsetof(M, mirrorBackfaceNormal)),
    primitive(kMaterial, "macroTintMap", PrimitiveKind::UInt64, kAssetRef, offsetof(M, macroTintMap)),
    primitive(kMaterial, "layerAlbedoHeightAtlas", PrimitiveKind::UInt64, kAssetRef,
              offsetof(M, layerAlbedoHeightAtlas)),
    primitive(kMaterial, "layerNormalAtlas", PrimitiveKind::UInt64, kAssetRef, offsetof(M, layerNormalAtlas)),
    primitive(kMaterial, "layerArmAtlas", PrimitiveKind::UInt64, kAssetRef, offsetof(M, layerArmAtlas)),
    primitive(kMaterial, "layerTiling", PrimitiveKind::Vec4Float32, kData, offsetof(M, layerTiling)),
    primitive(kMaterial, "heightContrast", PrimitiveKind::Float32, kData, offsetof(M, heightContrast)),
    primitive(kMaterial, "macroStrength", PrimitiveKind::Float32, kData, offsetof(M, macroStrength)),
    primitive(kMaterial, "normalStrength", PrimitiveKind::Float32, kData, offsetof(M, normalStrength)),
    enumField(kMaterial, "tilingSpace", kTerrainTilingSpace, offsetof(M, tilingSpace)),
    primitive(kMaterial, "splatWeightMap1", PrimitiveKind::UInt64, kAssetRef, offsetof(M, splatWeightMap1)),
    primitive(kMaterial, "layerAlbedoHeightArray", PrimitiveKind::UInt64, kAssetRef,
              offsetof(M, layerAlbedoHeightArray)),
    primitive(kMaterial, "layerNormalArray", PrimitiveKind::UInt64, kAssetRef, offsetof(M, layerNormalArray)),
    primitive(kMaterial, "layerArmArray", PrimitiveKind::UInt64, kAssetRef, offsetof(M, layerArmArray)),
    primitive(kMaterial, "layerTilingHigh", PrimitiveKind::Vec4Float32, kData, offsetof(M, layerTilingHigh)),
    primitive(kMaterial, "layerCount", PrimitiveKind::UInt64, kData, offsetof(M, layerCount)),
    primitive(kMaterial, "antiTileStrength", PrimitiveKind::Float32, kData, offsetof(M, antiTileStrength)),
    primitive(kMaterial, "slopeTriplanarStrength", PrimitiveKind::Float32, kData, offsetof(M, slopeTriplanarStrength)),
    primitive(kMaterial, "slopeTriplanarThreshold", PrimitiveKind::Float32, kData,
              offsetof(M, slopeTriplanarThreshold)),
    primitive(kMaterial, "slopeLayerIndex", PrimitiveKind::UInt64, kData, offsetof(M, slopeLayerIndex)),
};

constexpr std::array kMaterialKindConstants{
    constant("UnlitTextured", MaterialKind::UnlitTextured), constant("LitTextured", MaterialKind::LitTextured),
    constant("PbrDirectLit", MaterialKind::PbrDirectLit),   constant("PbrClearcoat", MaterialKind::PbrClearcoat),
    constant("PbrSheen", MaterialKind::PbrSheen),           constant("PbrAnisotropic", MaterialKind::PbrAnisotropic),
    constant("PbrTerrainSplat", MaterialKind::PbrTerrainSplat),
    constant("PbrTerrainSplatArray", MaterialKind::PbrTerrainSplatArray),
};

constexpr std::array kTerrainTilingSpaceConstants{
    constant("WorldXz", MaterialTerrainTilingSpace::WorldXz),
    constant("MeshUv", MaterialTerrainTilingSpace::MeshUv),
};

constexpr std::array kMirrorConstants{
    constant("Off", MirrorBackfaceSwitch::Off),
    constant("On", MirrorBackfaceSwitch::On),
};

constexpr std::array kAlphaModeConstants{
    constant("Opaque", MaterialAlphaMode::Opaque),
    constant("Mask", MaterialAlphaMode::Mask),
    constant("Blend", MaterialAlphaMode::Blend),
    constant("Additive", MaterialAlphaMode::Additive),
};

constexpr std::array kSamplerFilterConstants{
    constant("Nearest", MaterialSamplerFilter::Nearest),
    constant("Linear", MaterialSamplerFilter::Linear),
};

constexpr std::array kAddressModeConstants{
    constant("Repeat", MaterialSamplerAddressMode::Repeat),
    constant("ClampToEdge", MaterialSamplerAddressMode::ClampToEdge),
};

constexpr std::array kEntityRefFields{
    primitive(kEntityRef, "scene", PrimitiveKind::AssetGuid, kAssetRef, offsetof(EntityRef, scene)),
    primitive(kEntityRef, "entity", PrimitiveKind::EntityGuid, FieldFlags::Serializable | FieldFlags::EntityReference,
              offsetof(EntityRef, entity)),
};

// Plan 0049 P2 (Spec 0049 R1, rulings Q6, J6, J7): the authoring scene's
// semantic component types. Every field is Serializable only; Renderable's
// references are AssetGuids. Vectors are std::array<float, 3>.
constexpr FieldDescriptor structField(std::string_view owner, std::string_view name, std::string_view structType,
                                      std::size_t offset) {
  return {schema::fieldId(owner, name),   name,  TypeKind::Struct, PrimitiveKind{},
          schema::typeId(structType),     kData, static_cast<std::uint32_t>(offset)};
}

constexpr std::string_view kSceneTransform = "asset_system::scene::Transform";
constexpr std::string_view kSceneCamera = "asset_system::scene::Camera";
constexpr std::string_view kSceneCameraFog = "asset_system::scene::CameraFog";
constexpr std::string_view kSceneDepthOfField = "asset_system::scene::CameraDepthOfField";
constexpr std::string_view kDepthOfFieldSwitch = "asset_system::scene::DepthOfFieldSwitch";
constexpr std::string_view kSceneCameraLens = "asset_system::scene::CameraLens";
constexpr std::string_view kVignetteRoundedSwitch = "asset_system::scene::VignetteRoundedSwitch";
constexpr std::string_view kSceneCameraAmbientOcclusion = "asset_system::scene::CameraAmbientOcclusion";
constexpr std::string_view kSceneShadowGrade = "asset_system::scene::CameraShadowGrade";
constexpr std::string_view kShadowGradeSwitch = "asset_system::scene::ShadowGradeSwitch";
constexpr std::string_view kAmbientOcclusionSwitch = "asset_system::scene::AmbientOcclusionSwitch";
constexpr std::string_view kTemporalAntialiasingSwitch = "asset_system::scene::TemporalAntialiasingSwitch";
constexpr std::string_view kScreenSpaceDiffuseGiSwitch = "asset_system::scene::ScreenSpaceDiffuseGiSwitch";
constexpr std::string_view kSceneCameraBloom = "asset_system::scene::CameraBloom";
constexpr std::string_view kSceneRenderable = "asset_system::scene::Renderable";
constexpr std::string_view kSceneLight = "asset_system::scene::Light";
constexpr std::string_view kSceneLightKind = "asset_system::scene::LightKind";
constexpr std::string_view kPlanarReflectionSwitch = "asset_system::scene::PlanarReflectionSwitch";
constexpr std::string_view kEmissiveOverrideSwitch = "asset_system::scene::EmissiveOverrideSwitch";
constexpr std::string_view kLocalShadowSwitch = "asset_system::scene::LocalShadowSwitch";
constexpr std::string_view kShadowPcfSwitch = "asset_system::scene::ShadowPcfSwitch";
constexpr std::string_view kAreaTwoSidedSwitch = "asset_system::scene::AreaTwoSidedSwitch";
constexpr std::string_view kAreaEmissionMode = "asset_system::scene::AreaEmissionMode";

constexpr std::array kSceneTransformFields{
    primitive(kSceneTransform, "localPosition", PrimitiveKind::Vec3Float32, kData,
              offsetof(scene::Transform, localPosition)),
    primitive(kSceneTransform, "localEulerAnglesRadians", PrimitiveKind::Vec3Float32, kData,
              offsetof(scene::Transform, localEulerAnglesRadians)),
    primitive(kSceneTransform, "localScale", PrimitiveKind::Vec3Float32, kData,
              offsetof(scene::Transform, localScale)),
};

constexpr std::array kSceneCameraFields{
    primitive(kSceneCamera, "fovYRadians", PrimitiveKind::Float32, kData, offsetof(scene::Camera, fovYRadians)),
    primitive(kSceneCamera, "nearZ", PrimitiveKind::Float32, kData, offsetof(scene::Camera, nearZ)),
    primitive(kSceneCamera, "farZ", PrimitiveKind::Float32, kData, offsetof(scene::Camera, farZ)),
    primitive(kSceneCamera, "exposureCompensationEv", PrimitiveKind::Float32, kData,
              offsetof(scene::Camera, exposureCompensationEv)),
    structField(kSceneCamera, "fog", kSceneCameraFog, offsetof(scene::Camera, fog)),
    structField(kSceneCamera, "bloom", kSceneCameraBloom, offsetof(scene::Camera, bloom)),
    structField(kSceneCamera, "shadowGrade", kSceneShadowGrade, offsetof(scene::Camera, shadowGrade)),
    enumField(kSceneCamera, "ambientOcclusion", kAmbientOcclusionSwitch, offsetof(scene::Camera, ambientOcclusion)),
    enumField(kSceneCamera, "temporalAntialiasing", kTemporalAntialiasingSwitch,
              offsetof(scene::Camera, temporalAntialiasing)),
    enumField(kSceneCamera, "screenSpaceDiffuseGi", kScreenSpaceDiffuseGiSwitch,
              offsetof(scene::Camera, screenSpaceDiffuseGi)),
    primitive(kSceneCamera, "lookLutAsset", PrimitiveKind::AssetGuid, kAssetRef | FieldFlags::Optional,
              offsetof(scene::Camera, lookLutAsset), "texture"),
    primitive(kSceneCamera, "lookLutStrength", PrimitiveKind::Float32, kData, offsetof(scene::Camera, lookLutStrength)),
    structField(kSceneCamera, "depthOfField", kSceneDepthOfField, offsetof(scene::Camera, depthOfField)),
    structField(kSceneCamera, "lens", kSceneCameraLens, offsetof(scene::Camera, lens)),
    structField(kSceneCamera, "ambientOcclusionParams", kSceneCameraAmbientOcclusion,
                offsetof(scene::Camera, ambientOcclusionParams)),
};

constexpr std::array kSceneCameraFogFields{
    primitive(kSceneCameraFog, "color", PrimitiveKind::Vec3Float32, kData, offsetof(scene::CameraFog, color)),
    primitive(kSceneCameraFog, "density", PrimitiveKind::Float32, kData, offsetof(scene::CameraFog, density)),
    primitive(kSceneCameraFog, "height", PrimitiveKind::Float32, kData, offsetof(scene::CameraFog, height)),
    primitive(kSceneCameraFog, "heightFalloff", PrimitiveKind::Float32, kData,
              offsetof(scene::CameraFog, heightFalloff)),
    primitive(kSceneCameraFog, "maxOpacity", PrimitiveKind::Float32, kData, offsetof(scene::CameraFog, maxOpacity)),
};

constexpr std::array kDepthOfFieldFields{
    enumField(kSceneDepthOfField, "mode", kDepthOfFieldSwitch, offsetof(scene::CameraDepthOfField, mode)),
    primitive(kSceneDepthOfField, "focusDistance", PrimitiveKind::Float32, kData, offsetof(scene::CameraDepthOfField, focusDistance)),
    primitive(kSceneDepthOfField, "farTransition", PrimitiveKind::Float32, kData, offsetof(scene::CameraDepthOfField, farTransition)),
    primitive(kSceneDepthOfField, "farBlurRadius", PrimitiveKind::Float32, kData, offsetof(scene::CameraDepthOfField, farBlurRadius)),
};
constexpr std::array kDepthOfFieldConstants{
    constant("Off", scene::DepthOfFieldSwitch::Off), constant("On", scene::DepthOfFieldSwitch::On),
};
constexpr std::array kCameraLensFields{
    primitive(kSceneCameraLens, "vignetteIntensity", PrimitiveKind::Float32, kData,
              offsetof(scene::CameraLens, vignetteIntensity)),
    primitive(kSceneCameraLens, "vignetteSmoothness", PrimitiveKind::Float32, kData,
              offsetof(scene::CameraLens, vignetteSmoothness)),
    primitive(kSceneCameraLens, "vignetteRoundness", PrimitiveKind::Float32, kData,
              offsetof(scene::CameraLens, vignetteRoundness)),
    enumField(kSceneCameraLens, "vignetteRounded", kVignetteRoundedSwitch,
              offsetof(scene::CameraLens, vignetteRounded)),
    primitive(kSceneCameraLens, "chromaticAberrationIntensity", PrimitiveKind::Float32, kData,
              offsetof(scene::CameraLens, chromaticAberrationIntensity)),
};
constexpr std::array kVignetteRoundedConstants{
    constant("Off", scene::VignetteRoundedSwitch::Off), constant("On", scene::VignetteRoundedSwitch::On),
};
constexpr std::array kCameraAmbientOcclusionFields{
    primitive(kSceneCameraAmbientOcclusion, "intensity", PrimitiveKind::Float32, kData,
              offsetof(scene::CameraAmbientOcclusion, intensity)),
    primitive(kSceneCameraAmbientOcclusion, "radius", PrimitiveKind::Float32, kData,
              offsetof(scene::CameraAmbientOcclusion, radius)),
    primitive(kSceneCameraAmbientOcclusion, "maxRadiusPixels", PrimitiveKind::Float32, kData,
              offsetof(scene::CameraAmbientOcclusion, maxRadiusPixels)),
};
constexpr std::array kShadowGradeFields{
    enumField(kSceneShadowGrade, "mode", kShadowGradeSwitch, offsetof(scene::CameraShadowGrade, mode)),
    primitive(kSceneShadowGrade, "strength", PrimitiveKind::Float32, kData, offsetof(scene::CameraShadowGrade, strength)),
    primitive(kSceneShadowGrade, "lower", PrimitiveKind::Float32, kData, offsetof(scene::CameraShadowGrade, lower)),
    primitive(kSceneShadowGrade, "upper", PrimitiveKind::Float32, kData, offsetof(scene::CameraShadowGrade, upper)),
};
constexpr std::array kAmbientOcclusionConstants{
    constant("Off", scene::AmbientOcclusionSwitch::Off), constant("On", scene::AmbientOcclusionSwitch::On),
};
constexpr std::array kTemporalAntialiasingConstants{
    constant("Off", scene::TemporalAntialiasingSwitch::Off), constant("On", scene::TemporalAntialiasingSwitch::On),
};
constexpr std::array kScreenSpaceDiffuseGiConstants{
    constant("Off", scene::ScreenSpaceDiffuseGiSwitch::Off), constant("On", scene::ScreenSpaceDiffuseGiSwitch::On),
};
constexpr std::array kShadowGradeConstants{
    constant("Off", scene::ShadowGradeSwitch::Off), constant("On", scene::ShadowGradeSwitch::On),
};

constexpr std::array kSceneCameraBloomFields{
    primitive(kSceneCameraBloom, "strength", PrimitiveKind::Float32, kData, offsetof(scene::CameraBloom, strength)),
    primitive(kSceneCameraBloom, "threshold", PrimitiveKind::Float32, kData,
              offsetof(scene::CameraBloom, threshold)),
};

constexpr std::array kSceneRenderableFields{
    primitive(kSceneRenderable, "meshAsset", PrimitiveKind::AssetGuid, kAssetRef,
              offsetof(scene::Renderable, meshAsset), "mesh"),
    primitive(kSceneRenderable, "materialAsset", PrimitiveKind::AssetGuid, kAssetRef | FieldFlags::Optional,
              offsetof(scene::Renderable, materialAsset), "material"),
    enumField(kSceneRenderable, "planarReflection", kPlanarReflectionSwitch,
              offsetof(scene::Renderable, planarReflection)),
    enumField(kSceneRenderable, "emissiveOverride", kEmissiveOverrideSwitch,
              offsetof(scene::Renderable, emissiveOverride)),
    primitive(kSceneRenderable, "emissiveColor", PrimitiveKind::Vec3Float32, kData,
              offsetof(scene::Renderable, emissiveColor)),
};

constexpr std::array kSceneLightFields{
    enumField(kSceneLight, "kind", kSceneLightKind, offsetof(scene::Light, kind)),
    primitive(kSceneLight, "color", PrimitiveKind::Vec3Float32, kData, offsetof(scene::Light, color)),
    primitive(kSceneLight, "intensity", PrimitiveKind::Float32, kData, offsetof(scene::Light, intensity)),
    primitive(kSceneLight, "range", PrimitiveKind::Float32, kData, offsetof(scene::Light, range)),
    enumField(kSceneLight, "castLocalShadow", kLocalShadowSwitch, offsetof(scene::Light, castLocalShadow)),
    primitive(kSceneLight, "shadowDepthOffset", PrimitiveKind::Float32, kData, offsetof(scene::Light, shadowDepthOffset)),
    primitive(kSceneLight, "shadowWidth", PrimitiveKind::Float32, kData, offsetof(scene::Light, shadowWidth)),
    enumField(kSceneLight, "shadowPcf", kShadowPcfSwitch, offsetof(scene::Light, shadowPcf)),
    primitive(kSceneLight, "shadowCascadeDistance", PrimitiveKind::Float32, kData,
              offsetof(scene::Light, shadowCascadeDistance)),
    primitive(kSceneLight, "areaWidth", PrimitiveKind::Float32, kData, offsetof(scene::Light, areaWidth)),
    primitive(kSceneLight, "areaHeight", PrimitiveKind::Float32, kData, offsetof(scene::Light, areaHeight)),
    enumField(kSceneLight, "areaTwoSided", kAreaTwoSidedSwitch, offsetof(scene::Light, areaTwoSided)),
    enumField(kSceneLight, "areaMode", kAreaEmissionMode, offsetof(scene::Light, areaMode)),
};

constexpr std::array kSceneLightKindConstants{
    constant("Directional", scene::LightKind::Directional),
    constant("Point", scene::LightKind::Point),
    constant("Area", scene::LightKind::Area),
};

constexpr std::array kAreaTwoSidedSwitchConstants{
    constant("Off", scene::AreaTwoSidedSwitch::Off),
    constant("On", scene::AreaTwoSidedSwitch::On),
};

constexpr std::array kAreaEmissionModeConstants{
    constant("DirectAndGi", scene::AreaEmissionMode::DirectAndGi),
    constant("GiOnly", scene::AreaEmissionMode::GiOnly),
    constant("DirectOnly", scene::AreaEmissionMode::DirectOnly),
};

constexpr std::array kEmissiveOverrideSwitchConstants{
    constant("Off", scene::EmissiveOverrideSwitch::Off),
    constant("On", scene::EmissiveOverrideSwitch::On),
};

constexpr std::array kPlanarReflectionSwitchConstants{
    constant("Off", scene::PlanarReflectionSwitch::Off),
    constant("On", scene::PlanarReflectionSwitch::On),
};

constexpr std::array kLocalShadowSwitchConstants{
    constant("Off", scene::LocalShadowSwitch::Off),
    constant("On", scene::LocalShadowSwitch::On),
};

constexpr std::array kShadowPcfSwitchConstants{
    constant("Off", scene::ShadowPcfSwitch::Off),
    constant("On", scene::ShadowPcfSwitch::On),
};

constexpr std::array kAssetSystemSchema{
    structType(kMaterial, kMaterialFields, 4),
    enumType(kMaterialKind, kMaterialKindConstants),
    enumType(kAlphaMode, kAlphaModeConstants),
    enumType(kSamplerFilter, kSamplerFilterConstants),
    enumType(kAddressMode, kAddressModeConstants),
    structType(kEntityRef, kEntityRefFields),
    structType(kSceneTransform, kSceneTransformFields),
    structType(kSceneCamera, kSceneCameraFields, 7),
    structType(kSceneDepthOfField, kDepthOfFieldFields),
    enumType(kDepthOfFieldSwitch, kDepthOfFieldConstants),
    structType(kSceneCameraLens, kCameraLensFields),
    enumType(kVignetteRoundedSwitch, kVignetteRoundedConstants),
    structType(kSceneCameraAmbientOcclusion, kCameraAmbientOcclusionFields),
    structType(kSceneShadowGrade, kShadowGradeFields),
    enumType(kShadowGradeSwitch, kShadowGradeConstants),
    enumType(kAmbientOcclusionSwitch, kAmbientOcclusionConstants),
    enumType(kTemporalAntialiasingSwitch, kTemporalAntialiasingConstants),
    enumType(kScreenSpaceDiffuseGiSwitch, kScreenSpaceDiffuseGiConstants),
    structType(kSceneCameraFog, kSceneCameraFogFields),
    structType(kSceneCameraBloom, kSceneCameraBloomFields),
    structType(kSceneRenderable, kSceneRenderableFields, 3),
    structType(kSceneLight, kSceneLightFields, 6),
    enumType(kSceneLightKind, kSceneLightKindConstants),
    enumType(kAreaTwoSidedSwitch, kAreaTwoSidedSwitchConstants),
    enumType(kAreaEmissionMode, kAreaEmissionModeConstants),
    enumType(kLocalShadowSwitch, kLocalShadowSwitchConstants),
    enumType(kPlanarReflectionSwitch, kPlanarReflectionSwitchConstants),
    enumType(kEmissiveOverrideSwitch, kEmissiveOverrideSwitchConstants),
    enumType(kMirrorSwitch, kMirrorConstants),
    enumType(kShadowPcfSwitch, kShadowPcfSwitchConstants),
    enumType(kTerrainTilingSpace, kTerrainTilingSpaceConstants),
};

static_assert(schema::isWellFormed(kAssetSystemSchema));

}  // namespace

std::span<const schema::TypeDescriptor> assetSystemSchema() noexcept { return kAssetSystemSchema; }

}  // namespace atlantis::asset_system
