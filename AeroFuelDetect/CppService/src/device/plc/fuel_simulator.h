#pragma once
// ============================================================================
// 仿真端：没有 PLC/串口时，按同一套数据结构造一份"看起来像真的"快照
// ----------------------------------------------------------------------------
// 从 fuel_device.cpp 拆出来（审计 #21）：真机 IO、动作表、校验留在 FuelDevice，
// 仿真在这里。FuelDevice 只在 Poll / 写定位指令两处调用本类，不再自己拼假数据。
// 输出结构与真机完全一致（plcWords / channels / 状态字 / AR 位置），
// 上层（CoreBridge / UI）分不出这是仿真，所以交付配置必须显式 simulate=false。
// ============================================================================
#include "hostlink.h"   // omron::AddrEncoding
#include <vector>

namespace plc {

struct DeviceSnapshot;   // fuel_device.h

class FuelSimulator
{
public:
    // 定位/回原点写指令（D0096/D0097/D0098/001F）之后模拟 PLC 的到位回执：
    // 非 001F 不置位（保持"未定位"，正好用来验证人工放行）；001F 在 1.5 s 后把
    // DM0018 状态字清零。enc 只用于日志里把地址写成 D00xx。
    // 另外 D0014/D0015/D0016（供气/点火/喷油）的写照抄进回读字 DM001A，
    // 否则界面上"按钮文字 = 回读状态"的三个单按钮永远停在初始值，点了没反应。
    void OnLimitWrite(unsigned int addr, const std::vector<unsigned int>& words,
                      omron::AddrEncoding enc);

    // 填满一份快照（调用方需先置 out.ts）。不碰串口、不发帧。
    void Build(DeviceSnapshot& out);

private:
    unsigned int limit_ = 7;        // 当前 DM0018 值（十进制，旧工程按 4 位串取位）
    unsigned int target_ = 7;       // 目标值
    long long changeMs_ = 0;        // 目标值的生效时刻
    // 七路热电偶的燃烧曲线起点：收到温度段定位写（D0096）时重置为当前时刻。
    // 0 = 还没开始烧，各路停在环境温度（25 ℃ 左右）。
    long long burnStartMs_ = 0;
    // 输出回读状态（DM001A 的个位/十位/百位）：跟着 0014/0015/0016 的写走。
    bool outGas_ = false, outIgn_ = false, outOil_ = false;
};

} // namespace plc
