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

namespace {

// 仿真燃烧曲线：测点序号 idx 在 nowMs 时刻的温度（℃）。
//   起点 burnStartMs = 0 → 还没下发温度段定位，就是环境温度；
//   0~0.5 s 近常温（火焰刚建立）；0.5~5.5 s 按实测形状上冲（开方曲线：前段快、后段收）；
//   5.5 s 后落在 1040~1148 ℃ 平台并带火焰抖动。
// 速率取自现场实测（数据\10.13燃烧器测试报告.xlsx 原始数据页，342 s 点火）：
//   点火后 1 s 312 ℃、2 s 441、3 s 632、4 s 807、5 s 978，第 6 秒起 1000~1150 ℃。
// 平台按测点错开 18 ℃，抖动峰值约 ±36 ℃，稳定段始终留在 900~1200 ℃ 的合格窗口内
// （界面上那两条红线就是这个窗口，曲线跑出红线即不合格）。
double BurnTemp(long long nowMs, long long burnStartMs, int idx)
{
    const double ambient = 25.0 + 1.0 * std::sin(static_cast<double>(nowMs) / 8000.0 + idx);
    if (burnStartMs <= 0) return ambient;                       // 没烧：常温
    const double sec = static_cast<double>(nowMs - burnStartMs) / 1000.0;
    if (sec <= 0) return ambient;

    const double plateau = 1040.0 + 18.0 * idx;                 // 1040 ~ 1148 ℃
    double ramp;
    if (sec < 0.5) {
        ramp = 0.0;
    } else if (sec < 5.5) {
        const double k = (sec - 0.5) / 5.0;                     // 5 秒上冲，5.5 s 到平台
        ramp = std::sqrt(k);
    } else {
        ramp = 1.0;
    }
    double v = ambient + (plateau - ambient) * ramp;
    v += (4.0 + 22.0 * ramp) * std::sin(sec / 2.6 + idx * 1.1); // 火焰抖动（现场口径 ±20~40 ℃，周期几秒）
    v += 14.0 * ramp * std::sin(sec / 23.0 + idx * 0.4);        // 炉温慢漂
    return v;
}

} // namespace

void FuelSimulator::OnLimitWrite(unsigned int addr, const std::vector<unsigned int>& words,
                                 omron::AddrEncoding enc)
{
    // 输出写（供气 0014 / 点火 0015 / 喷油 0016）：仿真要把通断记住，下一帧回读字
    // DM001A 就跟着变。界面的三个单按钮“文字=回读状态”，不留这一步按钮就是死的。
    if (addr == 0x0014 || addr == 0x0015 || addr == 0x0016) {
        const bool on = !words.empty() && words[0] != 0;
        if (addr == 0x0014) outGas_ = on;
        else if (addr == 0x0015) outIgn_ = on;
        else outOil_ = on;
        Logger::SerialLog().Info(std::string("SIM 输出回读 DM001A：") +
                                (addr == 0x0014 ? "供气 " : (addr == 0x0015 ? "点火 " : "喷油 ")) +
                                (on ? "开" : "关"));
        return;   // 输出写没有到位回执
    }

    // 温度段定位（D0096）：真实试验里这一步之后就是点火升温。仿真也在这里重新计时，
    // 每次跑到温度段都能看到一条完整的“25 ℃ 爬升到 1000 多度”的曲线。
    if (addr == 0x0096) {
        burnStartMs_ = util::NowMs();
        Logger::SerialLog().Info("SIM 温度段定位 0096 -> 七路热电偶升温曲线重新开始");
    }

    // 模拟模式不伪造到位回执：定位写之后 DM0018 仍停在“未定位”（7），
    // 流程会卡在“等设备到位”，正好用来验证界面上的“标记已到位”人工放行。
    // 只有回原点（0x001F）才把到位状态清零。
    if (addr != 0x001F) {
        Logger::SerialLog().Info("SIM 定位写 D" + omron::FormatAddress(addr, enc) +
                                " -> 模拟不置到位，DM0018 保持 " + std::to_string(limit_));
        return;
    }
    target_ = 7;
    changeMs_ = util::NowMs() + 1500;   // 模拟 PLC 执行机构的动作时间
    Logger::SerialLog().Info("SIM 定位写 D" + omron::FormatAddress(addr, enc) +
                           " -> 1.5s 后 DM0018 置 7（回原点，到位状态清零）");
}

void FuelSimulator::Build(DeviceSnapshot& out)
{
    const double t = static_cast<double>(out.ts) / 1000.0;
    // 定位写指令的到位回执：到点后把状态字换成目标值，模拟 PLC 的到位点亮。
    if (limit_ != target_ && out.ts >= changeMs_) {
        limit_ = target_;
        Logger::SerialLog().Info("SIM DM0018 -> " + std::to_string(limit_) + "（到位回执生效）");
    }
    out.valid = true;
    // 七路热电偶：温度段定位（0096）之后按真实燃烧曲线走，没烧就是常温。
    double tc[7];
    for (int i = 0; i < 7; ++i) tc[i] = BurnTemp(out.ts, burnStartMs_, i);
    out.t1 = tc[0];
    out.t2 = tc[1];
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
    out.plcWords[W_T1] = static_cast<unsigned int>(std::lround(tc[0] * 10.0));
    out.plcWords[W_T2] = static_cast<unsigned int>(std::lround(tc[1] * 10.0));
    for (int i = W_T3; i <= W_T7; ++i)
        out.plcWords[i] = static_cast<unsigned int>(std::lround(tc[i - W_T1] * 10.0));
    // T8 / T9 在本工程里就是进水 / 出水温度（热流速率按 T9-T8 算），不能跟着炉温升，
    // 仍是现场实测量级的 22~24 ℃；T10 同理保持常温。
    for (int i = W_T8; i <= W_T10; ++i)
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
    // DM001A 输出回读字：十进制加权，个位供气、十位点火、百位喷油、千位 zdxfczz，
    // 1 = 通 / 2 = 断。跟真实 PLC 一样由 0014/0015/0016 的写决定（见 OnLimitWrite）。
    const unsigned int outRaw = 2000u
        + (outOil_ ? 1u : 2u) * 100u
        + (outIgn_ ? 1u : 2u) * 10u
        + (outGas_ ? 1u : 2u);
    out.plcWords[W_OUT_STATUS] = outRaw;
    out.statusOutRaw = outRaw;
    out.plcWords[W_LIMIT_STATUS] = limit_;
    out.statusLimitRaw = limit_;     // 7 = 未定位；2010/2100/1000 按旧工程取位各亮一灯
    out.out1 = outGas_;
    out.out2 = outIgn_;
    out.out3 = outOil_;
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
