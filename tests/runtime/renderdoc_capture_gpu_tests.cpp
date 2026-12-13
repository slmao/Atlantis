// Spec 0192 R1/R2 / ADR-0233 D1/D2/D4 (Plan 0192 M2): live GPU RenderDoc
// frame capture over atlantis_runtime --listen 0 --session-file.
// Verifies:
//  1. Without ENABLE_VULKAN_RENDERDOC_CAPTURE, status.renderDocAttached == false
//     and control.captureRenderDoc returns NotAttached.
//  2. With ENABLE_VULKAN_RENDERDOC_CAPTURE=1 (when RenderDoc's Vulkan implicit
//     layer is installed on the host), status.renderDocAttached == true, and
//     control.captureRenderDoc produces valid non-empty .rdc files ("RDOC"
//     magic header) both while running (with active ViewportOverlay suppressed
//     when withOverlay == false) and while paused, across both Forward and
//     Deferred render paths, with clean Fatal Vulkan Validation Layers exit.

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

#include <array>
#include <chrono>
#include <cstdint>
#include <cstdio>
#include <cwctype>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <optional>
#include <random>
#include <string>
#include <vector>

#if defined(_WIN32) && defined(ATLANTIS_RUNTIME_EXECUTABLE)

namespace {

namespace fs = std::filesystem;
namespace connection = atlantis::connection;

constexpr const wchar_t* kHostClass = L"AtlantisRenderDocTestHost";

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
    path = fs::temp_directory_path() / ("atlantis_renderdoc_test_" + std::string(text));
    fs::remove_all(path);
    fs::create_directories(path);
  }
  ~TempDir() {
    std::error_code ec;
    fs::remove_all(path, ec);
  }
  fs::path path;
};

[[nodiscard]] bool equalsIgnoreCase(std::wstring_view a, std::wstring_view b) {
  if (a.size() != b.size()) return false;
  for (std::size_t i = 0; i < a.size(); ++i) {
    if (std::towlower(a[i]) != std::towlower(b[i])) return false;
  }
  return true;
}

[[nodiscard]] bool endsWithIgnoreCase(std::wstring_view value, std::wstring_view suffix) {
  if (value.size() < suffix.size()) return false;
  return equalsIgnoreCase(value.substr(value.size() - suffix.size()), suffix);
}

[[nodiscard]] bool isRenderDocLayerInstalled() {
  HKEY key = nullptr;
  if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, L"SOFTWARE\\Khronos\\Vulkan\\ImplicitLayers", 0, KEY_READ, &key) ==
      ERROR_SUCCESS) {
    DWORD index = 0;
    wchar_t name[1024];
    for (;;) {
      DWORD nameLen = static_cast<DWORD>(std::size(name));
      DWORD type = 0;
      DWORD disabled = 1;
      DWORD dataSize = sizeof(disabled);
      const LONG res = RegEnumValueW(key, index++, name, &nameLen, nullptr, &type,
                                     reinterpret_cast<LPBYTE>(&disabled), &dataSize);
      if (res == ERROR_NO_MORE_ITEMS) break;
      if (res != ERROR_SUCCESS) continue;
      if (type == REG_DWORD && disabled == 0) {
        const std::wstring_view pathView(name, nameLen);
        if (endsWithIgnoreCase(pathView, L"renderdoc.json") && fs::exists(fs::path(pathView))) {
          RegCloseKey(key);
          return true;
        }
      }
    }
    RegCloseKey(key);
  }
  return fs::exists(L"C:\\Program Files\\RenderDoc\\renderdoc.json");
}

