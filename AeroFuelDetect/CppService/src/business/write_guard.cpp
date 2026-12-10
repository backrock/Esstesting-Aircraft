#include "write_guard.h"
#include <cstdio>

namespace business {
namespace {

struct AllowedWrite {
    unsigned int addr;
    unsigned int count;
};

// 动作表实际会写的全部地址。新增动作必须同时改这里，否则点击会被拒绝。
// 2026-12-10: SUB_A~D(0022/0023/0024/0025) 与 SEND_POSITION_4(002D) 已删除——
//   旧 Form8 页面不存在了，且这 5 个地址在 PLC 梯形图里零接收（空写）。
const AllowedWrite kAllowedWrites[] = {
    {0x0014, 1},  // OUT1_ON/OFF   D20  气源
    {0x0015, 1},  // OUT2_ON/OFF   D21  点火
    {0x0016, 1},  // OUT3_ON/OFF   D22  磨油门
    {0x001E, 1},  // TEST_END      D30
    {0x001F, 1},  // STOP_TEST     D31  回原点
    {0x006E, 8},  // SEND_POSITION   D110..D117
    {0x0096, 1},  // MODE_TEMP_CAL  D150
    {0x0097, 1},  // MODE_HEAT_CAL  D151
    {0x0098, 1},  // MODE_SAMPLE_TEST D152
};

} // namespace

bool IsAllowedWrite(unsigned int addr, unsigned int count) {
    if (count == 0) return false;
    for (const AllowedWrite& w : kAllowedWrites) {
        if (w.addr == addr && w.count == count) return true;
    }
    return false;
}

std::string WriteRejectReason(unsigned int addr, unsigned int count) {
    char buf[64];
    std::snprintf(buf, sizeof(buf), "D%04X", addr & 0xFFFFu);
    const size_t total = sizeof(kAllowedWrites) / sizeof(kAllowedWrites[0]);
    return "拒绝写入：" + std::string(buf) + " 写 " + std::to_string(count) +
           " 个字不在允许清单内（只允许动作表登记的 " + std::to_string(total) + " 个地址），指令未下发";
}

} // namespace business
