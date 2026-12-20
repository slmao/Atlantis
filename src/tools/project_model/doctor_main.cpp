#include <atlantis/tools/project_model/project_manifest.h>
#include <atlantis/tools/project_model/sdk_manifest.h>
#include <atlantis/tools/project_model/semver.h>

#include "src/json_util.h"

#define WIN32_LEAN_AND_MEAN
#include <windows.h>

#define VK_NO_PROTOTYPES
#include <vulkan/vulkan_core.h>

#include <cstdio>
#include <cstdlib>
#include <filesystem>
#include <iostream>
#include <optional>
#include <string>
#include <string_view>
#include <vector>

namespace {

using namespace atlantis::tools::project_model;

struct CheckResult {
  std::string name;
  bool passed = false;
  std::string detail;
  std::string fix;
};

[[nodiscard]] std::filesystem::path executableDirectory() {
  std::wstring buf(MAX_PATH, L'\0');
  for (;;) {
    const DWORD len = GetModuleFileNameW(nullptr, buf.data(), static_cast<DWORD>(buf.size()));
    if (len == 0) return {};
    if (len < buf.size() - 1) {
      buf.resize(len);
      return std::filesystem::path(buf).parent_path();
    }
    buf.resize(buf.size() * 2);
  }
}

[[nodiscard]] std::optional<std::string> getEnvString(const char* name) {
  char* raw = nullptr;
  std::size_t len = 0;
  if (_dupenv_s(&raw, &len, name) != 0 || raw == nullptr) return std::nullopt;
  std::string val(raw);
  std::free(raw);
  if (val.empty()) return std::nullopt;
  return val;
}

[[nodiscard]] std::filesystem::path resolveSdkRoot(const std::optional<std::string>& explicitSdk) {
  if (explicitSdk.has_value()) return std::filesystem::path(*explicitSdk);
  if (auto env = getEnvString("ATLANTIS_SDK_ROOT")) return std::filesystem::path(*env);
  const auto exeDir = executableDirectory();
  if (!exeDir.empty()) return exeDir.parent_path();
  return {};
}

// Dynamically loads bin/atlantis_runtime_capi.dll and verifies ABI >= 1.7.0 (Spec 0233 R2).
[[nodiscard]] CheckResult checkRuntimeCapi(const std::filesystem::path& sdkRoot) {
  if (sdkRoot.empty()) {
    return {"runtime_capi", false, "SDK root unresolved; cannot locate bin/atlantis_runtime_capi.dll",
            "Pass --sdk <dir> or set ATLANTIS_SDK_ROOT."};
  }
  const std::filesystem::path dllPath = sdkRoot / "bin" / "atlantis_runtime_capi.dll";
  std::error_code ec;
  if (!std::filesystem::is_regular_file(dllPath, ec)) {
    return {"runtime_capi", false, "bin/atlantis_runtime_capi.dll not found in SDK root",
            "Rebuild or re-extract the Atlantis Windows SDK distribution."};
  }
  const std::filesystem::path absPath = std::filesystem::absolute(dllPath, ec);
  const UINT prevMode = SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOOPENFILEERRORBOX);
  HMODULE lib = ec ? LoadLibraryW(dllPath.c_str())
                   : LoadLibraryExW(absPath.c_str(), nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
  SetErrorMode(prevMode);
  if (lib == nullptr) {
    return {"runtime_capi", false,
            "failed to load bin/atlantis_runtime_capi.dll (Win32 error " + std::to_string(GetLastError()) + ")",
            "Install the Visual C++ Redistributable and verify Vulkan runtime DLLs."};
  }
  struct LibGuard {
    HMODULE mod;
    ~LibGuard() {
      if (mod != nullptr) FreeLibrary(mod);
    }
  } guard{lib};

  using AbiVersionFn = void (*)(std::uint32_t*, std::uint32_t*, std::uint32_t*);
  auto getAbi = reinterpret_cast<AbiVersionFn>(GetProcAddress(lib, "atlantis_rt_abi_version"));
  if (getAbi == nullptr) {
    return {"runtime_capi", false, "atlantis_rt_abi_version export missing in atlantis_runtime_capi.dll",
            "Reinstall a matching Atlantis Windows SDK."};
  }
  std::uint32_t major = 0, minor = 0, patch = 0;
  getAbi(&major, &minor, &patch);
  const std::string ver = std::to_string(major) + "." + std::to_string(minor) + "." + std::to_string(patch);
  if (major != 1 || minor < 8) {
    return {"runtime_capi", false,
            "atlantis_runtime_capi ABI " + ver + " does not satisfy required >= 1.8.0",
            "Upgrade to an Atlantis SDK providing runtime C ABI 1.8.0 or newer."};
  }
  return {"runtime_capi", true, "atlantis_runtime_capi " + ver, ""};
}

[[nodiscard]] std::filesystem::path resolveAndroidSdkRoot() {
  std::error_code ec;
  for (const char* var : {"ANDROID_HOME", "ANDROID_SDK_ROOT"}) {
    if (auto env = getEnvString(var)) {
      std::filesystem::path p(*env);
      if (std::filesystem::is_directory(p, ec)) return p;
    }
  }
  if (auto localApp = getEnvString("LOCALAPPDATA")) {
    std::filesystem::path fallback = std::filesystem::path(*localApp) / "Android" / "Sdk";
    if (std::filesystem::is_directory(fallback, ec)) return fallback;
  }
  return {};
}

[[nodiscard]] CheckResult checkAndroidSdk(const std::filesystem::path& androidSdk) {
  std::error_code ec;
  if (androidSdk.empty() || !std::filesystem::is_directory(androidSdk / "platforms", ec)) {
    return {"android_sdk", false, "Android SDK directory or platforms/ not found",
            "Install Android SDK (platforms;android-36, build-tools;36.0.0) and set ANDROID_HOME."};
  }
  return {"android_sdk", true, androidSdk.generic_string(), ""};
}

[[nodiscard]] CheckResult checkAndroidNdk(const std::filesystem::path& androidSdk) {
  std::error_code ec;
  std::vector<std::filesystem::path> candidates;
  for (const char* var : {"ANDROID_NDK_HOME", "ANDROID_NDK_ROOT"}) {
    if (auto env = getEnvString(var)) candidates.emplace_back(*env);
  }
  if (!androidSdk.empty()) {
    candidates.push_back(androidSdk / "ndk" / "29.0.14206865");
  }
  for (const auto& dir : candidates) {
    if (std::filesystem::is_regular_file(dir / "build" / "cmake" / "android.toolchain.cmake", ec)) {
      return {"android_ndk", true, dir.generic_string(), ""};
    }
  }
  return {"android_ndk", false, "Android NDK 29.0.14206865 not found",
          "Install Android NDK 29.0.14206865 under <ANDROID_HOME>/ndk/29.0.14206865 or set ANDROID_NDK_HOME."};
}

[[nodiscard]] CheckResult checkDotnetAndroidWorkload() {
  FILE* pipe = _popen("dotnet workload list 2>nul", "r");
  if (pipe == nullptr) {
    return {"dotnet_android", false, "failed to invoke dotnet workload list",
            "Run 'dotnet workload install android' from a directory outside Atlantis NuGet.config."};
  }
  std::string output;
  char chunk[256];
  while (std::fgets(chunk, sizeof(chunk), pipe) != nullptr) output.append(chunk);
  const int rc = _pclose(pipe);
  if (rc != 0 || output.find("android") == std::string::npos) {
    return {"dotnet_android", false, ".NET android workload not installed",
            "Run 'dotnet workload install android'."};
  }
  return {"dotnet_android", true, ".NET android workload installed", ""};
}

[[nodiscard]] CheckResult checkAndroidRuntimeCapi(const std::filesystem::path& sdkRoot,
                                                  const std::optional<SdkManifest>& loadedSdk) {
  std::error_code ec;
  std::filesystem::path rel = "android/arm64-v8a/libatlantis_runtime_capi.so";
  if (loadedSdk.has_value() && loadedSdk->android.has_value() && loadedSdk->android->runtimeCapiArm64.has_value()) {
    rel = *loadedSdk->android->runtimeCapiArm64;
  }
  const std::filesystem::path soPath = sdkRoot / rel;
  if (sdkRoot.empty() || !std::filesystem::is_regular_file(soPath, ec)) {
    return {"android_runtime_capi", false, "missing " + rel.generic_string() + " in SDK",
            "Cross-compile atlantis_runtime_capi for arm64-v8a and stage with -DATLANTIS_ANDROID_CAPI_SO=<path>."};
  }
  return {"android_runtime_capi", true, soPath.generic_string(), ""};
}

[[nodiscard]] CheckResult checkVulkanRuntime() {
  HMODULE lib = LoadLibraryA("vulkan-1.dll");
  if (lib == nullptr) {
    return {"vulkan", false, "vulkan-1.dll could not be loaded", "Install a Vulkan 1.1+ GPU driver."};
  }
  struct LibGuard {
    HMODULE mod;
    ~LibGuard() {
      if (mod != nullptr) FreeLibrary(mod);
    }
  } guard{lib};

  auto getProc = reinterpret_cast<PFN_vkGetInstanceProcAddr>(GetProcAddress(lib, "vkGetInstanceProcAddr"));
  if (getProc == nullptr) {
    return {"vulkan", false, "vkGetInstanceProcAddr missing in vulkan-1.dll", "Reinstall GPU Vulkan drivers."};
  }

  std::uint32_t apiVersion = VK_API_VERSION_1_0;
  if (auto enumVer = reinterpret_cast<PFN_vkEnumerateInstanceVersion>(getProc(nullptr, "vkEnumerateInstanceVersion"))) {
    if (enumVer(&apiVersion) != VK_SUCCESS) apiVersion = VK_API_VERSION_1_0;
  }
  const std::string verStr = std::to_string(VK_API_VERSION_MAJOR(apiVersion)) + "." +
                             std::to_string(VK_API_VERSION_MINOR(apiVersion)) + "." +
                             std::to_string(VK_API_VERSION_PATCH(apiVersion));

  auto createInstance = reinterpret_cast<PFN_vkCreateInstance>(getProc(nullptr, "vkCreateInstance"));
  if (createInstance == nullptr) {
    return {"vulkan", false, "vkCreateInstance unavailable (loader " + verStr + ")", "Reinstall GPU Vulkan drivers."};
  }

  VkApplicationInfo appInfo{};
  appInfo.sType = VK_STRUCTURE_TYPE_APPLICATION_INFO;
  appInfo.pApplicationName = "atlantis_doctor";
  appInfo.apiVersion = VK_API_VERSION_1_1;
  VkInstanceCreateInfo createInfo{};
  createInfo.sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO;
  createInfo.pApplicationInfo = &appInfo;

  VkInstance instance = VK_NULL_HANDLE;
  if (createInstance(&createInfo, nullptr, &instance) != VK_SUCCESS || instance == VK_NULL_HANDLE) {
    return {"vulkan", false, "vkCreateInstance failed (loader " + verStr + ")", "Verify a Vulkan 1.1+ GPU driver is active."};
  }

  auto destroyInstance = reinterpret_cast<PFN_vkDestroyInstance>(getProc(instance, "vkDestroyInstance"));
  auto enumDevices = reinterpret_cast<PFN_vkEnumeratePhysicalDevices>(getProc(instance, "vkEnumeratePhysicalDevices"));
  auto getProps = reinterpret_cast<PFN_vkGetPhysicalDeviceProperties>(getProc(instance, "vkGetPhysicalDeviceProperties"));

  std::uint32_t count = 0;
  std::string deviceName;
  if (enumDevices != nullptr && enumDevices(instance, &count, nullptr) == VK_SUCCESS && count > 0) {
    std::vector<VkPhysicalDevice> devices(count);
    if (enumDevices(instance, &count, devices.data()) == VK_SUCCESS && count > 0 && getProps != nullptr) {
      VkPhysicalDeviceProperties props{};
      getProps(devices[0], &props);
      deviceName = props.deviceName;
    }
  }
  if (destroyInstance != nullptr) destroyInstance(instance, nullptr);

  if (count == 0) {
    return {"vulkan", false, "loader " + verStr + " found, but 0 Vulkan physical devices", "Install a Vulkan-capable GPU driver."};
  }
  const std::string info = "Vulkan " + verStr + " (" + std::to_string(count) + " device(s)" +
                           (deviceName.empty() ? "" : ": " + deviceName) + ")";
  return {"vulkan", true, info, ""};
}

[[nodiscard]] CheckResult checkDotnetSdk(const SemVer& minVersion) {
  FILE* pipe = _popen("dotnet --version 2>nul", "r");
  if (pipe == nullptr) {
    return {"dotnet", false, "failed to launch dotnet", "Install the .NET " + toString(minVersion) + "+ SDK."};
  }
  std::string output;
  char chunk[128];
  while (std::fgets(chunk, sizeof(chunk), pipe) != nullptr) output.append(chunk);
  const int rc = _pclose(pipe);

  while (!output.empty() && (output.back() == '\r' || output.back() == '\n' || output.back() == ' ')) {
    output.pop_back();
  }
  if (rc != 0 || output.empty()) {
    return {"dotnet", false, "dotnet SDK not found on PATH", "Install the .NET " + toString(minVersion) + "+ SDK."};
  }
  const std::string_view coreVersion = std::string_view(output).substr(0, output.find('-'));
  const auto found = parseSemVer(coreVersion);
  if (!found.has_value()) {
    return {"dotnet", false, "unrecognized dotnet version: " + output, "Install .NET " + toString(minVersion) + "+ SDK."};
  }
  const SemVer floor{minVersion.major, minVersion.minor, 0};
  if (!isEngineVersionCompatible(*found, floor)) {
    return {"dotnet", false,
            "dotnet " + output + " does not satisfy required " + std::to_string(minVersion.major) + "." +
                std::to_string(minVersion.minor) + ".x",
            "Install .NET SDK " + toString(minVersion) + " or newer matching major.minor."};
  }
  return {"dotnet", true, "dotnet " + output, ""};
}

void printJson(const std::vector<CheckResult>& checks, bool allPassed) {
  using detail::escapeJsonString;
  std::cout << "{\"ok\":" << (allPassed ? "true" : "false") << ",\"checks\":[";
  for (std::size_t i = 0; i < checks.size(); ++i) {
    if (i > 0) std::cout << ",";
    const auto& c = checks[i];
    std::cout << "{\"name\":" << escapeJsonString(c.name) << ",\"passed\":" << (c.passed ? "true" : "false")
              << ",\"detail\":" << escapeJsonString(c.detail);
    if (!c.fix.empty()) std::cout << ",\"fix\":" << escapeJsonString(c.fix);
    std::cout << "}";
  }
  std::cout << "]}\n";
}

void printUsage() {
  std::cerr << "usage: atlantis_doctor [--sdk <dir>] [--project <dir|atlantis.project.json>] [--android] [--json]\n";
}

}  // namespace

