#if !defined(_WIN32)

#include "process_launch.h"

#include <cerrno>
#include <cstring>
#include <fcntl.h>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <string>
#include <sys/wait.h>
#include <unistd.h>
#include <vector>

namespace atlantis::tools::shader_compiler {

namespace {

using LaunchResult = atlantis::Result<ProcessOutput, ProcessLaunchError>;

class FdGuard {
 public:
  FdGuard() = default;
  explicit FdGuard(int fd) noexcept : fd_(fd) {}
  ~FdGuard() { reset(); }
  FdGuard(const FdGuard&) = delete;
  FdGuard& operator=(const FdGuard&) = delete;
  [[nodiscard]] int get() const noexcept { return fd_; }
  [[nodiscard]] bool valid() const noexcept { return fd_ >= 0; }
  void reset() noexcept {
    if (fd_ >= 0) {
      ::close(fd_);
      fd_ = -1;
    }
  }

 private:
  int fd_ = -1;
};

class TempFileGuard {
 public:
  explicit TempFileGuard(std::filesystem::path path) : path_(std::move(path)) {}
  ~TempFileGuard() {
    std::error_code ec;
    std::filesystem::remove(path_, ec);
  }
  TempFileGuard(const TempFileGuard&) = delete;
  TempFileGuard& operator=(const TempFileGuard&) = delete;

 private:
  std::filesystem::path path_;
};

}  // namespace

LaunchResult launchProcess(const std::filesystem::path& executablePath, const std::vector<std::string>& arguments) {
  std::error_code ec;
  if (executablePath.empty() || !std::filesystem::exists(executablePath, ec)) {
    return LaunchResult::Err(ProcessLaunchError::ExecutableNotFound);
  }

  std::filesystem::path tempDir = std::filesystem::temp_directory_path(ec);
  if (ec || tempDir.empty()) tempDir = "/tmp";
  std::string tmpl = (tempDir / "atlantis_sc_diag_XXXXXX").string();
  std::vector<char> tmplBuf(tmpl.begin(), tmpl.end());
  tmplBuf.push_back('\0');
  const int diagFdRaw = ::mkstemp(tmplBuf.data());
  if (diagFdRaw < 0) return LaunchResult::Err(ProcessLaunchError::DiagnosticFileCreationFailed);
  const std::filesystem::path diagPath(tmplBuf.data());
  TempFileGuard tempGuard(diagPath);
  FdGuard diagFd(diagFdRaw);

  FdGuard devNull(::open("/dev/null", O_RDONLY));
  if (!devNull.valid()) return LaunchResult::Err(ProcessLaunchError::DiagnosticFileCreationFailed);

  std::vector<std::string> ownedArgs;
  if (arguments.empty()) {
    ownedArgs.push_back(executablePath.string());
  } else {
    ownedArgs = arguments;
  }
  std::vector<char*> argv;
  argv.reserve(ownedArgs.size() + 1u);
  for (std::string& arg : ownedArgs) argv.push_back(arg.data());
  argv.push_back(nullptr);

  const std::string exeStr = executablePath.string();
  const pid_t pid = ::fork();
  if (pid < 0) return LaunchResult::Err(ProcessLaunchError::LaunchFailed);
  if (pid == 0) {
    (void)::dup2(devNull.get(), STDIN_FILENO);
    (void)::dup2(diagFd.get(), STDOUT_FILENO);
    (void)::dup2(diagFd.get(), STDERR_FILENO);
    devNull.reset();
    diagFd.reset();
    ::execv(exeStr.c_str(), argv.data());
    ::_exit(127);
  }

  devNull.reset();
  diagFd.reset();

  int status = 0;
  pid_t waited = -1;
  do {
    waited = ::waitpid(pid, &status, 0);
  } while (waited < 0 && errno == EINTR);
  if (waited < 0) return LaunchResult::Err(ProcessLaunchError::WaitFailed);

  std::int32_t exitCode = 1;
  if (WIFEXITED(status)) {
    exitCode = static_cast<std::int32_t>(WEXITSTATUS(status));
  } else if (WIFSIGNALED(status)) {
    exitCode = 128 + static_cast<std::int32_t>(WTERMSIG(status));
  } else {
    return LaunchResult::Err(ProcessLaunchError::ExitCodeQueryFailed);
  }

  std::ifstream in(diagPath, std::ios::binary);
  if (!in.is_open()) return LaunchResult::Err(ProcessLaunchError::DiagnosticFileReadFailed);
  std::string diagnostics((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
  if (in.bad()) return LaunchResult::Err(ProcessLaunchError::DiagnosticFileReadFailed);

  return LaunchResult::Ok(ProcessOutput{std::move(diagnostics), exitCode});
}

}  // namespace atlantis::tools::shader_compiler

#endif
