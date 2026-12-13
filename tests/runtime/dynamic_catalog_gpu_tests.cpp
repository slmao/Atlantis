// Spec 0194 R1/R4 / ADR-0235 D1/D2 (Plan 0194 M4): live GPU & pre-GPU
// verification of dynamic `--catalog`, `--scene-guid`, and paired
// `--catalog-source` + `--assets-root` on `atlantis_runtime`.
// Verifies:
//  1. Fail-fast pre-GPU exits (`InitializationFailed`) on missing catalog,
//     missing scene GUID, and non-scene GUID (e.g. mesh record).
//  2. Read-only external `--catalog` + `--scene-guid`: renders cleanly under
//     Fatal VVL, serves cooked `assets.list()` from the isolated external
//     catalog, and refuses `authoring.*` with `NoAuthoring`.
//  3. Paired `--catalog` + `--scene-guid` + `--catalog-source` + `--assets-root`:
//     opens the isolated hand-authored source (never touching the repo checkout),
//     applies a node-name edit cleanly (`ApplyState::Applied`), and saves to
//     the isolated source tree.

#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/remote/remote_client.h>
#include <atlantis/remote/session_file.h>

#if defined(_WIN32)
#ifndef NOMINMAX
#define NOMINMAX
#endif
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#endif

#include <catch2/catch_test_macros.hpp>

#include <algorithm>
#include <chrono>
#include <cstdint>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <optional>
#include <random>
#include <string>
#include <string_view>
#include <vector>

#if defined(_WIN32) && defined(ATLANTIS_RUNTIME_EXECUTABLE) && defined(ATLANTIS_RUNTIME_SCENE_GUID) && \
    defined(ATLANTIS_ASSETS_DIR) && defined(ATLANTIS_BUILD_DIR)

namespace {

namespace fs = std::filesystem;
namespace as = atlantis::asset_system;
namespace connection = atlantis::connection;

constexpr const wchar_t* kHostClass = L"AtlantisDynamicCatalogTestHost";

LRESULT CALLBACK hostProc(HWND hwnd, UINT message, WPARAM wParam, LPARAM lParam) {
  return DefWindowProcW(hwnd, message, wParam, lParam);
}

template <typename Done>
bool pumpUntil(double seconds, Done done) {
  const auto end = std::chrono::steady_clock::now() + std::chrono::duration<double>(seconds);
  while (std::chrono::steady_clock::now() < end) {
    MSG msg;
    while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE)) {
      TranslateMessage(&msg);
      DispatchMessageW(&msg);
    }
    if (done()) return true;
    Sleep(10);
  }
  return done();
}

struct TempDir {
  TempDir() {
    std::random_device device;
    char text[32];
    std::snprintf(text, sizeof(text), "%08x%08x", device(), device());
    path = fs::temp_directory_path() / ("atlantis_dyncat_test_" + std::string(text));
    fs::remove_all(path);
    fs::create_directories(path);
  }
  ~TempDir() {
    std::error_code ec;
    fs::remove_all(path, ec);
  }
  fs::path path;
};

[[nodiscard]] std::wstring toWide(std::string_view utf8) {
  if (utf8.empty()) return {};
  const int len = MultiByteToWideChar(CP_UTF8, 0, utf8.data(), static_cast<int>(utf8.size()), nullptr, 0);
  REQUIRE(len > 0);
  std::wstring out(static_cast<std::size_t>(len), L'\0');
  MultiByteToWideChar(CP_UTF8, 0, utf8.data(), static_cast<int>(utf8.size()), out.data(), len);
  return out;
}

[[nodiscard]] std::wstring quoteArg(const std::wstring& value) {
  std::wstring out = L"\"";
  for (const wchar_t c : value) {
    if (c == L'"') out += L"\\\"";
    else out += c;
  }
  out += L"\"";
  return out;
}