int main(int argc, char** argv) {
  std::optional<std::string> sdkArg;
  std::optional<std::string> projectArg;
  bool androidMode = false;
  bool jsonMode = false;

  for (int i = 1; i < argc; ++i) {
    const std::string_view arg = argv[i];
    if (arg == "--sdk") {
      if (i + 1 >= argc || sdkArg.has_value()) {
        printUsage();
        return 2;
      }
      sdkArg = argv[++i];
    } else if (arg == "--project") {
      if (i + 1 >= argc || projectArg.has_value()) {
        printUsage();
        return 2;
      }
      projectArg = argv[++i];
    } else if (arg == "--android") {
      androidMode = true;
    } else if (arg == "--json") {
      jsonMode = true;
    } else if (arg == "--help" || arg == "-h") {
      printUsage();
      return 0;
    } else {
      std::cerr << "atlantis_doctor: unrecognized argument: " << arg << "\n";
      printUsage();
      return 2;
    }
  }

  std::vector<CheckResult> checks;
  std::optional<SdkManifest> loadedSdk;
  const std::filesystem::path sdkRoot = resolveSdkRoot(sdkArg);
  if (sdkRoot.empty()) {
    checks.push_back({"sdk", false, "could not determine SDK root directory", "Pass --sdk <dir> or set ATLANTIS_SDK_ROOT."});
  } else {
    auto sdkRes = loadSdkManifest(sdkRoot / "sdk_manifest.json");
    if (sdkRes.isErr()) {
      checks.push_back({"sdk", false, sdkRes.error().message, "Point --sdk to a valid precompiled Atlantis SDK directory."});
    } else {
      auto diskRes = validateSdkOnDisk(sdkRoot, sdkRes.value());
      if (diskRes.isErr()) {
        checks.push_back({"sdk", false, diskRes.error().message, "Re-extract or rebuild the Atlantis Windows SDK distribution."});
      } else {
        loadedSdk = std::move(sdkRes.value());
        const std::string detail = "Atlantis SDK " + toString(loadedSdk->engineVersion) + " (" + loadedSdk->platform +
                                   ", " + std::to_string(diskRes.value()) + " shaders)";
        checks.push_back({"sdk", true, detail, ""});
      }
    }
  }

  checks.push_back(checkRuntimeCapi(sdkRoot));
  checks.push_back(checkVulkanRuntime());
  checks.push_back(checkDotnetSdk(loadedSdk.has_value() ? loadedSdk->dotnetSdk : SemVer{10, 0, 100}));
  if (androidMode) {
    const std::filesystem::path androidSdk = resolveAndroidSdkRoot();
    checks.push_back(checkAndroidSdk(androidSdk));
    checks.push_back(checkAndroidNdk(androidSdk));
    checks.push_back(checkDotnetAndroidWorkload());
    checks.push_back(checkAndroidRuntimeCapi(sdkRoot, loadedSdk));
  }

  if (projectArg.has_value()) {
    std::filesystem::path inputPath(*projectArg);
    std::error_code ec;
    std::filesystem::path manifestPath =
        std::filesystem::is_directory(inputPath, ec) ? (inputPath / "atlantis.project.json") : inputPath;
    std::filesystem::path projectRoot = manifestPath.parent_path();
    if (projectRoot.empty()) projectRoot = ".";

    auto projRes = loadProjectManifest(manifestPath);
    if (projRes.isErr()) {
      checks.push_back({"project", false, projRes.error().message, "Fix atlantis.project.json schema errors."});
    } else {
      auto validRes = validateProjectOnDisk(projectRoot, projRes.value(), loadedSdk ? &(*loadedSdk) : nullptr);
      if (validRes.isErr()) {
        checks.push_back({"project", false, validRes.error().message,
                          "Ensure project paths, catalog entry, and engineVersion match the active SDK."});
      } else {
        checks.push_back({"project", true,
                          projRes.value().name + " (engine " + toString(projRes.value().engineVersion) + ")", ""});
      }
    }
  }

  bool allPassed = true;
  for (const auto& c : checks) {
    if (!c.passed) allPassed = false;
  }

  if (jsonMode) {
    printJson(checks, allPassed);
  } else {
    for (const auto& c : checks) {
      std::cout << (c.passed ? "[PASS] " : "[FAIL] ") << c.name << ": " << c.detail << "\n";
      if (!c.passed && !c.fix.empty()) std::cout << "       fix: " << c.fix << "\n";
    }
  }
  return allPassed ? 0 : 1;
}
