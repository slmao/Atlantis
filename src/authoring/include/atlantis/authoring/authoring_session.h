#pragma once

#include <atlantis/asset_system/asset_catalog_source.h>
#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/asset_system/authoring_scene.h>
#include <atlantis/asset_system/validated_scene_data.h>
#include <atlantis/connection/authoring_connection.h>
#include <atlantis/result.h>

#include <cstdint>
#include <filesystem>
#include <functional>
#include <memory>
#include <string_view>
#include <variant>
#include <vector>

// Spec 0065 R1-R6, R9 / ADR-0129 D1-D4, ADR-0130 D2: Atlantis Authoring, the
// one owner of the document being edited. It depends on Atlantis Asset System
// (the document, its codecs, the scene schema, the cook) and Atlantis
// Connection (the interface it implements) only -- no Runtime, World ECS,
// Platform, RHI, Renderer or OS header -- so the host that creates it (the
// `atlantis_runtime` executable, ADR-0129 D2) is a deployment choice.

namespace atlantis::authoring {

// ------------------------------------------------------------ provenance

// The document is a hand-authored scene's committed source file: save()
// writes it back.
struct HandAuthored {
  std::filesystem::path sourcePath;
};
// The document is an imported scene's generated source (the glTF importer's
// output in the build): editable and applyable, never saved (ADR-0129 D4).
struct Imported {
  std::filesystem::path generatedSourcePath;
};
using Provenance = std::variant<HandAuthored, Imported>;

// What a session opens: the Runtime's scene (ADR-0129 D3, Spec 0065 Q6 P-a) --
// its AssetGuid and where its source text is.
struct DocumentSource {
  asset_system::AssetGuid scene;
  Provenance provenance;
};

// Where the build keeps scene sources, for locateDocument(): the assets root
// of `root=assets` catalog entries, and each imported scene the build made
// from a `gltf_import` entry (the host knows them from its build; Plan 0065
// P5).
struct ImportedScene {
  asset_system::AssetGuid importEntry;  // the gltf_import entry's GUID
  asset_system::AssetGuid scene;        // the imported scene's AssetGuid
  std::filesystem::path generatedSource;
};
struct SourceRoots {
  std::filesystem::path assetsRoot;
  std::vector<ImportedScene> imports;
};

enum class LocateError : std::uint8_t {
  NotASceneEntry,   // neither a scene nor a gltf_import entry
  UnsupportedRoot,  // a scene entry outside the assets root
  ImportNotBuilt,   // a gltf_import entry the build made no scene from
};

[[nodiscard]] std::string_view toString(LocateError error) noexcept;

// A catalog entry's document source: a `scene` entry under the assets root
// is HandAuthored at assetsRoot/path; a `gltf_import` entry is the Imported
// scene the build made from it.
[[nodiscard]] atlantis::Result<DocumentSource, LocateError> locateDocument(
    const asset_system::CatalogSourceEntry& entry, const SourceRoots& roots);

// ---------------------------------------------------------------- session

// ADR-0131 D3: where apply() hands the applied document, cooked in memory and
// decoded -- in atlantis_runtime, RuntimeApplication::requestSceneReload().
// Spec 0083: returns Err on refusal, or the displaced pending identity on acceptance.
// No reentrant report: the caller registers the new receipt and supersession together.
// The host later reports the executed result by id. Frame thread only; owned input.
using SceneSink = std::function<Result<std::optional<connection::authoring::ApplyId>, std::monostate>(
    connection::authoring::ApplyId id, asset_system::ValidatedSceneData scene)>;
using SaveAsSink = std::function<Result<connection::authoring::SavedScene, connection::authoring::SaveAsError>(
    std::string_view name, std::string source, std::uint64_t documentRevision)>;
using CreateSceneSink = std::function<Result<connection::authoring::CreatedScene, connection::authoring::CreateSceneError>(
    std::string_view name, asset_system::AssetGuid scene, std::string source)>;
using PrefabSink = std::function<Result<connection::authoring::PrefabRegistration, connection::authoring::SaveAsError>(
    std::string_view name, asset_system::AssetGuid prefab, std::string source, std::uint64_t revision)>;
using PrefabUpdateSink = std::function<connection::authoring::PrefabUpdateResult(
    asset_system::AssetGuid prefab, std::string_view expectedRevision, std::string source, std::uint64_t revision)>;
struct PrefabDefinition {
  std::string name;
  std::string source;
  std::string revision;
};
using PrefabRead = std::function<std::optional<PrefabDefinition>(const asset_system::AssetGuid&)>;
using PrefabDigest = std::function<std::optional<std::string>(std::string_view)>;
using PrefabAssets = std::function<bool(const asset_system::scene::Renderable&)>;
using PrefabLookup = std::function<bool(const asset_system::AssetGuid&)>;
using SceneEnvironmentLookup = std::function<bool(const asset_system::AssetGuid&)>;


// Spec 0122: the executable supplies its recovery store. All callbacks run
// at the Authoring serialization point, and the store owns any worker input.
struct RecoverySnapshot {
  connection::authoring::RecoveryCopy copy;
  std::string baseDigest;
  std::string payload;
};

class RecoveryStore {
 public:
  virtual ~RecoveryStore() = default;
  virtual void opened() = 0;
  [[nodiscard]] virtual std::optional<std::string> fingerprint(std::string_view bytes) const = 0;
  [[nodiscard]] virtual std::optional<std::string> readSource() const = 0;
  [[nodiscard]] virtual connection::authoring::RecoveryStatus status() const = 0;
  virtual void capture(std::uint64_t revision, std::string baseDigest, std::string payload) = 0;
  virtual void retire() = 0;
  [[nodiscard]] virtual Result<RecoverySnapshot, connection::authoring::RecoveryError>
  pending(const asset_system::EntityGuid& id) const = 0;
  virtual void adopted(std::uint64_t revision) = 0;
  [[nodiscard]] virtual std::optional<connection::authoring::RecoveryError>
  discard(const asset_system::EntityGuid& id) = 0;
};

// At most one open document (ADR-0129 D1): the scene `source` names, read by
// open(). Every client reaches it through a connection(); commands apply to a
// copy of the document, which is validated (validateDocument()) and swapped in
// only if valid (V-1), and every change is reported to every matching
// subscription of every connection, in application order.
//
// Not thread-safe (ADR-0004): the host calls it, and its connections, on its
// frame thread between frames. Connections borrow the session and must not
// outlive it -- its destructor CHECKs that every one has been closed. Not
// copyable or movable, since connections hold its address.
class AuthoringSession {
 public:
  // `source.scene` must not be nil. No document is open until a connection's
  // open() succeeds.
  explicit AuthoringSession(DocumentSource source);
  ~AuthoringSession();
  AuthoringSession(const AuthoringSession&) = delete;
  AuthoringSession& operator=(const AuthoringSession&) = delete;
  AuthoringSession(AuthoringSession&&) = delete;
  AuthoringSession& operator=(AuthoringSession&&) = delete;