[[nodiscard]] std::optional<DWORD> runShortCommand(const std::vector<std::wstring>& args, double timeoutSeconds = 15.0) {
  std::wstring cmd = quoteArg(toWide(ATLANTIS_RUNTIME_EXECUTABLE));
  for (const auto& arg : args) {
    cmd += L' ';
    cmd += quoteArg(arg);
  }
  STARTUPINFOW si{};
  si.cb = sizeof(si);
  PROCESS_INFORMATION pi{};
  const BOOL ok = CreateProcessW(nullptr, cmd.data(), nullptr, nullptr, FALSE, CREATE_NO_WINDOW, nullptr, nullptr, &si,
                                 &pi);
  if (!ok) return std::nullopt;
  const DWORD wait = WaitForSingleObject(pi.hProcess, static_cast<DWORD>(timeoutSeconds * 1000.0));
  DWORD exitCode = 0;
  if (wait == WAIT_OBJECT_0) {
    GetExitCodeProcess(pi.hProcess, &exitCode);
  } else {
    TerminateProcess(pi.hProcess, 1);
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    return std::nullopt;
  }
  CloseHandle(pi.hThread);
  CloseHandle(pi.hProcess);
  return exitCode;
}

struct ChildRuntime {
  HWND host = nullptr;
  PROCESS_INFORMATION process{};
  atlantis::remote::SessionInfo info;
  fs::path sessionPath;

  void shutdown() {
    if (host != nullptr) {
      DestroyWindow(host);
      host = nullptr;
    }
    if (process.hProcess != nullptr) {
      if (WaitForSingleObject(process.hProcess, 15000) != WAIT_OBJECT_0) {
        TerminateProcess(process.hProcess, 1);
        WaitForSingleObject(process.hProcess, 5000);
      }
      DWORD code = 0;
      GetExitCodeProcess(process.hProcess, &code);
      CHECK(code == 0);
      CloseHandle(process.hThread);
      CloseHandle(process.hProcess);
      process = {};
    }
  }

  ~ChildRuntime() { shutdown(); }
};

[[nodiscard]] ChildRuntime launchChildRuntime(const fs::path& workDir, const std::vector<std::wstring>& extraArgs) {
  static bool registered = [] {
    WNDCLASSW wc{};
    wc.lpfnWndProc = hostProc;
    wc.hInstance = GetModuleHandleW(nullptr);
    wc.lpszClassName = kHostClass;
    RegisterClassW(&wc);
    return true;
  }();
  REQUIRE(registered);

  ChildRuntime child;
  child.host = CreateWindowExW(0, kHostClass, L"DynamicCatalogTestHost", WS_OVERLAPPEDWINDOW, 40, 40, 640, 480,
                               nullptr, nullptr, GetModuleHandleW(nullptr), nullptr);
  REQUIRE(child.host != nullptr);
  ShowWindow(child.host, SW_SHOWNOACTIVATE);
  UpdateWindow(child.host);

  child.sessionPath = workDir / "runtime.session.json";
  std::wstring cmd = quoteArg(toWide(ATLANTIS_RUNTIME_EXECUTABLE));
  for (const auto& arg : extraArgs) {
    cmd += L' ';
    cmd += quoteArg(arg);
  }
  cmd += L" --listen 0 --session-file " + quoteArg(child.sessionPath.wstring());
  cmd += L" --parent-window " + std::to_wstring(reinterpret_cast<std::uintptr_t>(child.host));

  STARTUPINFOW si{};
  si.cb = sizeof(si);
  const BOOL ok = CreateProcessW(nullptr, cmd.data(), nullptr, nullptr, FALSE, 0, nullptr, nullptr, &si,
                                 &child.process);
  REQUIRE(ok == TRUE);

  bool ready = pumpUntil(60.0, [&] {
    if (WaitForSingleObject(child.process.hProcess, 0) == WAIT_OBJECT_0) return true;
    if (!fs::exists(child.sessionPath)) return false;
    auto parsed = atlantis::remote::readSessionFile(child.sessionPath);
    if (parsed.isErr() || !parsed.value().window.has_value()) return false;
    child.info = parsed.value();
    return true;
  });
  REQUIRE(ready);
  REQUIRE(WaitForSingleObject(child.process.hProcess, 0) == WAIT_TIMEOUT);
  return child;
}

// Stages an isolated external cooked catalog containing the integrated_showcase_demo
// closure (copied out of the build tree into `destCatalogDir`) and returns its catalog path
// plus the record count and one non-scene (mesh) GUID from that catalog.
struct StagedExternalCatalog {
  fs::path catalogPath;
  std::size_t recordCount = 0;
  as::AssetGuid meshGuid;
};