// Builds a Windows UTF-16 environment block inheriting the current environment,
// with ENABLE_VULKAN_RENDERDOC_CAPTURE either set to "1" or removed.
[[nodiscard]] std::vector<wchar_t> buildChildEnvironment(bool enableRenderDoc) {
  std::vector<wchar_t> block;
  LPWCH env = GetEnvironmentStringsW();
  if (env != nullptr) {
    for (const wchar_t* entry = env; *entry != L'\0';) {
      const std::wstring_view line(entry);
      entry += line.size() + 1;
      const std::size_t eq = line.find(L'=');
      if (eq != std::wstring_view::npos && equalsIgnoreCase(line.substr(0, eq), L"ENABLE_VULKAN_RENDERDOC_CAPTURE")) {
        continue;
      }
      block.insert(block.end(), line.begin(), line.end());
      block.push_back(L'\0');
    }
    FreeEnvironmentStringsW(env);
  }
  if (enableRenderDoc) {
    constexpr std::wstring_view kEnable = L"ENABLE_VULKAN_RENDERDOC_CAPTURE=1";
    block.insert(block.end(), kEnable.begin(), kEnable.end());
    block.push_back(L'\0');
  }
  block.push_back(L'\0');
  return block;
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
      const bool exited = pumpUntil(60.0, [&] { return WaitForSingleObject(process.hProcess, 0) == WAIT_OBJECT_0; });
      if (!exited) TerminateProcess(process.hProcess, 99);
      DWORD exitCode = 99;
      GetExitCodeProcess(process.hProcess, &exitCode);
      CloseHandle(process.hThread);
      CloseHandle(process.hProcess);
      process = {};
      REQUIRE(exited);
      CHECK(exitCode == 0);
      CHECK_FALSE(fs::exists(sessionPath));
    }
    UnregisterClassW(kHostClass, GetModuleHandleW(nullptr));
  }

  ~ChildRuntime() {
    if (host != nullptr) DestroyWindow(host);
    if (process.hProcess != nullptr) {
      if (WaitForSingleObject(process.hProcess, 1000) != WAIT_OBJECT_0) TerminateProcess(process.hProcess, 99);
      CloseHandle(process.hThread);
      CloseHandle(process.hProcess);
    }
    UnregisterClassW(kHostClass, GetModuleHandleW(nullptr));
  }
};

ChildRuntime launchChild(const fs::path& dir, const std::wstring& renderPath, bool enableRenderDoc) {
  SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
  WNDCLASSEXW windowClass{};
  windowClass.cbSize = sizeof(windowClass);
  windowClass.lpfnWndProc = &hostProc;
  windowClass.hInstance = GetModuleHandleW(nullptr);
  windowClass.lpszClassName = kHostClass;
  RegisterClassExW(&windowClass);

  ChildRuntime child;
  child.host = CreateWindowExW(0, kHostClass, L"renderdoc-test-host", WS_OVERLAPPEDWINDOW | WS_CLIPCHILDREN, 80, 80,
                               640, 360, nullptr, nullptr, GetModuleHandleW(nullptr), nullptr);
  REQUIRE(child.host != nullptr);
  ShowWindow(child.host, SW_SHOW);

  child.sessionPath = dir / "runtime.session.json";
  std::wstring command = L"\"" + fs::path(ATLANTIS_RUNTIME_EXECUTABLE).wstring() + L"\" --render-path " + renderPath +
                         L" --listen 0 --session-file \"" + child.sessionPath.wstring() + L"\" --parent-window " +
                         std::to_wstring(static_cast<std::uint64_t>(reinterpret_cast<std::uintptr_t>(child.host)));
  std::vector<wchar_t> envBlock = buildChildEnvironment(enableRenderDoc);
  STARTUPINFOW startup{};
  startup.cb = sizeof(startup);
  REQUIRE(CreateProcessW(nullptr, command.data(), nullptr, nullptr, FALSE, CREATE_UNICODE_ENVIRONMENT, envBlock.data(),
                         nullptr, &startup, &child.process));

  std::optional<atlantis::remote::SessionInfo> info;
  const bool written = pumpUntil(120.0, [&] {
    if (WaitForSingleObject(child.process.hProcess, 0) == WAIT_OBJECT_0) return true;
    std::ifstream in(child.sessionPath, std::ios::binary);
    if (!in) return false;
    const std::string text((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
    const auto parsed = atlantis::remote::parseSession(text);
    if (parsed.isErr() || !parsed.value().window.has_value()) return false;
    info = parsed.value();
    return true;
  });
  REQUIRE(written);
  REQUIRE(info.has_value());
  child.info = *info;
  return child;
}

void verifyValidRdcFile(const std::string& utf8Path) {
  const fs::path path(std::u8string_view(reinterpret_cast<const char8_t*>(utf8Path.data()), utf8Path.size()));
  REQUIRE(fs::exists(path));
  REQUIRE(fs::is_regular_file(path));
  const auto size = fs::file_size(path);
  REQUIRE(size > 64);
  std::ifstream in(path, std::ios::binary);
  REQUIRE(in.good());
  std::array<char, 4> magic{};
  in.read(magic.data(), static_cast<std::streamsize>(magic.size()));
  REQUIRE(in.gcount() == 4);
  CHECK(magic == std::array<char, 4>{'R', 'D', 'O', 'C'});
}

atlantis::remote::RemoteOptions pumpingOptions() {
  atlantis::remote::RemoteOptions options;
  options.whileWaiting = [] {
    MSG msg;
    while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE)) DispatchMessageW(&msg);
  };
  return options;
}

}  // namespace

