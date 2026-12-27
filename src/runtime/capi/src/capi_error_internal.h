#pragma once

#include <atlantis/runtime_capi/atlantis_runtime_capi.h>

#include <cstdint>
#include <string>

namespace atlantis::capi::detail {

void clearLastError() noexcept;
int32_t failWith(AtlantisResult code, std::string message);

}  // namespace atlantis::capi::detail
