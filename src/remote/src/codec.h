#pragma once

#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/connection/authoring_connection.h>
#include <atlantis/connection/asset_connection.h>
#include <atlantis/connection/json.h>
#include <atlantis/connection/runtime_connection.h>
#include <atlantis/connection/runtime_control.h>
#include <atlantis/schema.h>
#include <atlantis/world/access/access_error.h>
#include <atlantis/world/access/runtime_world_access.h>

#include <cstdint>
#include <deque>
#include <optional>
#include <span>
#include <string>
#include <string_view>
#include <vector>

// Plan 0055 P2 (ADR-0106 D1, D2): the wire encoding of RuntimeConnection's
// value types, private to Atlantis Remote. Tagged so every variant
// alternative survives the trip:
//   PropertyValue  {"u64":"<decimal>"} {"f32":x} {"vec3":[x,y,z]} {"vec4":[..]}
//                  {"assetGuid":"<guid>"} {"entityGuid":"<guid>"} {"enum":n} {"absent":true}
//   float          a JSON number, or "nan" / "inf" / "-inf" (so the boundary's
//                  NonFiniteValue refusal stays reachable over the wire)
//   TypeId/FieldId "0x" + 16 lowercase hex digits
//   Command/Event  {"kind":"<Name>", ...fields}
//   Result         {"ok":<value>} or {"err":"<error name>"}
// Decoders return nullopt for anything malformed; the caller turns that into
// a protocol error. Pure functions.
namespace atlantis::remote::codec {

[[nodiscard]] connection::json::Value encode(const connection::assets::AssetSummary& value);
[[nodiscard]] connection::json::Value encode(const connection::assets::AssetDetails& value);
[[nodiscard]] std::optional<connection::assets::AssetSummary> decodeAssetSummary(const connection::json::Value& value);
[[nodiscard]] std::optional<connection::assets::AssetDetails> decodeAssetDetails(const connection::json::Value& value);
[[nodiscard]] std::optional<connection::assets::AssetError> decodeAssetError(const connection::json::Value& value);
[[nodiscard]] std::optional<connection::assets::PreviewError> decodePreviewError(const connection::json::Value& value);
[[nodiscard]] std::optional<connection::assets::MeshMaterialPreviewError> decodeMeshMaterialPreviewError(
    const connection::json::Value& value);
[[nodiscard]] connection::json::Value encode(const connection::assets::ImportJob& value);
[[nodiscard]] connection::json::Value encode(const connection::assets::ImportStatus& value);
[[nodiscard]] std::optional<connection::assets::ImportJob> decodeImportJob(const connection::json::Value& value);
[[nodiscard]] std::optional<connection::assets::ImportStatus> decodeImportStatus(const connection::json::Value& value);
[[nodiscard]] connection::json::Value encode(const connection::assets::TextureImportJob& value);
[[nodiscard]] connection::json::Value encode(const connection::assets::TextureImportStatus& value);
[[nodiscard]] std::optional<connection::assets::TextureImportJob> decodeTextureImportJob(const connection::json::Value& value);
[[nodiscard]] std::optional<connection::assets::TextureImportStatus> decodeTextureImportStatus(const connection::json::Value& value);
[[nodiscard]] std::optional<connection::assets::ImportError> decodeImportError(const connection::json::Value& value,
                                                                             bool start);
[[nodiscard]] connection::json::Value encode(const connection::assets::RebuildJob& value);
[[nodiscard]] connection::json::Value encode(const connection::assets::RebuildStatus& value);
[[nodiscard]] std::optional<connection::assets::RebuildJob> decodeRebuildJob(const connection::json::Value& value);
[[nodiscard]] std::optional<connection::assets::RebuildStatus> decodeRebuildStatus(const connection::json::Value& value);
[[nodiscard]] std::optional<connection::assets::MoveTextureError> decodeMoveTextureError(
    const connection::json::Value& value, bool);
[[nodiscard]] std::optional<connection::assets::RenameTextureError> decodeRenameTextureError(
    const connection::json::Value& value, bool start);
[[nodiscard]] connection::json::Value encode(const connection::assets::TextureRemovalCheck& value);
[[nodiscard]] std::optional<connection::assets::TextureRemovalCheck> decodeTextureRemovalCheck(
    const connection::json::Value& value);
[[nodiscard]] std::optional<connection::assets::TextureRemovalError> decodeTextureRemovalError(
    const connection::json::Value& value, bool start);
[[nodiscard]] std::optional<connection::assets::RebuildError> decodeRebuildError(const connection::json::Value& value,
                                                                                 bool start);

using connection::json::Value;
namespace access = atlantis::world::access;

[[nodiscard]] Value encodeFloat(float value);
[[nodiscard]] std::optional<float> decodeFloat(const Value& value);

[[nodiscard]] Value encodeId(std::uint64_t id);  // TypeId / FieldId
[[nodiscard]] std::optional<std::uint64_t> decodeId(const Value& value);
[[nodiscard]] Value encodeTypeId(schema::TypeId id);
[[nodiscard]] std::optional<schema::TypeId> decodeTypeId(const Value& value);

[[nodiscard]] Value encodeEntity(const atlantis::asset_system::EntityGuid& entity);
[[nodiscard]] std::optional<atlantis::asset_system::EntityGuid> decodeEntity(const Value& value);
[[nodiscard]] Value encodeAsset(const atlantis::asset_system::AssetGuid& asset);
[[nodiscard]] std::optional<atlantis::asset_system::AssetGuid> decodeAsset(const Value& value);

[[nodiscard]] std::optional<std::uint64_t> decodeUInt64(const Value& value);  // a JSON integer

[[nodiscard]] Value encodeAccessError(access::AccessError error);
[[nodiscard]] std::optional<access::AccessError> decodeAccessError(const Value& value);
[[nodiscard]] Value encodeConnectionError(connection::ConnectionError error);
[[nodiscard]] std::optional<connection::ConnectionError> decodeConnectionError(const Value& value);

[[nodiscard]] Value encode(const access::PropertyValue& value);
[[nodiscard]] std::optional<access::PropertyValue> decodePropertyValue(const Value& value);
[[nodiscard]] Value encode(const access::PropertyAddress& address);
[[nodiscard]] std::optional<access::PropertyAddress> decodeAddress(const Value& value);
[[nodiscard]] Value encode(const access::Command& command);
[[nodiscard]] std::optional<access::Command> decodeCommand(const Value& value);
[[nodiscard]] Value encode(const access::Event& event);
[[nodiscard]] std::optional<access::Event> decodeEvent(const Value& value);
[[nodiscard]] Value encode(const access::CommandFailure& failure);
[[nodiscard]] std::optional<access::CommandFailure> decodeFailure(const Value& value);
[[nodiscard]] Value encode(const access::TransactionTicket& ticket);
[[nodiscard]] std::optional<access::TransactionTicket> decodeTransactionTicket(const Value& value);
[[nodiscard]] Value encode(const connection::EventFilter& filter);
[[nodiscard]] std::optional<connection::EventFilter> decodeFilter(const Value& value);

// {"ok":<value>} / {"err":"<name>"}
[[nodiscard]] Value ok(Value value);
[[nodiscard]] Value err(Value name);

// A schema decoded from the wire, owning every string and table its
// descriptors view (Spec 0054 ruling Q8, K1: valid while the owner lives).
// Not copyable or movable: the descriptors point into it.
class OwnedSchema {
 public:
  OwnedSchema() = default;
  OwnedSchema(const OwnedSchema&) = delete;
  OwnedSchema& operator=(const OwnedSchema&) = delete;

