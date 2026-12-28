// plc_types.cpp
// 只放 plc_types.h 里声明的纯函数：无状态、不碰串口、不知道设备存在。
// 现在的唯一成员是 DigitIsOne（十进制取位）。以后凡是"上层（Router/DetectFlow）
// 也要用、又跟设备实现无关"的小工具，都放这里，别散回 fuel_device.cpp。
#include "plc_types.h"

namespace plc {

// 十进制取位：raw 的第 place 位（1 = 个位、2 = 十位、3 = 百位、4 = 千位）是否等于 1。
// 超出 1..4 一律 false，不做截断 —— DM0018 只有 4 路，第 5 位没有意义。
bool DigitIsOne(unsigned int raw, int place) {
    if (place < 1 || place > 4) return false;
    unsigned int divisor = 1u;
    for (int i = 1; i < place; ++i) divisor *= 10u;
    return (raw / divisor) % 10u == 1u;
}

} // namespace plc
