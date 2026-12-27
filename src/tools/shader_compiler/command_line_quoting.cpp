#if defined(_WIN32)
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#endif

#include "command_line_quoting.h"

namespace atlantis::tools::shader_compiler::detail {

std::wstring utf8ToWide(const std::string& utf8) {
  if (utf8.empty()) return {};
#if defined(_WIN32)
  const int wideLength = MultiByteToWideChar(CP_UTF8, 0, utf8.data(), static_cast<int>(utf8.size()), nullptr, 0);
  std::wstring wide(static_cast<std::size_t>(wideLength), L'\0');
  MultiByteToWideChar(CP_UTF8, 0, utf8.data(), static_cast<int>(utf8.size()), wide.data(), wideLength);
  return wide;
#else
  std::wstring wide;
  wide.reserve(utf8.size());
  for (std::size_t i = 0; i < utf8.size();) {
    const unsigned char c = static_cast<unsigned char>(utf8[i]);
    if (c < 0x80u) {
      wide.push_back(static_cast<wchar_t>(c));
      ++i;
    } else if ((c & 0xE0u) == 0xC0u && i + 1u < utf8.size()) {
      const char32_t cp = ((static_cast<char32_t>(c & 0x1Fu) << 6u) |
                           static_cast<char32_t>(static_cast<unsigned char>(utf8[i + 1u]) & 0x3Fu));
      wide.push_back(static_cast<wchar_t>(cp));
      i += 2u;
    } else if ((c & 0xF0u) == 0xE0u && i + 2u < utf8.size()) {
      const char32_t cp = ((static_cast<char32_t>(c & 0x0Fu) << 12u) |
                           (static_cast<char32_t>(static_cast<unsigned char>(utf8[i + 1u]) & 0x3Fu) << 6u) |
                           static_cast<char32_t>(static_cast<unsigned char>(utf8[i + 2u]) & 0x3Fu));
      wide.push_back(static_cast<wchar_t>(cp));
      i += 3u;
    } else if ((c & 0xF8u) == 0xF0u && i + 3u < utf8.size()) {
      const char32_t cp = ((static_cast<char32_t>(c & 0x07u) << 18u) |
                           (static_cast<char32_t>(static_cast<unsigned char>(utf8[i + 1u]) & 0x3Fu) << 12u) |
                           (static_cast<char32_t>(static_cast<unsigned char>(utf8[i + 2u]) & 0x3Fu) << 6u) |
                           static_cast<char32_t>(static_cast<unsigned char>(utf8[i + 3u]) & 0x3Fu));
      wide.push_back(static_cast<wchar_t>(cp));
      i += 4u;
    } else {
      wide.push_back(static_cast<wchar_t>(c));
      ++i;
    }
  }
  return wide;
#endif
}

std::wstring quoteArgument(const std::wstring& arg) {
  const bool needsQuoting = arg.empty() || arg.find_first_of(L" \t\"") != std::wstring::npos;
  if (!needsQuoting) return arg;

  std::wstring result = L"\"";
  std::size_t backslashRun = 0;
  for (const wchar_t c : arg) {
    if (c == L'\\') {
      ++backslashRun;
      continue;
    }
    if (c == L'"') {
      result.append(backslashRun * 2, L'\\');
      backslashRun = 0;
      result += L"\\\"";
      continue;
    }
    result.append(backslashRun, L'\\');
    backslashRun = 0;
    result.push_back(c);
  }
  result.append(backslashRun * 2, L'\\');
  result += L'"';
  return result;
}

std::wstring buildCommandLine(const std::vector<std::string>& arguments) {
  std::wstring commandLine;
  for (std::size_t i = 0; i < arguments.size(); ++i) {
    if (i != 0) commandLine += L' ';
    commandLine += quoteArgument(utf8ToWide(arguments[i]));
  }
  return commandLine;
}

}  // namespace atlantis::tools::shader_compiler::detail