  // The InProcess endpoint (ADR-0130 D2): a new connection, closed when the
  // returned object is destroyed.
  [[nodiscard]] std::unique_ptr<connection::AuthoringConnection> connect();

  [[nodiscard]] const DocumentSource& source() const noexcept;
  // The open document, read-only, for the host; nullptr until open().
  [[nodiscard]] const asset_system::scene::AuthoringScene* document() const noexcept;

  [[nodiscard]] Result<asset_system::ValidatedSceneData, connection::authoring::Error> cookRenderLook(
      connection::authoring::DocumentToken document, connection::authoring::ApplyId apply, std::uint64_t generation,
      const connection::authoring::RenderLookBasis& basis, std::span<const connection::authoring::SetProperty> values);

  // The host's scene sink (ADR-0131 D3); without one, apply() is NoSceneSink.
  void setSceneSink(SceneSink sink);
  void setSaveAsSink(SaveAsSink sink);
  void setCreateSceneSink(CreateSceneSink sink);
  void setPrefabSink(PrefabSink sink);
  void setPrefabSync(PrefabRead read, PrefabDigest digest, PrefabAssets assets);
  void setPrefabUpdateSink(PrefabUpdateSink sink);
  void setPrefabLookup(PrefabLookup lookup);
  void setSceneEnvironmentLookup(SceneEnvironmentLookup lookup);
  void setLookLutLookup(std::function<bool(const asset_system::AssetGuid&)> lookup);
  void setRecoveryStore(RecoveryStore& store);

  // The host reports that the Runtime swapped in an applied document (Plan
  // 0065 P4, ADR-0131 D5): every subscription receives Applied{generation}.
  void reportApplied(std::uint64_t generation);
  // One terminal report for this accepted identity. Stale/duplicate ids are ignored.
  // An Applied record/projection is updated before publishing its legacy event.
  void reportReload(connection::authoring::ApplyId id,
                    Result<std::uint64_t, connection::authoring::ReloadError> result,
                    std::optional<connection::authoring::SceneEnvironmentApplyDetail> environmentDetail = {});

  struct State;  // private to authoring_session.cpp

 private:
  std::unique_ptr<State> state_;
};

}  // namespace atlantis::authoring