[[nodiscard]] StagedExternalCatalog stageExternalCatalog(const fs::path& destCatalogDir) {
  const fs::path buildDir(ATLANTIS_BUILD_DIR);
  const fs::path closureSrc = buildDir / "integrated_showcase_demo.catalog.txt";
  REQUIRE(fs::exists(closureSrc));

  auto loaded = as::loadAssetCatalog(closureSrc.generic_string());
  REQUIRE(loaded.isOk());
  const auto& catalog = loaded.value();
  REQUIRE_FALSE(catalog.records().empty());

  fs::create_directories(destCatalogDir);
  const fs::path destCatalog = destCatalogDir / "asset_catalog.txt";
  fs::copy_file(closureSrc, destCatalog, fs::copy_options::overwrite_existing);

  StagedExternalCatalog staged;
  staged.catalogPath = destCatalog;
  staged.recordCount = catalog.records().size();
  bool foundMesh = false;
  for (const auto& record : catalog.records()) {
    if (!foundMesh && record.type == as::CatalogAssetType::Mesh) {
      staged.meshGuid = record.guid;
      foundMesh = true;
    }
    const fs::path artSrc(record.artifact);
    const fs::path metaSrc(record.metadata);
    const fs::path artRel = artSrc.is_absolute() ? fs::relative(artSrc, buildDir) : artSrc;
    const fs::path metaRel = metaSrc.is_absolute() ? fs::relative(metaSrc, buildDir) : metaSrc;
    fs::create_directories((destCatalogDir / artRel).parent_path());
    fs::create_directories((destCatalogDir / metaRel).parent_path());
    fs::copy_file(artSrc.is_absolute() ? artSrc : (buildDir / artSrc), destCatalogDir / artRel,
                  fs::copy_options::overwrite_existing);
    fs::copy_file(metaSrc.is_absolute() ? metaSrc : (buildDir / metaSrc), destCatalogDir / metaRel,
                  fs::copy_options::overwrite_existing);
  }
  REQUIRE(foundMesh);
  return staged;
}

}  // namespace

TEST_CASE("Dynamic catalog fail-fast exits before GPU init on missing catalog, missing GUID, or non-scene GUID",
          "[runtime][gpu][dynamic_catalog]") {
  TempDir temp;
  const auto staged = stageExternalCatalog(temp.path / "ext_catalog");

  // 1. Nonexistent catalog path.
  const auto missingCatalog =
      runShortCommand({L"--catalog", (temp.path / "does_not_exist.txt").wstring(), L"--scene-guid",
                       toWide(ATLANTIS_RUNTIME_SCENE_GUID)});
  REQUIRE(missingCatalog.has_value());
  CHECK(*missingCatalog != 0);

  // 2. Valid external catalog, but unknown scene GUID.
  const auto unknownGuid =
      runShortCommand({L"--catalog", staged.catalogPath.wstring(), L"--scene-guid",
                       L"1940ffff-1940-4940-8940-00000000ffff"});
  REQUIRE(unknownGuid.has_value());
  CHECK(*unknownGuid != 0);

  // 3. Valid external catalog, GUID exists as type=mesh rather than type=scene.
  const auto wrongType = runShortCommand(
      {L"--catalog", staged.catalogPath.wstring(), L"--scene-guid", toWide(as::toString(staged.meshGuid))});
  REQUIRE(wrongType.has_value());
  CHECK(*wrongType != 0);
}

TEST_CASE("Dynamic external --catalog + --scene-guid runs read-only by default under Fatal VVL",
          "[runtime][gpu][dynamic_catalog]") {
  TempDir temp;
  const auto staged = stageExternalCatalog(temp.path / "ext_catalog");
  const auto expectedScene = as::parseAssetGuid(ATLANTIS_RUNTIME_SCENE_GUID).value();

  ChildRuntime child = launchChildRuntime(
      temp.path, {L"--catalog", staged.catalogPath.wstring(), L"--scene-guid", toWide(ATLANTIS_RUNTIME_SCENE_GUID)});

  auto connected = atlantis::remote::connectRemote(child.info);
  REQUIRE(connected.isOk());
  auto& session = *connected.value();
  CHECK(session.scene() == expectedScene);

  // Cooked catalog queries come from the isolated external closure catalog.
  auto listed = session.assets().listAssets();
  REQUIRE(listed.isOk());
  CHECK_FALSE(session.failure().has_value());
  CHECK(listed.value().size() == staged.recordCount);

  // World queries work cleanly.
  auto entities = session.connection().listEntities();
  CHECK_FALSE(entities.empty());
  CHECK_FALSE(session.failure().has_value());

  // Authoring is explicitly disabled (NoAuthoring -> ProtocolError on separate client).
  auto authoringClient = atlantis::remote::connectRemote(child.info);
  REQUIRE(authoringClient.isOk());
  const auto openResult = authoringClient.value()->authoring().open();
  CHECK(openResult.isErr());
  CHECK(authoringClient.value()->failure() == atlantis::remote::RemoteError::ProtocolError);

  child.shutdown();
}

