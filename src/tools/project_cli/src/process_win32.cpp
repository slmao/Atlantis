#include "process_util.h"

#ifdef _WIN32
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include <cstdlib>
#include <memory>

namespace atlantis::tools::project_cli::detail {

namespace {

[[nodiscard]] std::wstring utf8ToWide(std::string_view text) {
  if (text.empty()) return {};
  const int needed = MultiByteToWideChar(CP_UTF8, 0, text.data(), static_cast<int>(text.size()), nullptr, 0);
  if (needed <= 0) return {};
  std::wstring out(static_cast<std::size_t>(needed), L'\0');
  MultiByteToWideChar(CP_UTF8, 0, text.data(), static_cast<int>(text.size()), out.data(), needed);
  return out;
}

// Standard Windows CommandLineToArgvW quoting for safe argument forwarding without cmd.exe.
[[nodiscard]] std::wstring quoteWindowsArg(const std::wstring& arg) {
  if (!arg.empty() && arg.find_first_of(L" \t\n\v\"") == std::wstring::npos) return arg;
  std::wstring out = L"\"";
  for (auto it = arg.begin();; ++it) {
    std::size_t backslashes = 0;
    while (it != arg.end() && *it == L'\\') {
      ++it;
      ++backslashes;
    }
    if (it == arg.end()) {
      out.append(backslashes * 2, L'\\');
      break;
    }
    if (*it == L'"') {
      out.append(backslashes * 2 + 1, L'\\');
      out.push_back(L'"');
    } else {
      out.append(backslashes, L'\\');
      out.push_back(*it);
    }
  }
  out.push_back(L'"');
  return out;
}

// Temporarily sets process env overrides for CreateProcessW inheritance and restores prior values immediately.
struct ScopedEnvOverrides {
  struct Saved {
    std::wstring key;
    std::optional<std::wstring> prior;
  };
  std::vector<Saved> saved;

  explicit ScopedEnvOverrides(const std::vector<std::pair<std::string, std::string>>& overrides) {
    saved.reserve(overrides.size());
    for (const auto& [k, v] : overrides) {
      std::wstring wk = utf8ToWide(k);
      std::optional<std::wstring> prior;
      const DWORD needed = GetEnvironmentVariableW(wk.c_str(), nullptr, 0);
      if (needed > 0) {
        std::wstring buf(static_cast<std::size_t>(needed), L'\0');
        const DWORD len = GetEnvironmentVariableW(wk.c_str(), buf.data(), needed);
        if (len > 0) {
          buf.resize(len);
          prior = std::move(buf);
        }
      }
      saved.push_back({wk, std::move(prior)});
      SetEnvironmentVariableW(wk.c_str(), utf8ToWide(v).c_str());
    }
  }

  ~ScopedEnvOverrides() {
    for (auto it = saved.rbegin(); it != saved.rend(); ++it) {
      SetEnvironmentVariableW(it->key.c_str(), it->prior.has_value() ? it->prior->c_str() : nullptr);
    }
  }
};

}  // namespace

ProcessResult runChildProcess(const std::filesystem::path& executable, const std::vector<std::string>& args,
                              const std::filesystem::path& workingDir,
                              const std::vector<std::pair<std::string, std::string>>& envOverrides,
                              bool captureOutput) {
  ProcessResult res;
  std::wstring cmdLine = quoteWindowsArg(executable.wstring());
  for (const std::string& arg : args) {
    cmdLine.push_back(L' ');
    cmdLine += quoteWindowsArg(utf8ToWide(arg));
  }

  HANDLE readPipe = nullptr;
  HANDLE writePipe = nullptr;
  STARTUPINFOW si{};
  si.cb = sizeof(si);
  BOOL inheritHandles = FALSE;

  if (captureOutput) {
    SECURITY_ATTRIBUTES sa{};
    sa.nLength = sizeof(sa);
    sa.bInheritHandle = TRUE;
    if (!CreatePipe(&readPipe, &writePipe, &sa, 0)) {
      res.launchError = "CreatePipe failed";
      return res;
    }
    SetHandleInformation(readPipe, HANDLE_FLAG_INHERIT, 0);
    si.dwFlags = STARTF_USESTDHANDLES;
    si.hStdInput = GetStdHandle(STD_INPUT_HANDLE);
    si.hStdOutput = writePipe;
    si.hStdError = writePipe;
    inheritHandles = TRUE;
  }

  std::wstring cwdWide = workingDir.empty() ? std::wstring{} : workingDir.wstring();
  PROCESS_INFORMATION pi{};
  BOOL ok = FALSE;
  {
    const ScopedEnvOverrides scopedEnv(envOverrides);
    ok = CreateProcessW(nullptr, cmdLine.data(), nullptr, nullptr, inheritHandles, 0, nullptr,
                        cwdWide.empty() ? nullptr : cwdWide.c_str(), &si, &pi);
  }

  if (writePipe != nullptr) CloseHandle(writePipe);
  if (!ok) {
    const DWORD err = GetLastError();
    if (readPipe != nullptr) CloseHandle(readPipe);
    res.launchError = "CreateProcessW failed (error " + std::to_string(err) + ") for " + executable.generic_string();
    return res;
  }

  res.started = true;
  if (captureOutput && readPipe != nullptr) {
    char buf[4096];
    DWORD bytesRead = 0;
    while (ReadFile(readPipe, buf, sizeof(buf), &bytesRead, nullptr) && bytesRead > 0) {
      res.output.append(buf, bytesRead);
    }
    CloseHandle(readPipe);
  }

  WaitForSingleObject(pi.hProcess, INFINITE);
  DWORD code = 1;
  GetExitCodeProcess(pi.hProcess, &code);
  res.exitCode = static_cast<int>(code);
  CloseHandle(pi.hThread);
  CloseHandle(pi.hProcess);
  return res;
}

std::optional<std::filesystem::path> currentExecutablePath() {
  std::wstring buf(MAX_PATH, L'\0');
  for (;;) {
    const DWORD len = GetModuleFileNameW(nullptr, buf.data(), static_cast<DWORD>(buf.size()));
    if (len == 0) return std::nullopt;
    if (len < buf.size() - 1) {
      buf.resize(len);
      break;
    }
    buf.resize(buf.size() * 2);
  }
  return std::filesystem::path(buf);
}

std::optional<std::string> getEnvVar(const char* name) {
  char* raw = nullptr;
  std::size_t len = 0;
  if (_dupenv_s(&raw, &len, name) != 0 || raw == nullptr) return std::nullopt;
  std::unique_ptr<char, decltype(&std::free)> owned(raw, &std::free);
  if (owned.get()[0] == '\0') return std::nullopt;
  return std::string(owned.get());
}

}  // namespace atlantis::tools::project_cli::detail
#endif
