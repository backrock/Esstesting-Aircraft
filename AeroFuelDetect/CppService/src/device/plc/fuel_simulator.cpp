// =============================================================================
// 仿真端实现（审计 #21 拆出）
//   原代码在 fuel_device.cpp 的 SimulatePoll / SimulateApplyLimitWrite 两个函数里，
//   这里原样搬过来，只把 simLimit_ / simLimitTarget_ / simLimitChangeMs_ 改成
//   limit_ / target_ / changeMs_，逻辑与数值一字未动。
// =============================================================================
#include "fuel_simulator.h"
#include "fuel_device.h"

#include <cmath>
#include <cstdio>
#include <sstream>

#include "util/logger.h"
#include "util/time.h"

namespace plc {

using util::Logger;

void FuelSimulator::OnLimitWrite(unsigned int addr, omron::AddrEncoding enc)
{
    // 模拟模式不伪造到位回执：定位写之后 DM0024 仍停在“未定位”（7），
    // 流程会卡在“等设备到位”，正好用来验证界面上的“标记已到位”人工放行。
    // 只有回原点（0x001F）才把到位状态清零。
    if (addr != 0x001F) {
        Logger::SerialLog().Info("SIM 定位写 D" + omron::FormatAddress(addr, enc) +
                                " -> 模拟不置到位，DM0024 保持 " + std::to_string(limit_));
        return;
    }
    target_ = 7;
    changeMs_ = util::NowMs() + 1500;   // 模拟 PLC 执行机构的动作时间
    Logger::SerialLog().Info("SIM 定位写 D" + omron::FormatAddress(addr, enc) +
                           " -> 1.5s 后 DM0024 置 7（回原点，到位状态清零）");
}

void FuelSimulator::Build(DeviceSnapshot& out)
{
    const double t = static_cast<double>(out.ts) / 1000.0;
    // 定位写指令的到位回执：到点后把状态字换成目标值，模拟 PLC 的到位点亮。
    if (limit_ != target_ && out.ts >= changeMs_) {
        limit_ = target_;
        Logger::SerialLog().Info("SIM DM0024 -> " + std::to_string(limit_) + "（到位回执生效）");
    }
    out.valid = true;
    out.t1 = 25.0 + 2.2 * std::sin(t / 7.0);
    out.t2 = 24.3 + 1.6 * std::sin(t / 9.0 + 0.7);
    out.channels["t1"] = out.t1;
    out.channels["t2"] = out.t2;
    out.channels["pressure"] = 0.45 + 0.18 * std::sin(t / 5.0);
    out.channels["flow"] = 72.0 + 9.0 * std::sin(t / 11.0 + 1.2);
    out.rawChannels["t1"] = static_cast<int>(out.t1 * 10);
    out.rawChannels["t2"] = static_cast<int>(out.t2 * 10);

    // Synthesize a plausible PLC register image so the whole UI pipeline can
    // be exercised before the hardware and DM layout are confirmed.
    // Layout copied from Form1D.cs: words 0..9 = T1..T10 in 0.1 degC,
    // word 24 = limit bits, word 26 = output states.
    out.plcOk = true;
    out.plcEndCode = "0000";
    out.plcMessage = "simulated";
    out.plcWords[W_T1] = static_cast<unsigned int>(std::lround(out.t1 * 10.0));
    out.plcWords[W_T2] = static_cast<unsigned int>(std::lround(out.t2 * 10.0));
    for (int i = W_T3; i <= W_T10; ++i)
        out.plcWords[i] = static_cast<unsigned int>(std::lround((24.0 + 1.5 * std::sin(t / 8.0 + i)) * 10.0));
    out.plcWords[W_WATER_IN] = 2221;    // 22.21 ℃，与现场实测同量级
    out.plcWords[W_WATER_OUT] = 2212;   // 22.12 ℃
    out.plcWords[W_LIQUID] = 2222;      // 22.22 ℃，与现场实测 DM16=2222 同值
    // 通道工程值必须跟着 plcWords 一起给全：UI 只读 channels，仿真若只填 t1/t2，
    // 校准页的 T3~T9、进水/出水、液温在界面上就全是 0，看着像“没数据”。
    for (int i = 0; i <= 9; ++i) {
        const std::string key = "t" + std::to_string(i + 1);
        out.channels[key] = static_cast<double>(out.plcWords[W_T1 + i]) * 0.1;
    }
    out.channels["t_water_in"] = static_cast<double>(out.plcWords[W_WATER_IN]) * 0.01;
    out.channels["t_water_out"] = static_cast<double>(out.plcWords[W_WATER_OUT]) * 0.01;
    out.channels["t_liquid"] = static_cast<double>(out.plcWords[W_LIQUID]) * 0.01;
    // 仿真也给 AR 区位置：高度 3450（345）、距离 7370（737）、旋转 4348（+90°），
    // 让定位页三格实时值在没有 PLC 时也能出数。
    out.arRot = 4348;
    out.arHeight = 3450;
    out.arDist = 7370;
    out.arOk = true;
    out.plcWords[W_LIMIT_STATUS] = limit_;     // 7 = 未定位；2010/2100/1000 按旧工程取位各亮一灯
    out.plcWords[W_OUT_STATUS] = 2211;    // 十进制加权：个位1=风机通，十位1=点火通，百位2=循环油门断，千位2=zdxfczz 断
    out.statusOutRaw = out.plcWords[W_OUT_STATUS];
    out.statusLimitRaw = out.plcWords[W_LIMIT_STATUS];
    out.out1 = out.out2 = true;
    out.out3 = false;
    // 仿真不发帧：这里只给物理数值（上面的 plcWords / 通道值），
    // 不再反向拼一条假应答。plcTx / plcRx 留空，UI 侧显示“仿真模式（未发帧）”。
    std::ostringstream regs;
    for (size_t i = 0; i < W_COUNT && i < 8; ++i) {
        char buf[32];
        std::snprintf(buf, sizeof(buf), "D%04X=%04X", static_cast<unsigned>(0x10 + i), out.plcWords[i]);
        if (i) regs << ' ';
        regs << buf;
    }
    out.plcRegText = regs.str();
}

} // namespace plc