TEST_CASE("Dynamic external --catalog with paired --catalog-source and --assets-root enables isolated live authoring",
          "[runtime][gpu][dynamic_catalog]") {
  TempDir temp;
  const auto staged = stageExternalCatalog(temp.path / "ext_catalog");
  const fs::path repoAssets(ATLANTIS_ASSETS_DIR);
  const fs::path extAssets = temp.path / "ext_assets";
  const fs::path sceneRel = fs::path("scenes") / "integrated_showcase_demo.scene.txt";
  fs::create_directories((extAssets / sceneRel).parent_path());
  const fs::path extScenePath = extAssets / sceneRel;
  fs::copy_file(repoAssets / sceneRel, extScenePath, fs::copy_options::overwrite_existing);

  const fs::path extCatalogSource = temp.path / "ext_catalog_source.txt";
  {
    std::ofstream out(extCatalogSource, std::ios::binary);
    out << "atlantis_asset_catalog_source_version: 1\n"
        << "entry_count: 1\n"
        << "asset: guid=" << ATLANTIS_RUNTIME_SCENE_GUID
        << " type=scene root=assets path=scenes/integrated_showcase_demo.scene.txt\n";
  }

  // Record repo scene bytes before test to prove repo checkout is untouched.
  std::string repoBefore;
  {
    std::ifstream in(repoAssets / sceneRel, std::ios::binary);
    repoBefore.assign((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
  }

  ChildRuntime child = launchChildRuntime(
      temp.path,
      {L"--catalog", staged.catalogPath.wstring(), L"--scene-guid", toWide(ATLANTIS_RUNTIME_SCENE_GUID),
       L"--catalog-source", extCatalogSource.wstring(), L"--assets-root", extAssets.wstring()});

  auto connected = atlantis::remote::connectRemote(child.info);
  REQUIRE(connected.isOk());
  auto& session = *connected.value();

  REQUIRE(session.authoring().open().isOk());
  const auto doc = session.authoring().document();
  REQUIRE(doc.has_value());
  CHECK(doc->provenance == connection::authoring::Provenance::HandAuthored);
  CHECK(fs::weakly_canonical(fs::path(doc->sourcePath)) == fs::weakly_canonical(extScenePath));

  auto nodes = session.authoring().listNodes();
  REQUIRE(nodes.isOk());
  REQUIRE_FALSE(nodes.value().empty());
  const auto targetNode = nodes.value().front().node;

  constexpr const char* kEditedName = "DynamicCatalogEdited0194";
  (void)session.authoring().submit(connection::authoring::SetNodeName{targetNode, kEditedName});
  REQUIRE(session.authoring().drainFailures().empty());

  const auto applyReceipt = session.authoring().applyTracked();
  REQUIRE(applyReceipt.isOk());
  bool applied = pumpUntil(30.0, [&] {
    const auto status = session.authoring().applyStatus(applyReceipt.value().id);
    return status.isOk() && status.value().request.has_value() &&
           status.value().request->state == connection::authoring::ApplyState::Applied;
  });
  REQUIRE(applied);

  REQUIRE(session.authoring().save().isOk());
  child.shutdown();

  // Verify the isolated external scene file contains the edit and the repo file is byte-identical.
  std::string extAfter;
  {
    std::ifstream in(extScenePath, std::ios::binary);
    extAfter.assign((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
  }
  CHECK(extAfter.find(kEditedName) != std::string::npos);

  std::string repoAfter;
  {
    std::ifstream in(repoAssets / sceneRel, std::ios::binary);
    repoAfter.assign((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
  }
  CHECK(repoAfter == repoBefore);
}

#endif