  [[nodiscard]] std::span<const schema::TypeDescriptor> types() const noexcept { return types_; }
  // Replaces the contents with the decoded `value`; false if malformed.
  [[nodiscard]] bool decode(const Value& value);

 private:
  std::deque<std::string> strings_;  // stable addresses for the string_views
  std::deque<std::vector<schema::FieldDescriptor>> fields_;
  std::deque<std::vector<schema::EnumConstantDescriptor>> constants_;
  std::vector<schema::TypeDescriptor> types_;
};

[[nodiscard]] Value encodeSchema(std::span<const schema::TypeDescriptor> types);

// Plan 0055 M3: RuntimeControl's value types over the wire (P5, P6).
[[nodiscard]] Value encodeControlError(connection::ControlError error);
[[nodiscard]] std::optional<connection::ControlError> decodeControlError(const Value& value);
[[nodiscard]] Value encode(const connection::RuntimeStatus& status);
[[nodiscard]] std::optional<connection::RuntimeStatus> decodeStatus(const Value& value);
[[nodiscard]] Value encode(const connection::StepRequest& request);
[[nodiscard]] std::optional<connection::StepRequest> decodeStepRequest(const Value& value);
[[nodiscard]] Value encode(const connection::FrameData& data);
[[nodiscard]] std::optional<connection::FrameData> decodeFrameData(const Value& value);
[[nodiscard]] Value encode(const connection::FrameReport& report);
[[nodiscard]] std::optional<connection::FrameReport> decodeFrameReport(const Value& value);
[[nodiscard]] Value encodeRenderDocCaptureError(connection::RenderDocCaptureError error);
[[nodiscard]] std::optional<connection::RenderDocCaptureError> decodeRenderDocCaptureError(const Value& value);
[[nodiscard]] Value encode(const connection::RenderDocCaptureRequest& request);
[[nodiscard]] std::optional<connection::RenderDocCaptureRequest> decodeRenderDocCaptureRequest(const Value& value);
[[nodiscard]] Value encode(const connection::RenderDocCaptureReport& report);
[[nodiscard]] std::optional<connection::RenderDocCaptureReport> decodeRenderDocCaptureReport(const Value& value);
[[nodiscard]] Value encodeGiControlError(connection::GiControlError error);
[[nodiscard]] std::optional<connection::GiControlError> decodeGiControlError(const Value& value);
[[nodiscard]] Value encode(const connection::GiState& state);
[[nodiscard]] std::optional<connection::GiState> decodeGiState(const Value& value);
[[nodiscard]] Value encode(const connection::SetGiViewRequest& request);
[[nodiscard]] std::optional<connection::SetGiViewRequest> decodeSetGiViewRequest(const Value& value);
[[nodiscard]] Value encode(const connection::DirectionalShadowDiagnosticRequest& request);
[[nodiscard]] std::optional<connection::DirectionalShadowDiagnosticRequest> decodeDirectionalShadowDiagnosticRequest(const Value& value);
[[nodiscard]] Value encode(const connection::DirectionalShadowDiagnosticPair& pair);
[[nodiscard]] std::optional<connection::DirectionalShadowDiagnosticPair> decodeDirectionalShadowDiagnosticPair(
    const Value& value, const connection::DirectionalShadowDiagnosticRequest& request);
[[nodiscard]] Value encode(const connection::GlassObservation& observation);
[[nodiscard]] std::optional<connection::GlassObservation> decodeGlassObservation(const Value& value);
[[nodiscard]] Value encode(const connection::GlassBindingPick& pick);
[[nodiscard]] std::optional<connection::GlassBindingPick> decodeGlassBindingPick(
    const Value& value, const connection::GlassObservation& observation);
[[nodiscard]] Value encode(const connection::GlassDiagnosticRequest& request);
[[nodiscard]] std::optional<connection::GlassDiagnosticRequest> decodeGlassDiagnosticRequest(const Value& value);
[[nodiscard]] Value encode(const connection::GlassDiagnosticPair& pair);
[[nodiscard]] std::optional<connection::GlassDiagnosticPair> decodeGlassDiagnosticPair(
    const Value& value, const connection::GlassDiagnosticRequest& request);
[[nodiscard]] Value encode(const connection::NormalRoughnessDiagnosticRequest& request);
[[nodiscard]] std::optional<connection::NormalRoughnessDiagnosticRequest> decodeNormalRoughnessDiagnosticRequest(const Value& value);
[[nodiscard]] Value encode(const connection::NormalRoughnessDiagnosticTriplet& result);
[[nodiscard]] std::optional<connection::NormalRoughnessDiagnosticTriplet> decodeNormalRoughnessDiagnosticTriplet(
    const Value& value, const connection::NormalRoughnessDiagnosticRequest& request);
[[nodiscard]] Value encode(const connection::MetallicEnvironmentDiagnosticRequest& request);
[[nodiscard]] std::optional<connection::MetallicEnvironmentDiagnosticRequest> decodeMetallicEnvironmentDiagnosticRequest(const Value& value);
[[nodiscard]] Value encode(const connection::MetallicEnvironmentDiagnosticTriplet& result);
[[nodiscard]] std::optional<connection::MetallicEnvironmentDiagnosticTriplet> decodeMetallicEnvironmentDiagnosticTriplet(
    const Value& value, const connection::MetallicEnvironmentDiagnosticRequest& request);
[[nodiscard]] Value encode(const connection::MaterialDiagnosticRequest& request);
[[nodiscard]] std::optional<connection::MaterialDiagnosticRequest> decodeMaterialDiagnosticRequest(const Value& value);
[[nodiscard]] Value encode(const connection::MaterialDiagnosticPair& pair);
[[nodiscard]] std::optional<connection::MaterialDiagnosticPair> decodeMaterialDiagnosticPair(
    const Value& value, const connection::MaterialDiagnosticRequest& request);
[[nodiscard]] Value encode(const connection::RenderLookCaptureRequest& request);
[[nodiscard]] std::optional<connection::RenderLookCaptureRequest> decodeRenderLookCaptureRequest(const Value& value);
[[nodiscard]] Value encode(const connection::RenderLookCapturedPair& result);
[[nodiscard]] std::optional<connection::RenderLookCapturedPair> decodeRenderLookCapturedPair(
    const Value& value, const connection::RenderLookCaptureRequest& request);
[[nodiscard]] std::optional<connection::RenderLookCaptureError> decodeRenderLookCaptureError(const Value& value);
[[nodiscard]] Value encode(const connection::DiagnosticBatch& batch);
[[nodiscard]] std::optional<connection::DiagnosticBatch> decodeDiagnosticBatch(const Value& value);
// Spec 0064 / ADR-0128: {"worldMatrix":[16 f32],"fovYRadians":f32,"nearZ":f32,"farZ":f32};
// {"origin":[3],"direction":[3]}; {"entity":"<E>","distance":f32}.
// Spec 0066 / ADR-0132 (Plan 0066 P2): the Viewport overlay, in Connection's JSON form.
[[nodiscard]] Value encode(const connection::ViewportOverlay& overlay);
[[nodiscard]] std::optional<connection::ViewportOverlay> decodeViewportOverlay(const Value& value);
[[nodiscard]] Value encode(const connection::PlaytestRequest& request);
[[nodiscard]] Value encode(const connection::PlaytestStatus& status);
[[nodiscard]] Value encode(connection::PlaytestError error);
[[nodiscard]] std::optional<connection::PlaytestRequest> decodePlaytestRequest(const Value& value);
[[nodiscard]] std::optional<connection::PlaytestStatus> decodePlaytestStatus(const Value& value);
[[nodiscard]] std::optional<connection::PlaytestError> decodePlaytestError(const Value& value);
[[nodiscard]] Value encode(const connection::ViewportCamera& camera);
[[nodiscard]] std::optional<connection::ViewportCamera> decodeViewportCamera(const Value& value);
[[nodiscard]] Value encode(const connection::ViewportPolicy& value);
[[nodiscard]] Value encode(const connection::ViewportVisibility& value);
[[nodiscard]] Value encode(const connection::ViewportPick& value);
[[nodiscard]] Value encode(const connection::ViewportVisibilityFailure& value);
[[nodiscard]] Value encode(const connection::ViewportStamp& value);
[[nodiscard]] Value encode(const connection::ViewportRectangleRequest& value);
[[nodiscard]] Value encode(const connection::ViewportRectanglePick& value);
[[nodiscard]] std::optional<connection::ViewportRectangleRequest> decodeViewportRectangleRequest(const Value& value);
[[nodiscard]] std::optional<connection::ViewportRectanglePick> decodeViewportRectanglePick(
    const Value& value, const connection::ViewportRectangleRequest& expected);
[[nodiscard]] Value encode(const connection::MaterialBindingPickRequest& value);
[[nodiscard]] Value encode(const connection::MaterialBindingPick& value);
[[nodiscard]] std::optional<connection::MaterialBindingPickRequest> decodeMaterialBindingRequest(const Value& value);
[[nodiscard]] std::optional<connection::MaterialBindingPick> decodeMaterialBindingPick(
    const Value& value, const connection::MaterialBindingPickRequest& request);
[[nodiscard]] std::optional<connection::MaterialBindingPickError> decodeMaterialBindingPickError(const Value& value);
[[nodiscard]] std::optional<connection::ViewportStamp> decodeViewportStamp(const Value& value);
[[nodiscard]] std::optional<connection::ViewportPolicy> decodeViewportPolicy(const Value& value,
    connection::ViewportVisibilityError& error);
[[nodiscard]] std::optional<connection::ViewportVisibility> decodeViewportVisibility(const Value& value);
[[nodiscard]] std::optional<connection::ViewportPick> decodeViewportPick(const Value& value,
    connection::ViewportStamp expected, connection::ViewportPickKind kind, std::span<const connection::Ray> rays);
[[nodiscard]] std::optional<connection::ViewportVisibilityFailure> decodeViewportVisibilityFailure(
    const Value& value, std::size_t rayCount = 0);
[[nodiscard]] std::optional<std::vector<connection::Ray>> decodeViewportRays(
    const Value& value, connection::ViewportPickKind kind);

[[nodiscard]] Value encode(const connection::AlignmentFaces& result);
[[nodiscard]] Value encode(const connection::AlignmentFaceFailure& failure);
[[nodiscard]] std::optional<connection::AlignmentFaces> decodeAlignmentFaces(
    const Value& value, std::span<const connection::Ray> rays);
[[nodiscard]] std::optional<connection::AlignmentFaceFailure> decodeAlignmentFaceFailure(
    const Value& value, std::size_t rayCount);
[[nodiscard]] Value encode(const connection::Ray& ray);
[[nodiscard]] std::optional<connection::Ray> decodeRay(const Value& value);
[[nodiscard]] Value encode(const connection::RayHit& hit);
[[nodiscard]] std::optional<connection::RayHit> decodeRayHit(const Value& value);
[[nodiscard]] Value encode(const connection::ViewportNavigation& value);
[[nodiscard]] Value encode(const connection::ViewportNavigationFailure& value);
[[nodiscard]] std::optional<connection::ViewportNavigation> decodeViewportNavigation(const Value& value);
[[nodiscard]] std::optional<connection::ViewportNavigationFailure> decodeViewportNavigationFailure(const Value& value);

// Plan 0065 P6 (Spec 0065 R11; ADR-0130 D3): AuthoringConnection's values on
// atlantis.remote/1 (remote_protocol.md). A scene address names its node as
// "node"; commands and events are {"kind": ..., ...} as the World's are.
namespace authoring = atlantis::connection::authoring;
[[nodiscard]] Value encode(const authoring::PropertyAddress& address);
[[nodiscard]] std::optional<authoring::PropertyAddress> decodeSceneAddress(const Value& value);
[[nodiscard]] Value encode(const authoring::Command& command);
[[nodiscard]] std::optional<authoring::Command> decodeAuthoringCommand(const Value& value);
[[nodiscard]] Value encode(const authoring::Event& event);
[[nodiscard]] std::optional<authoring::Event> decodeAuthoringEvent(const Value& value);
[[nodiscard]] Value encode(const authoring::EventFilter& filter);
[[nodiscard]] std::optional<authoring::EventFilter> decodeAuthoringFilter(const Value& value);
[[nodiscard]] Value encode(const authoring::CommandFailure& failure);
[[nodiscard]] std::optional<authoring::CommandFailure> decodeAuthoringFailure(const Value& value);
[[nodiscard]] Value encode(const authoring::DocumentInfo& document);
[[nodiscard]] std::optional<authoring::DocumentInfo> decodeDocumentInfo(const Value& value);
[[nodiscard]] Value encode(const authoring::NodeSummary& node);
[[nodiscard]] std::optional<authoring::NodeSummary> decodeNodeSummary(const Value& value);
[[nodiscard]] Value encodeAuthoringError(authoring::Error error);
[[nodiscard]] std::optional<authoring::Error> decodeAuthoringError(const Value& value);
[[nodiscard]] Value encodeOpenError(authoring::OpenError error);
[[nodiscard]] std::optional<authoring::OpenError> decodeOpenError(const Value& value);
[[nodiscard]] Value encodeSaveError(authoring::SaveError error);
[[nodiscard]] Value encode(const authoring::DocumentToken& token);
[[nodiscard]] std::optional<authoring::DocumentToken> decodeDocumentToken(const Value& value);
[[nodiscard]] Value encode(const authoring::RecoveryStatus& status);
[[nodiscard]] Value encode(const authoring::RecoveryReceipt& receipt);
[[nodiscard]] std::optional<authoring::RecoveryStatus> decodeRecoveryStatus(const Value& value);
[[nodiscard]] std::optional<authoring::RecoveryReceipt> decodeRecoveryReceipt(const Value& value);
[[nodiscard]] std::optional<authoring::RecoveryError> decodeRecoveryError(const Value& value);
[[nodiscard]] Value encode(const authoring::DocumentState& state, bool withSourceFingerprint = false);
[[nodiscard]] std::optional<authoring::DocumentState> decodeDocumentState(const Value& value, bool withSourceFingerprint = false);
[[nodiscard]] std::optional<authoring::DocumentError> decodeDocumentError(const Value& value, bool saving);
[[nodiscard]] std::optional<authoring::SaveError> decodeSaveError(const Value& value);
[[nodiscard]] Value encode(const authoring::SavedScene& scene);
[[nodiscard]] Value encode(const authoring::PrefabRegistration& registration);
[[nodiscard]] Value encode(const authoring::PrefabUpdate& update);
[[nodiscard]] std::optional<authoring::PrefabUpdate> decodePrefabUpdate(const Value& value);
[[nodiscard]] Value encode(const authoring::PrefabSubtree& subtree);
[[nodiscard]] std::optional<authoring::PrefabSubtree> decodePrefabSubtree(const Value& value);
[[nodiscard]] Value encode(const authoring::PrefabEdit& edit);
[[nodiscard]] std::optional<authoring::PrefabEdit> decodePrefabEdit(const Value& value);
[[nodiscard]] std::optional<authoring::PrefabEditError> decodePrefabEditError(const Value& value);
[[nodiscard]] std::optional<authoring::PrefabRegistration> decodePrefabRegistration(const Value& value);
[[nodiscard]] std::optional<authoring::SavedScene> decodeSavedScene(const Value& value);
[[nodiscard]] Value encodeSaveAsError(authoring::SaveAsError error);
[[nodiscard]] std::optional<authoring::SaveAsError> decodeSaveAsError(const Value& value);
[[nodiscard]] Value encode(const authoring::CreatedScene& scene);
[[nodiscard]] std::optional<authoring::CreatedScene> decodeCreatedScene(const Value& value);
[[nodiscard]] Value encodeCreateSceneError(authoring::CreateSceneError error);
[[nodiscard]] std::optional<authoring::CreateSceneError> decodeCreateSceneError(const Value& value);
[[nodiscard]] Value encodeApplyError(authoring::ApplyError error);
[[nodiscard]] std::optional<authoring::ApplyError> decodeApplyError(const Value& value);

[[nodiscard]] Value encode(const authoring::ApplyReceipt& receipt);
[[nodiscard]] std::optional<authoring::ApplyReceipt> decodeApplyReceipt(const Value& value);
[[nodiscard]] Value encode(const authoring::ApplyRecord& record);
[[nodiscard]] std::optional<authoring::ApplyRecord> decodeApplyRecord(const Value& value);
[[nodiscard]] Value encode(const authoring::ApplySnapshot& snapshot);
[[nodiscard]] std::optional<authoring::ApplySnapshot> decodeApplySnapshot(const Value& value);
[[nodiscard]] Value encodeApplyLookupError(authoring::ApplyLookupError error);
[[nodiscard]] std::optional<authoring::ApplyLookupError> decodeApplyLookupError(const Value& value);

}  // namespace atlantis::remote::codec
