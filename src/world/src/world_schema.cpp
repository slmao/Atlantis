#include <atlantis/world/world_schema.h>

#include <array>
#include <cstddef>
#include <cstdint>
#include <string_view>
#include <type_traits>

#include <atlantis/world/camera.h>
#include <atlantis/world/light.h>
#include <atlantis/world/renderable.h>
#include <atlantis/world/transform.h>
#include <atlantis/world/world_matrix.h>

namespace atlantis::world {

namespace {

using schema::EnumConstantDescriptor;
using schema::FieldDescriptor;
using schema::FieldFlags;
using schema::PrimitiveKind;
using schema::TypeDescriptor;
using schema::TypeKind;

// Byte offsets are only meaningful for standard-layout types (Spec 0048
// Non-functional). Checked here so the Android build verifies them too.
static_assert(std::is_standard_layout_v<Transform>);
static_assert(std::is_standard_layout_v<CameraFog>);
static_assert(std::is_standard_layout_v<CameraBloom>);
static_assert(std::is_standard_layout_v<CameraShadowGrade>);
static_assert(std::is_standard_layout_v<CameraAmbientOcclusion>);
static_assert(std::is_standard_layout_v<Camera>);
static_assert(std::is_standard_layout_v<Light>);
static_assert(std::is_standard_layout_v<Renderable>);
static_assert(std::is_standard_layout_v<WorldMatrix>);

// Plan 0048 P6 (ruling J3): every World component field is Serializable and
// Editable.
constexpr FieldFlags kComponent = FieldFlags::Serializable | FieldFlags::Editable;
// Plan 0051 J3: WorldMatrix is editable on the baked Runtime World but no
// committed format or codec carries it, so it is not Serializable.
constexpr FieldFlags kDerivedComponent = FieldFlags::Editable;

constexpr FieldDescriptor primitive(std::string_view owner, std::string_view name, PrimitiveKind kind,
                                    FieldFlags flags, std::size_t offset) {
  return {schema::fieldId(owner, name), name,  TypeKind::Primitive, kind,
          schema::TypeId{},             flags, static_cast<std::uint32_t>(offset)};
}

constexpr FieldDescriptor reference(std::string_view owner, std::string_view name, TypeKind kind,
                                    std::string_view referenced, FieldFlags flags, std::size_t offset) {
  return {schema::fieldId(owner, name),  name,  kind, PrimitiveKind{},
          schema::typeId(referenced), flags, static_cast<std::uint32_t>(offset)};
}

constexpr TypeDescriptor structType(std::string_view name, std::span<const FieldDescriptor> fields,
                                    std::uint32_t version = 1) {
  return {schema::typeId(name), name, TypeKind::Struct, version, fields, {}};
}

constexpr TypeDescriptor enumType(std::string_view name, std::span<const EnumConstantDescriptor> constants) {
  return {schema::typeId(name), name, TypeKind::Enum, 1, {}, constants};
}

constexpr std::string_view kTransform = "world::Transform";
constexpr std::string_view kCameraFog = "world::CameraFog";
constexpr std::string_view kDepthOfField = "world::CameraDepthOfField";
constexpr std::string_view kDepthOfFieldSwitch = "world::DepthOfFieldSwitch";
constexpr std::string_view kCameraLens = "world::CameraLens";
constexpr std::string_view kVignetteRoundedSwitch = "world::VignetteRoundedSwitch";
constexpr std::string_view kCameraAmbientOcclusion = "world::CameraAmbientOcclusion";
constexpr std::string_view kShadowGrade = "world::CameraShadowGrade";
constexpr std::string_view kShadowGradeSwitch = "world::ShadowGradeSwitch";
constexpr std::string_view kCameraBloom = "world::CameraBloom";
constexpr std::string_view kCamera = "world::Camera";
constexpr std::string_view kLight = "world::Light";
constexpr std::string_view kLightKind = "world::LightKind";
constexpr std::string_view kRenderable = "world::Renderable";
constexpr std::string_view kWorldMatrix = "world::WorldMatrix";

constexpr std::array kTransformFields{
    primitive(kTransform, "localPosition", PrimitiveKind::Vec3Float32, kComponent,
              offsetof(Transform, localPosition)),
    primitive(kTransform, "localEulerAnglesRadians", PrimitiveKind::Vec3Float32, kComponent,
              offsetof(Transform, localEulerAnglesRadians)),
    primitive(kTransform, "localScale", PrimitiveKind::Vec3Float32, kComponent, offsetof(Transform, localScale)),
};

constexpr std::array kCameraFogFields{
    primitive(kCameraFog, "color", PrimitiveKind::Vec3Float32, kComponent, offsetof(CameraFog, color)),
    primitive(kCameraFog, "density", PrimitiveKind::Float32, kComponent, offsetof(CameraFog, density)),
    primitive(kCameraFog, "height", PrimitiveKind::Float32, kComponent, offsetof(CameraFog, height)),
    primitive(kCameraFog, "heightFalloff", PrimitiveKind::Float32, kComponent, offsetof(CameraFog, heightFalloff)),
    primitive(kCameraFog, "maxOpacity", PrimitiveKind::Float32, kComponent, offsetof(CameraFog, maxOpacity)),
};

constexpr std::array kDepthOfFieldFields{
    reference(kDepthOfField, "mode", TypeKind::Enum, kDepthOfFieldSwitch, kComponent, offsetof(CameraDepthOfField, mode)),
    primitive(kDepthOfField, "focusDistance", PrimitiveKind::Float32, kComponent, offsetof(CameraDepthOfField, focusDistance)),
    primitive(kDepthOfField, "farTransition", PrimitiveKind::Float32, kComponent, offsetof(CameraDepthOfField, farTransition)),
    primitive(kDepthOfField, "farBlurRadius", PrimitiveKind::Float32, kComponent, offsetof(CameraDepthOfField, farBlurRadius)),
};
constexpr std::array kDepthOfFieldConstants{
    EnumConstantDescriptor{"Off", static_cast<std::int64_t>(DepthOfFieldSwitch::Off)},
    EnumConstantDescriptor{"On", static_cast<std::int64_t>(DepthOfFieldSwitch::On)},
};
constexpr std::array kCameraLensFields{
    primitive(kCameraLens, "vignetteIntensity", PrimitiveKind::Float32, kComponent,
              offsetof(CameraLens, vignetteIntensity)),
    primitive(kCameraLens, "vignetteSmoothness", PrimitiveKind::Float32, kComponent,
              offsetof(CameraLens, vignetteSmoothness)),
    primitive(kCameraLens, "vignetteRoundness", PrimitiveKind::Float32, kComponent,
              offsetof(CameraLens, vignetteRoundness)),
    reference(kCameraLens, "vignetteRounded", TypeKind::Enum, kVignetteRoundedSwitch, kComponent,
              offsetof(CameraLens, vignetteRounded)),
    primitive(kCameraLens, "chromaticAberrationIntensity", PrimitiveKind::Float32, kComponent,
              offsetof(CameraLens, chromaticAberrationIntensity)),
};
constexpr std::array kVignetteRoundedConstants{
    EnumConstantDescriptor{"Off", static_cast<std::int64_t>(VignetteRoundedSwitch::Off)},
    EnumConstantDescriptor{"On", static_cast<std::int64_t>(VignetteRoundedSwitch::On)},
};
constexpr std::array kCameraAmbientOcclusionFields{
    primitive(kCameraAmbientOcclusion, "intensity", PrimitiveKind::Float32, kComponent,
              offsetof(CameraAmbientOcclusion, intensity)),
    primitive(kCameraAmbientOcclusion, "radius", PrimitiveKind::Float32, kComponent,
              offsetof(CameraAmbientOcclusion, radius)),
    primitive(kCameraAmbientOcclusion, "maxRadiusPixels", PrimitiveKind::Float32, kComponent,
              offsetof(CameraAmbientOcclusion, maxRadiusPixels)),
};

constexpr std::array kShadowGradeFields{
    reference(kShadowGrade, "mode", TypeKind::Enum, kShadowGradeSwitch, kComponent, offsetof(CameraShadowGrade, mode)),
    primitive(kShadowGrade, "strength", PrimitiveKind::Float32, kComponent, offsetof(CameraShadowGrade, strength)),
    primitive(kShadowGrade, "lower", PrimitiveKind::Float32, kComponent, offsetof(CameraShadowGrade, lower)),
    primitive(kShadowGrade, "upper", PrimitiveKind::Float32, kComponent, offsetof(CameraShadowGrade, upper)),
};
constexpr std::array kShadowGradeConstants{
    EnumConstantDescriptor{"Off", static_cast<std::int64_t>(ShadowGradeSwitch::Off)},
    EnumConstantDescriptor{"On", static_cast<std::int64_t>(ShadowGradeSwitch::On)},
};

constexpr std::array kCameraBloomFields{
    primitive(kCameraBloom, "strength", PrimitiveKind::Float32, kComponent, offsetof(CameraBloom, strength)),
    primitive(kCameraBloom, "threshold", PrimitiveKind::Float32, kComponent, offsetof(CameraBloom, threshold)),
};

constexpr std::array kCameraFields{
    primitive(kCamera, "fovYRadians", PrimitiveKind::Float32, kComponent, offsetof(Camera, fovYRadians)),
    primitive(kCamera, "nearZ", PrimitiveKind::Float32, kComponent, offsetof(Camera, nearZ)),
    primitive(kCamera, "farZ", PrimitiveKind::Float32, kComponent, offsetof(Camera, farZ)),
    primitive(kCamera, "exposureCompensationEv", PrimitiveKind::Float32, kComponent,
              offsetof(Camera, exposureCompensationEv)),
    reference(kCamera, "fog", TypeKind::Struct, kCameraFog, kComponent, offsetof(Camera, fog)),
    reference(kCamera, "bloom", TypeKind::Struct, kCameraBloom, kComponent, offsetof(Camera, bloom)),
    reference(kCamera, "shadowGrade", TypeKind::Struct, kShadowGrade, kComponent, offsetof(Camera, shadowGrade)),
    reference(kCamera, "depthOfField", TypeKind::Struct, kDepthOfField, kComponent, offsetof(Camera, depthOfField)),
    reference(kCamera, "lens", TypeKind::Struct, kCameraLens, kComponent, offsetof(Camera, lens)),
    reference(kCamera, "ambientOcclusionParams", TypeKind::Struct, kCameraAmbientOcclusion, kComponent,
              offsetof(Camera, ambientOcclusionParams)),
};

constexpr std::array kLightFields{
    reference(kLight, "kind", TypeKind::Enum, kLightKind, kComponent, offsetof(Light, kind)),
    primitive(kLight, "color", PrimitiveKind::Vec3Float32, kComponent, offsetof(Light, color)),
    primitive(kLight, "intensity", PrimitiveKind::Float32, kComponent, offsetof(Light, intensity)),
    primitive(kLight, "range", PrimitiveKind::Float32, kComponent, offsetof(Light, range)),
};

constexpr std::array kLightKindConstants{
    EnumConstantDescriptor{"Directional", static_cast<std::int64_t>(LightKind::Directional)},
    EnumConstantDescriptor{"Point", static_cast<std::int64_t>(LightKind::Point)},
    EnumConstantDescriptor{"Area", static_cast<std::int64_t>(LightKind::Area)},
};

// Plan 0048 P6 (ruling J2): materialAsset is the one std::optional member.
constexpr std::array kRenderableFields{
    primitive(kRenderable, "meshAsset", PrimitiveKind::UInt64, kComponent | FieldFlags::AssetReference,
              offsetof(Renderable, meshAsset)),
    primitive(kRenderable, "materialAsset", PrimitiveKind::UInt64,
              kComponent | FieldFlags::AssetReference | FieldFlags::Optional, offsetof(Renderable, materialAsset)),
};

// Plan 0051 P1: four column fields, Vec4Float32 each (no Core vocabulary
// change, Spec 0051 ruling Q2).
constexpr std::array kWorldMatrixFields{
    primitive(kWorldMatrix, "column0", PrimitiveKind::Vec4Float32, kDerivedComponent, offsetof(WorldMatrix, column0)),
    primitive(kWorldMatrix, "column1", PrimitiveKind::Vec4Float32, kDerivedComponent, offsetof(WorldMatrix, column1)),
    primitive(kWorldMatrix, "column2", PrimitiveKind::Vec4Float32, kDerivedComponent, offsetof(WorldMatrix, column2)),
    primitive(kWorldMatrix, "column3", PrimitiveKind::Vec4Float32, kDerivedComponent, offsetof(WorldMatrix, column3)),
};

constexpr std::array kWorldSchema{
    structType(kTransform, kTransformFields),   structType(kCameraFog, kCameraFogFields),
    structType(kCameraBloom, kCameraBloomFields), structType(kCamera, kCameraFields, 5),
    structType(kDepthOfField, kDepthOfFieldFields), enumType(kDepthOfFieldSwitch, kDepthOfFieldConstants),
    structType(kCameraLens, kCameraLensFields), enumType(kVignetteRoundedSwitch, kVignetteRoundedConstants),
    structType(kCameraAmbientOcclusion, kCameraAmbientOcclusionFields),
    structType(kShadowGrade, kShadowGradeFields), enumType(kShadowGradeSwitch, kShadowGradeConstants),
    structType(kLight, kLightFields),           enumType(kLightKind, kLightKindConstants),
    structType(kRenderable, kRenderableFields), structType(kWorldMatrix, kWorldMatrixFields),
};

static_assert(schema::isWellFormed(kWorldSchema));

}  // namespace

std::span<const schema::TypeDescriptor> worldSchema() noexcept { return kWorldSchema; }

}  // namespace atlantis::world
