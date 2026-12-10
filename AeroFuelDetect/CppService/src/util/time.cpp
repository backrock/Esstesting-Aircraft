// util/time.cpp — 唯一的 NowMs 实现，见 util/time.h 的说明。
#include "util/time.h"

#include <chrono>

namespace util {

long long NowMs() {
    return static_cast<long long>(
        std::chrono::duration_cast<std::chrono::milliseconds>(
            std::chrono::system_clock::now().time_since_epoch()).count());
}

} // namespace util
