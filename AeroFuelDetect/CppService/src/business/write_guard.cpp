#include "write_guard.h"
#include <cstdio>

namespace business {
namespace {

struct AllowedWrite {
    unsigned int addr;
    unsigned int count;
};

// 动作表实际会写的全部地址。新增动作必须同时改这里，否则点击会被拒绝。
const AllowedWrite kAllowedWrites[] = {
    {0x0014, 1},  // OUT1_ON/OFF   D20
    {0x0015, 1},  // OUT2_ON/OFF   D21 点火
    {0x0016, 1},  // OUT3_ON/OFF   D22
    {0x001E, 1},  // TEST_END      D30
    {0x001F, 1},  // STOP_TEST     D31
    {0x0022, 1},  // SUB_A         D34
    {0x0023, 1},  // SUB_B         D35
    {0x0024, 1},  // SUB_C         D36
    {0x0025, 1},  // SUB_D         D37
    {0x002D, 4},  // SEND_POSITION_4 D45..D48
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
    return "拒绝写入：" + std::string(buf) + " 写 " + std::to_string(count) +
           " 个字不在允许清单内（只允许动作表登记的 24 个寄存器），指令未下发";
}

} // namespace business