TEST_CASE("RenderDoc capture: unattached runtime reports renderDocAttached=false and returns NotAttached",
          "[runtime][gpu][renderdoc]") {
  TempDir dir;
  ChildRuntime child = launchChild(dir.path, L"deferred", false);
  auto connected = atlantis::remote::connectRemote(child.info, pumpingOptions());
  REQUIRE(connected.isOk());

  const connection::RuntimeStatus status = connected.value()->control().status();
  CHECK_FALSE(status.renderDocAttached);

  std::optional<connection::RenderDocCaptureResult> result;
  connected.value()->control().captureRenderDoc(
      connection::RenderDocCaptureRequest{(dir.path / "unattached").string(), std::string("Unattached"), false},
      [&](connection::RenderDocCaptureResult r) { result = std::move(r); });
  REQUIRE(result.has_value());
  REQUIRE(result->isErr());
  CHECK(result->error() == connection::RenderDocCaptureError::NotAttached);

  connected.value().reset();
  child.shutdown();
}

TEST_CASE("RenderDoc capture: attached runtime captures valid .rdc running and paused on Forward and Deferred paths",
          "[runtime][gpu][renderdoc]") {
  if (!isRenderDocLayerInstalled()) {
    SKIP("RenderDoc Vulkan implicit layer is not installed on this host");
  }

  for (const std::wstring renderPath : {std::wstring(L"forward"), std::wstring(L"deferred")}) {
    DYNAMIC_SECTION("render-path=" << (renderPath == L"forward" ? "forward" : "deferred")) {
      TempDir dir;
      ChildRuntime child = launchChild(dir.path, renderPath, true);
      auto connected = atlantis::remote::connectRemote(child.info, pumpingOptions());
      REQUIRE(connected.isOk());

      const connection::RuntimeStatus status = connected.value()->control().status();
      REQUIRE(status.renderDocAttached);

      // Install a ViewportOverlay and verify capture with withOverlay == false succeeds cleanly.
      connection::ViewportOverlay overlay;
      overlay.selection = {
          atlantis::asset_system::parseEntityGuid("52052052-0001-4052-8052-000000000001").value()};
      REQUIRE(connected.value()->control().setViewportOverlay(overlay).isOk());

      std::optional<connection::RenderDocCaptureResult> runningResult;
      connected.value()->control().captureRenderDoc(
          connection::RenderDocCaptureRequest{(dir.path / "running").string(),
                                              std::string("Atlantis Running"), false},
          [&](connection::RenderDocCaptureResult r) { runningResult = std::move(r); });
      REQUIRE(runningResult.has_value());
      REQUIRE(runningResult->isOk());
      CHECK(runningResult->value().frame > 0);
      verifyValidRdcFile(runningResult->value().path);

      // Pause and verify capture still completes on the next presented frame.
      connected.value()->control().pause();
      REQUIRE(connected.value()->control().status().paused);

      std::optional<connection::RenderDocCaptureResult> pausedResult;
      connected.value()->control().captureRenderDoc(
          connection::RenderDocCaptureRequest{(dir.path / "paused").string(),
                                              std::string("Atlantis Paused"), true},
          [&](connection::RenderDocCaptureResult r) { pausedResult = std::move(r); });
      REQUIRE(pausedResult.has_value());
      REQUIRE(pausedResult->isOk());
      CHECK(pausedResult->value().frame > runningResult->value().frame);
      verifyValidRdcFile(pausedResult->value().path);

      connected.value().reset();
      child.shutdown();
    }
  }
}

#endif  // defined(_WIN32) && defined(ATLANTIS_RUNTIME_EXECUTABLE)
