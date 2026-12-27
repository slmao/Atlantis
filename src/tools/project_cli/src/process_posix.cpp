#if !defined(_WIN32)

#include "process_util.h"

#include <cerrno>
#include <cstdlib>
#include <cstring>
#include <fcntl.h>
#include <string>
#include <sys/wait.h>
#include <unistd.h>
#include <vector>

namespace atlantis::tools::project_cli::detail {

ProcessResult runChildProcess(const std::filesystem::path& executable, const std::vector<std::string>& args,
                              const std::filesystem::path& workingDir,
                              const std::vector<std::pair<std::string, std::string>>& envOverrides,
                              bool captureOutput) {
  ProcessResult res;

  int outPipe[2]{-1, -1};
  if (captureOutput) {
    if (::pipe(outPipe) != 0) {
      res.launchError = "pipe() failed";
      return res;
    }
  }

  // Self-pipe with O_CLOEXEC reports execvp errno cleanly back to the parent.
  int execErrPipe[2]{-1, -1};
  if (::pipe(execErrPipe) != 0) {
    if (outPipe[0] >= 0) ::close(outPipe[0]);
    if (outPipe[1] >= 0) ::close(outPipe[1]);
    res.launchError = "pipe() failed";
    return res;
  }
  (void)::fcntl(execErrPipe[1], F_SETFD, FD_CLOEXEC);

  std::vector<std::string> ownedArgs;
  ownedArgs.reserve(args.size() + 1u);
  ownedArgs.push_back(executable.string());
  for (const std::string& arg : args) ownedArgs.push_back(arg);
  std::vector<char*> argv;
  argv.reserve(ownedArgs.size() + 1u);
  for (std::string& a : ownedArgs) argv.push_back(a.data());
  argv.push_back(nullptr);

  const std::string cwdStr = workingDir.empty() ? std::string{} : workingDir.string();
  const pid_t pid = ::fork();
  if (pid < 0) {
    const int err = errno;
    if (outPipe[0] >= 0) ::close(outPipe[0]);
    if (outPipe[1] >= 0) ::close(outPipe[1]);
    ::close(execErrPipe[0]);
    ::close(execErrPipe[1]);
    res.launchError = "fork() failed (errno " + std::to_string(err) + ") for " + executable.generic_string();
    return res;
  }

  if (pid == 0) {
    ::close(execErrPipe[0]);
    if (captureOutput) {
      ::close(outPipe[0]);
      (void)::dup2(outPipe[1], STDOUT_FILENO);
      (void)::dup2(outPipe[1], STDERR_FILENO);
      ::close(outPipe[1]);
    }
    if (!cwdStr.empty() && ::chdir(cwdStr.c_str()) != 0) {
      const int err = errno;
      if (::write(execErrPipe[1], &err, sizeof(err)) < 0) {}
      ::_exit(127);
    }
    for (const auto& [k, v] : envOverrides) {
      (void)::setenv(k.c_str(), v.c_str(), 1);
    }
    ::execvp(ownedArgs[0].c_str(), argv.data());
    const int err = errno;
    if (::write(execErrPipe[1], &err, sizeof(err)) < 0) {}
    ::_exit(127);
  }

  ::close(execErrPipe[1]);
  if (captureOutput) ::close(outPipe[1]);

  int childExecErr = 0;
  const ssize_t errRead = ::read(execErrPipe[0], &childExecErr, sizeof(childExecErr));
  ::close(execErrPipe[0]);
  if (errRead == static_cast<ssize_t>(sizeof(childExecErr))) {
    if (captureOutput) ::close(outPipe[0]);
    int status = 0;
    while (::waitpid(pid, &status, 0) < 0 && errno == EINTR) {}
    res.launchError =
        "execvp() failed (errno " + std::to_string(childExecErr) + ") for " + executable.generic_string();
    return res;
  }

  res.started = true;
  if (captureOutput && outPipe[0] >= 0) {
    char buf[4096];
    for (;;) {
      const ssize_t got = ::read(outPipe[0], buf, sizeof(buf));
      if (got > 0) {
        res.output.append(buf, static_cast<std::size_t>(got));
      } else if (got == 0) {
        break;
      } else if (errno != EINTR) {
        break;
      }
    }
    ::close(outPipe[0]);
  }

  int status = 0;
  while (::waitpid(pid, &status, 0) < 0 && errno == EINTR) {}
  if (WIFEXITED(status)) {
    res.exitCode = WEXITSTATUS(status);
  } else if (WIFSIGNALED(status)) {
    res.exitCode = 128 + WTERMSIG(status);
  } else {
    res.exitCode = 1;
  }
  return res;
}

std::optional<std::filesystem::path> currentExecutablePath() {
  std::string buf(4096, '\0');
  const ssize_t len = ::readlink("/proc/self/exe", buf.data(), buf.size() - 1);
  if (len <= 0) return std::nullopt;
  buf.resize(static_cast<std::size_t>(len));
  return std::filesystem::path(buf);
}

std::optional<std::string> getEnvVar(const char* name) {
  const char* raw = std::getenv(name);
  if (raw == nullptr || raw[0] == '\0') return std::nullopt;
  return std::string(raw);
}

}  // namespace atlantis::tools::project_cli::detail

#endif
