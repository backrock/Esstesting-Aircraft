// =============================================================================
// 设备层实现：PLC（Host Link/FA 帧）+ DM 实时落盘
//
// 一次 Poll 做的事（顺序固定）：
//   1) 确保 COM2 打开（掉线自动重连，限速 1 次/秒）
//   2) 读 DM0000 起 50 字（一帧 227 字符应答）
//   3) 从这 50 字里拆：T1~T10、进/出水温、液温、状态字（到位/输出）
//   4) 扩展块（G 量程 / E/D/B 块）按节流周期补读，供 dm_live csv
//   5) 组装 DeviceSnapshot 返回
//
// COM1（RS485 模拟量/仪表）已独立到 device/analog_service.*，
// 本文件不再 include analog_bus、不再开关/轮询该串口。
//
// 仿真模式（cfg simulate=true）走 SimulatePoll，不碰任何串口，
// 但输出的结构与真实模式完全一致，界面无法区分。
// =============================================================================
#include "fuel_device.h"
#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <ctime>
#include <sstream>
#include "config/serial_section.h"
#include "util/fileio.h"
#include "util/logger.h"
#include "util/paths.h"
#include "util/time.h"

namespace plc {

using util::Logger;

// ---- DM 实时落盘（常驻进程启动后自动写，不需要手工跑探针）----
// 每秒一行 <bin>\Engine\logs\dm_live_YYYYMMDD.csv；按天换文件，单文件满 10 MB
// 再换下一分段（_p02/_p03…）。G 块（AI 量程字 D0258）每 60 秒刷新一次。
namespace {

const long long kDmLiveMaxBytes = 10LL * 1024 * 1024;

struct DmLiveState {
    FILE* fp = nullptr;
    std::string day;
    int part = 1;
    bool headerPending = false;
    long long lastWriteMs = 0;
    long long lastRangeMs = 0;
    long long lastExtMs = 0;
    std::vector<unsigned int> g;   // G 块 D0258~D0264（[0] = 模拟量量程字）
    std::vector<unsigned int> b;   // B 块 D003C~D004C（端口 1/2 脉冲参数）
    std::vector<unsigned int> d;   // D 块 D006E~D0075（8 个坐标字）
    // AR 区实时位置（只读）：A0275~A0278 + A0322~A0323，给定位页显示当前坐标用。
    std::vector<unsigned int> ar;  // [0..1] 旋转，[2..3] 高度，[4..5] 距离（低字在前）
};

DmLiveState g_dmLive;

// 32 位量按"低字在前、高字在后"拼接（PDF：D62/D63、D64/D65 等）。
unsigned LowHigh32(const std::vector<unsigned int>& w, size_t idx) {
    if (idx + 1 >= w.size()) return 0u;
    return (w[idx] & 0xFFFFu) | ((w[idx + 1] & 0xFFFFu) << 16);
}

// 16 位有符号坐标字 -> 真实脉冲（×10）。
long long SignedPulse(unsigned raw) {
    const int v = (raw & 0x8000u) ? static_cast<int>(raw | 0xFFFF0000u) : static_cast<int>(raw);
    return static_cast<long long>(v) * 10;
}

// 32 位有符号值（低字在前）-> 真实脉冲（×10），位置字可能是负坐标。
long long LowHigh32Pulse(const std::vector<unsigned int>& w, size_t idx) {
    const unsigned u = LowHigh32(w, idx);
    const long long v = (u & 0x80000000u) ? static_cast<long long>(u) - 4294967296LL
                                          : static_cast<long long>(u);
    return v * 10;
}

// 梯形速度曲线（频率即脉冲速率，Hz = 脉冲/s）下的整段运动过程。
struct MotionCalc {
    bool valid = false;
    bool triangle = false;      // 行程不够，未到达目标频率
    double accHzPerMs = 0, decHzPerMs = 0;
    unsigned targetHz = 0, startHz = 0;
    long long totalPulse = 0;
    double tAccMs = 0, tConstMs = 0, tDecMs = 0, tTotalMs = 0;
    long long nAcc = 0, nConst = 0, nDec = 0;
};

MotionCalc CalcMotion(double accPer4ms, double decPer4ms, unsigned targetHz,
                      unsigned startHz, long long totalPulse) {
    MotionCalc m;
    if (accPer4ms <= 0 || decPer4ms <= 0 || targetHz == 0 || totalPulse <= 0) return m;
    m.valid = true;
    m.accHzPerMs = accPer4ms / 4.0;
    m.decHzPerMs = decPer4ms / 4.0;
    m.targetHz = targetHz;
    m.startHz = (startHz > targetHz) ? targetHz : startHz;
    m.totalPulse = totalPulse;

    const double f = static_cast<double>(m.targetHz);
    const double f0 = static_cast<double>(m.startHz);
    const double a = m.accHzPerMs;
    const double d = m.decHzPerMs;

    double tAccS = (f - f0) / a / 1000.0;
    double tDecS = (f - f0) / d / 1000.0;
    double nAcc = (f + f0) / 2.0 * tAccS;
    double nDec = (f + f0) / 2.0 * tDecS;

    if (nAcc + nDec > static_cast<double>(totalPulse)) {
        // 行程不足以升到目标频率：对称三角，解峰值频率 fpk = sqrt(N*a + f0^2)
        m.triangle = true;
        const double fpk = std::sqrt(static_cast<double>(totalPulse) * a + f0 * f0);
        tAccS = (fpk - f0) / a / 1000.0;
        tDecS = (fpk - f0) / d / 1000.0;
        nAcc = static_cast<double>(totalPulse) / 2.0;
        nDec = static_cast<double>(totalPulse) - nAcc;
        m.tAccMs = tAccS * 1000.0;
        m.tDecMs = tDecS * 1000.0;
        m.tConstMs = 0;
        m.nAcc = static_cast<long long>(nAcc);
        m.nDec = static_cast<long long>(nDec);
        m.nConst = 0;
    } else {
        const double nConst = static_cast<double>(totalPulse) - nAcc - nDec;
        m.tAccMs = tAccS * 1000.0;
        m.tDecMs = tDecS * 1000.0;
        m.tConstMs = nConst / f * 1000.0;
        m.nAcc = static_cast<long long>(nAcc);
        m.nConst = static_cast<long long>(nConst);
        m.nDec = static_cast<long long>(nDec);
    }
    m.tTotalMs = m.tAccMs + m.tConstMs + m.tDecMs;
    return m;
}

std::string LocalDayText(long long ms) {
    const std::time_t t = static_cast<std::time_t>(ms / 1000);
    std::tm lt{};
    localtime_s(&lt, &t);
    char b[16];
    std::snprintf(b, sizeof(b), "%04d%02d%02d", lt.tm_year + 1900, lt.tm_mon + 1, lt.tm_mday);
    return std::string(b);
}

std::string LocalStampText(long long ms) {
    const std::time_t t = static_cast<std::time_t>(ms / 1000);
    std::tm lt{};
    localtime_s(&lt, &t);
    char b[32];
    std::snprintf(b, sizeof(b), "%04d-%02d-%02d %02d:%02d:%02d.%03d",
                  lt.tm_year + 1900, lt.tm_mon + 1, lt.tm_mday,
                  lt.tm_hour, lt.tm_min, lt.tm_sec,
                  static_cast<int>(ms % 1000));
    return std::string(b);
}

// 与 --dm-map 同一套规则：nibble 0=±10V / 1=0~10V / 2=4~20mA；raw>12000 无效。
std::string AiLiveText(unsigned raw, unsigned nib) {
    if (raw > 12000u) return "invalid";
    char b[48];
    if (nib == 0u) std::snprintf(b, sizeof(b), "%.2fV(+-10V)", (static_cast<double>(raw) - 6000.0) / 600.0);
    else if (nib == 1u) std::snprintf(b, sizeof(b), "%.2fV(0-10V)", static_cast<double>(raw) / 1200.0);
    else if (nib == 2u) std::snprintf(b, sizeof(b), "%.2fmA(4-20)", 4.0 + static_cast<double>(raw) / 750.0);
    else return "range_unknown";
    return std::string(b);
}

// 打开当日文件（追加模式，续跑不覆盖）；文件为空时才写 BOM 与表头。
bool OpenDmLiveFile(const std::string& day) {
    if (g_dmLive.fp) {
        std::fclose(g_dmLive.fp);
        g_dmLive.fp = nullptr;
    }
    char name[80];
    if (g_dmLive.part <= 1)
        std::snprintf(name, sizeof(name), "dm_live_%s.csv", day.c_str());
    else
        std::snprintf(name, sizeof(name), "dm_live_%s_p%02d.csv", day.c_str(), g_dmLive.part);
    util::EnsureDirUtf8(util::EngineLogDir());
    g_dmLive.fp = util::FopenUtf8(util::JoinPath(util::EngineLogDir(), name), "ab");
    if (!g_dmLive.fp) return false;
    g_dmLive.headerPending = (std::ftell(g_dmLive.fp) == 0);
    return true;
}

void WriteDmLiveRow(const DeviceSnapshot& out) {
    if (!out.plcOk) return;
    if (g_dmLive.lastWriteMs && out.ts - g_dmLive.lastWriteMs < 1000) return;
    g_dmLive.lastWriteMs = out.ts;

    const std::string day = LocalDayText(out.ts);
    if (g_dmLive.fp == nullptr || g_dmLive.day != day) {
        g_dmLive.day = day;
        g_dmLive.part = 1;
        if (!OpenDmLiveFile(day)) return;
    }
    // 单文件满 10 MB 就换分段，避免一个文件无限长大。
    if (std::ftell(g_dmLive.fp) >= kDmLiveMaxBytes) {
        g_dmLive.part++;
        if (!OpenDmLiveFile(day)) return;
    }
    if (g_dmLive.headerPending) {
        g_dmLive.headerPending = false;
        std::fputs("\xEF\xBB\xBF", g_dmLive.fp);
        std::fprintf(g_dmLive.fp,
            "time,ts,T1,T2,T3,T4,T5,T6,T7,T8,T9,T10,T11,T12,"
            "D000C,D000E,D0010,"
            "ai200_raw,ai201_raw,ai202_raw,ai203_raw,"
            "ai200,ai201,ai202,ai203,range_word,"
            "exec_flag,step_temp,step_heat,step_sample,"
            "coord1,coord2,coord3,coord4,coord5,coord6,coord7,coord8,"
            "p1_acc,p1_dec,p1_hz,p1_start,p1_pos,p1_t_acc,p1_t_const,p1_t_dec,p1_t_total,"
            "p2_acc,p2_dec,p2_hz,p2_start,p2_pos,p2_t_acc,p2_t_const,p2_t_dec,p2_t_total\r\n");
    }

    const unsigned int* w = out.plcWords;
    std::fprintf(g_dmLive.fp, "%s,%lld", LocalStampText(out.ts).c_str(), out.ts);

    for (unsigned i = 0; i < 12; ++i) {
        const unsigned raw = w[i];
        if (raw == 0x7FFFu) std::fprintf(g_dmLive.fp, ",open");
        else if (raw == 0x8000u) std::fprintf(g_dmLive.fp, ",invalid");
        else std::fprintf(g_dmLive.fp, ",%.1f", static_cast<double>(raw) / 10.0);
    }

    // 进水 / 出水 / 液温：D000C / D000E / D0010，旧工程按 x0.01 ℃ 取（现场 08AD -> 22.21 ℃）。
    {
        const unsigned kExtra[3] = {12u, 14u, 16u};
        for (unsigned i = 0; i < 3; ++i) {
            const unsigned raw = w[kExtra[i]];
            if (raw == 0x7FFFu) std::fprintf(g_dmLive.fp, ",open");
            else if (raw == 0x8000u) std::fprintf(g_dmLive.fp, ",invalid");
            else std::fprintf(g_dmLive.fp, ",%.2f", static_cast<double>(raw) / 100.0);
        }
    }

    const unsigned rangeWord = g_dmLive.g.empty() ? 0u : g_dmLive.g[0];
    const unsigned kAi[4] = {13u, 15u, 17u, 19u};
    for (unsigned i = 0; i < 4; ++i) std::fprintf(g_dmLive.fp, ",%u", w[kAi[i]]);
    for (unsigned i = 0; i < 4; ++i) {
        const unsigned nib = (rangeWord >> (4u * i)) & 0xFu;
        std::fprintf(g_dmLive.fp, ",%s", AiLiveText(w[kAi[i]], nib).c_str());
    }
    std::fprintf(g_dmLive.fp, ",%u", rangeWord);

    std::fprintf(g_dmLive.fp, ",%u,%u,%u,%u", w[31], w[32], w[33], w[34]);

    // 8 个坐标字（D110~D117）：有符号 ×10 = 真实脉冲。
    if (g_dmLive.d.size() >= 8) {
        for (unsigned i = 0; i < 8; ++i)
            std::fprintf(g_dmLive.fp, ",%lld", SignedPulse(g_dmLive.d[i]));
    } else {
        std::fprintf(g_dmLive.fp, ",na,na,na,na,na,na,na,na");
    }

    // 两个端口的运动过程：加速段 / 匀速段 / 减速段的时间与脉冲。
    if (g_dmLive.b.size() >= 17) {
        const std::vector<unsigned int>& b = g_dmLive.b;
        const MotionCalc m1 = CalcMotion(static_cast<double>(b[0] & 0xFFFFu),
                                         static_cast<double>(b[1] & 0xFFFFu),
                                         LowHigh32(b, 2), LowHigh32(b, 6), LowHigh32Pulse(b, 4));
        const MotionCalc m2 = CalcMotion(static_cast<double>(b[10] & 0xFFFFu),
                                         static_cast<double>(b[11] & 0xFFFFu),
                                         LowHigh32(b, 12), LowHigh32(b, 16), LowHigh32Pulse(b, 14));
        const MotionCalc* const ms[2] = {&m1, &m2};
        for (int k = 0; k < 2; ++k) {
            const MotionCalc* m = ms[k];
            if (!m->valid) {
                std::fprintf(g_dmLive.fp, ",na,na,na,na,na,na,na,na,na");
                continue;
            }
            std::fprintf(g_dmLive.fp, ",%.0f,%.0f", m->accHzPerMs, m->decHzPerMs);
            std::fprintf(g_dmLive.fp, ",%u,%u,%lld", m->targetHz, m->startHz, m->totalPulse);
            std::fprintf(g_dmLive.fp, ",%.1f,%.1f,%.1f,%.1f",
                         m->tAccMs, m->tConstMs, m->tDecMs, m->tTotalMs);
        }
    } else {
        std::fprintf(g_dmLive.fp, ",na,na,na,na,na,na,na,na,na,na,na,na,na,na,na,na,na,na");
    }

    std::fputc('\n', g_dmLive.fp);
    std::fflush(g_dmLive.fp);
}

}  // namespace

// 串口段解析统一在 config/serial_section（COM1/COM2 共用一套字段名），
// 本文件不再自己复制一份，也不再为了这个函数去 include COM1 的头文件。

bool FuelDevice::LoadConfig(const jsonx::Value& root, std::string& err) {
    raw_ = root;
    simulate_ = root.get("simulate").asBool(true);
    writeEnabled_ = root.get("write_enabled").asBool(true);
    sampleIntervalMs_ = static_cast<int>(root.get("sample_interval_ms").asInt(500));
    // 设备自己的落盘位置随四目录布局写死，不在配置里重复写。
    logDir_ = util::EngineLogDir();
    dataDir_ = util::EngineDataDir();

    const jsonx::Value& plc = root.get("plc");
    plcCfg_.serial = config::ParseSerialSection(plc, "COM2");
    // 单元号 / 帧语法 / 地址编码是协议事实，不是现场可调项：写死在 omron 常量里
    // （见 device/plc/hostlink.h 的 kPlcUnit / kPlcMode / kPlcEncoding），serial.json 不再配置。
    plcCfg_.unit = omron::kPlcUnit;
    plcCfg_.mode = omron::kPlcMode;
    plcCfg_.encoding = omron::kPlcEncoding;
    // 2026-12-02 现场：一帧读 50 字（227 字符回应）在 38400-7E2 上偶发超过 600 ms，
    // 单帧超时就直接判"通讯丢失"。超时抬到 1200 ms，重试保持"失败后再发一帧"。
    plcCfg_.responseTimeoutMs = static_cast<int>(plc.get("timeout_ms").asInt(1200));
    plcCfg_.retries = static_cast<int>(plc.get("retries").asInt(1));
    Logger::SerialLog().Info("CONFIG: PLC unit=" +
                             std::string(plcCfg_.unit < 10 ? "0" : "") +
                             std::to_string(plcCfg_.unit) +
                             " proto=fins_fa addr=hex (hardcoded, not from serial.json)");

    // PLC read block is fixed: DM0000..DM0049, one FA frame, 50 words.
    // No address, count or word-index config is kept here anymore.
    // COM1 的 analog/channels 两段不在这里读：正式引擎不碰 COM1（只在 tools 探针里用）。

    if (simulate_)
        Logger::SerialLog().Info("CONFIG: simulate=true -> no physical serial I/O will be performed");
    (void)err;
    return true;
}

bool FuelDevice::Open() {
    std::lock_guard<std::mutex> lk(mu_);
    if (simulate_) {
        Logger::SerialLog().Info("FuelDevice open (simulation backend)");
        return true;
    }
    std::string e;
    lastOpenAttemptMs_ = util::NowMs();
    if (!plc_.Open(plcCfg_, e)) {
        lastOpenError_ = e;
        Logger::SerialLog().Error("PLC open failed: " + e +
                                 " (the polling loop keeps retrying; check COM2 exists and is not held by the old program)");
        return false;
    }
    lastOpenError_.clear();
    plc_.SetTraceCallback([](const std::string& s) { Logger::SerialLog().Trace("[PLC] " + s); });

    // COM1 不在此开关；这里只管 COM2。
    return true;
}

bool FuelDevice::EnsurePlcOpen(std::string& err) {
    if (simulate_) return true;
    if (plc_.IsOpen()) return true;
    const long long now = util::NowMs();
    if (now - lastOpenAttemptMs_ < 2000) {          // retry at most every 2 s
        err = lastOpenError_.empty() ? "COM2 not open" : lastOpenError_;
        return false;
    }
    lastOpenAttemptMs_ = now;
    std::string e;
    if (!plc_.Open(plcCfg_, e)) {
        lastOpenError_ = e;
        err = e;
        Logger::SerialLog().Warn("PLC reopen failed: " + e);
        return false;
    }
    lastOpenError_.clear();
    plc_.SetTraceCallback([](const std::string& s) { Logger::SerialLog().Trace("[PLC] " + s); });
    Logger::SerialLog().Info("PLC reopened ok (COM2) - link recovered without restarting the program");
    return true;
}

void FuelDevice::Close() {
    std::lock_guard<std::mutex> lk(mu_);
    plc_.Close();
}

bool FuelDevice::IsOpen() const {
    if (simulate_) return true;
    return plc_.IsOpen();
}

void FuelDevice::SimulateApplyLimitWrite(unsigned int addr) {
    // 模拟模式不伪造到位回执：定位写之后 DM0024 仍停在“未定位”（7），
    // 流程会卡在“等设备到位”，正好用来验证界面上的“标记已到位”人工放行。
    // 只有回原点（0x001F）才把到位状态清零。
    if (addr != 0x001F) {
        Logger::SerialLog().Info("SIM 定位写 D" + omron::FormatAddress(addr, plcCfg_.encoding) +
                                " -> 模拟不置到位，DM0024 保持 " + std::to_string(simLimit_));
        return;
    }
    simLimitTarget_ = 7;
    simLimitChangeMs_ = util::NowMs() + 1500;   // 模拟 PLC 执行机构的动作时间
    Logger::SerialLog().Info("SIM 定位写 D" + omron::FormatAddress(addr, plcCfg_.encoding) +
                           " -> 1.5s 后 DM0024 置 7（回原点，到位状态清零）");
}

void FuelDevice::SimulatePoll(DeviceSnapshot& out) {
    const double t = static_cast<double>(out.ts) / 1000.0;
    // 定位写指令的到位回执：到点后把状态字换成目标值，模拟 PLC 的到位点亮。
    if (simLimit_ != simLimitTarget_ && out.ts >= simLimitChangeMs_) {
        simLimit_ = simLimitTarget_;
        Logger::SerialLog().Info("SIM DM0024 -> " + std::to_string(simLimit_) + "（到位回执生效）");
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
    out.plcWords[W_LIMIT_STATUS] = simLimit_;     // 7 = 未定位；2010/2100/1000 按旧工程取位各亮一灯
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

void FuelDevice::PollDmExtensions() {
    const long long now = util::NowMs();
    // G 块（模拟量单元参数）：量程字 D0258 决定 AI 换算档位，60 秒刷新一次。
    if (g_dmLive.g.empty() || now - g_dmLive.lastRangeMs > 60000) {
        omron::HostLinkResult r = plc_.ReadDM(0x0258, 13);
        if (r.ok) {
            g_dmLive.g = plc_.LastWords();
            g_dmLive.lastRangeMs = now;
        }
    }
    // B 块（端口 1/2 脉冲参数）与 D 块（8 个坐标字）：设定量，2 秒补读一次。
    if (g_dmLive.lastExtMs == 0 || now - g_dmLive.lastExtMs > 2000) {
        g_dmLive.lastExtMs = now;
        omron::HostLinkResult rb = plc_.ReadDM(0x003C, 17);
        if (rb.ok) g_dmLive.b = plc_.LastWords();
        omron::HostLinkResult rd = plc_.ReadDM(0x006E, 8);
        if (rd.ok) g_dmLive.d = plc_.LastWords();
    }
    // AR 区实时位置：A0275~A0278（旋转低/高 + 高度低/高）、A0322~A0323（距离低/高）。
    // 只读，不参与任何动作判定；每轮都读，界面才能跟着机构走。
    // FINS 区码 "B3" = AR 区，字地址按十六进制给（0275 / 0322）。
    // 两次读之间 LastWords 会被覆盖，所以每读一次立刻搬走。
    omron::HostLinkResult r1 = plc_.FinsReadArea("B3", 0x0275, 4);
    if (r1.ok) {
        if (g_dmLive.ar.size() != 6) g_dmLive.ar.assign(6, 0u);
        const auto& w1 = plc_.LastWords();
        for (size_t i = 0; i < w1.size() && i < 4; ++i) g_dmLive.ar[i] = w1[i];
    }
    omron::HostLinkResult r2 = plc_.FinsReadArea("B3", 0x0322, 2);
    if (r2.ok) {
        if (g_dmLive.ar.size() != 6) g_dmLive.ar.assign(6, 0u);
        const auto& w2 = plc_.LastWords();
        for (size_t i = 0; i < w2.size() && i < 2; ++i) g_dmLive.ar[4 + i] = w2[i];
    }
}

// 主轮询：一次 Poll 出一份完整快照（PLC 50 字 + 模拟量工程值 + 状态字）。
// 加锁 mu_：轮询与写入不能同时进行，否则会读到"写了一半"的寄存器镜像。
// 返回值恒为 true（失败信息放在 out.error / out.plcMessage 里），
// 上层用 out.valid 判断这份快照能不能用。
bool FuelDevice::Poll(DeviceSnapshot& out) {
    std::lock_guard<std::mutex> lk(mu_);
    out = DeviceSnapshot();
    out.ts = util::NowMs();

    if (simulate_) {
        SimulatePoll(out);
        return true;
    }

    // COM1 不在本函数里：正式引擎不读 COM1，只在 tools 探针里读。
    // 这里只保证 COM2 的 50 字与状态字。

    // PLC polling: one fixed block, DM0000..DM0049.
    bool plcReady = true;
    if (!simulate_) {
        std::string oe;
        plcReady = EnsurePlcOpen(oe);
        if (!plcReady) {
            out.plcOk = false;
            out.plcEndCode = "----";
            out.plcMessage = "PLC 串口 COM2 未打开（" + oe + "），本轮未读取";
            out.error = "plc: " + oe;
        }
    }
    if (plcReady) {
        omron::HostLinkResult r = plc_.ReadDM(0, static_cast<unsigned int>(W_COUNT));
        out.plcOk = r.ok;
        out.plcTx = r.tx;
        out.plcRx = r.rx;
        out.plcEndCode = r.endCode;
        out.plcMessage = r.message;
        const auto& src = plc_.LastWords();
        // 清零按整个数组的字节数，不是 50 字节。
        std::memset(out.plcWords, 0, sizeof(out.plcWords));
        // 整块原样拷贝 50 字，不按“已知/未知”筛选，也不解释未知偏移。
        const size_t n = std::min(src.size(), static_cast<size_t>(W_COUNT));
        if (n) std::memcpy(out.plcWords, src.data(), n * sizeof(unsigned int));
        if (r.ok) {
            std::ostringstream regs;
            for (size_t i = 0; i < W_COUNT; ++i) {
                char buf[40];
                std::snprintf(buf, sizeof(buf), "D%04X=%04X",
                              static_cast<unsigned>(i), out.plcWords[i]);
                if (i) regs << ' ';
                regs << buf;
            }
            out.plcRegText = regs.str();
        }
    }

    // 主块读完、A 块已拷贝后，再补读扩展块（E/D/B/G）；不覆盖 out.plcWords。
    if (out.plcOk) PollDmExtensions();

    // AR 区实时位置（旋转 / 高度 / 距离），低字在前拼 32 位有符号。
    if (out.plcOk && g_dmLive.ar.size() == 6) {
        out.arRot = static_cast<int>(LowHigh32(g_dmLive.ar, 0));
        out.arHeight = static_cast<int>(LowHigh32(g_dmLive.ar, 2));
        out.arDist = static_cast<int>(LowHigh32(g_dmLive.ar, 4));
        out.arOk = true;
    }

    // Hard-coded word map. These are block offsets, not PLC addresses.
    // T1..T10: x0.1; water/liquid: x0.01 (same as the old Form1D labels).
    if (out.plcOk) {
        const auto& w = out.plcWords;

        out.channels["t1"] = w[W_T1] * 0.1;
        out.channels["t2"] = w[W_T2] * 0.1;
        out.channels["t3"] = w[W_T3] * 0.1;
        out.channels["t4"] = w[W_T4] * 0.1;
        out.channels["t5"] = w[W_T5] * 0.1;
        out.channels["t6"] = w[W_T6] * 0.1;
        out.channels["t7"] = w[W_T7] * 0.1;
        out.channels["t8"] = w[W_T8] * 0.1;
        out.channels["t9"] = w[W_T9] * 0.1;
        out.channels["t10"] = w[W_T10] * 0.1;

        out.rawChannels["t1"] = static_cast<int>(w[W_T1]);
        out.rawChannels["t2"] = static_cast<int>(w[W_T2]);
        out.rawChannels["t3"] = static_cast<int>(w[W_T3]);
        out.rawChannels["t4"] = static_cast<int>(w[W_T4]);
        out.rawChannels["t5"] = static_cast<int>(w[W_T5]);
        out.rawChannels["t6"] = static_cast<int>(w[W_T6]);
        out.rawChannels["t7"] = static_cast<int>(w[W_T7]);
        out.rawChannels["t8"] = static_cast<int>(w[W_T8]);
        out.rawChannels["t9"] = static_cast<int>(w[W_T9]);
        out.rawChannels["t10"] = static_cast<int>(w[W_T10]);

        // 进水 / 出水温度：照旧工程 Form1D 的 LabelDT12 / LabelDT14，x0.01 ℃。
        // 现场实测 DM12=2221 -> 22.21 ℃、DM14=2212 -> 22.12 ℃。
        out.channels["t_water_in"] = w[W_WATER_IN] * 0.01;
        out.channels["t_water_out"] = w[W_WATER_OUT] * 0.01;
        // 液温：旧工程 Form1D 的 LabelDT16，同一口径 x0.01 ℃。
        out.channels["t_liquid"] = w[W_LIQUID] * 0.01;

        out.statusOutRaw = w[W_OUT_STATUS];
        out.statusLimitRaw = w[W_LIMIT_STATUS];
        // 001A 是十进制加权字，四路各占一位，1=通 / 2=断：个位 101.04 风机、
        // 十位 101.05 点火、百位 101.06 循环油门、千位 101.07 zdxfczz。
        // 必须按十进制取位，不能按二进制位掩码（2222 是四路全断，不是 bit1）。
        out.out1 = (out.statusOutRaw / 1u) % 10u == 1u;
        out.out2 = (out.statusOutRaw / 10u) % 10u == 1u;
        out.out3 = (out.statusOutRaw / 100u) % 10u == 1u;
        // 到位判据只保留一份实现：business\detect_flow.cpp 的 LimitDigitIsOne()
        // 直接吃 statusLimitRaw，这里不再重复取位，免得改一处漏一处。

        if (out.channels.count("t1")) out.t1 = out.channels["t1"];
        if (out.channels.count("t2")) out.t2 = out.channels["t2"];
    }
    // 常驻轮询自动落盘，不需要用 --dm-map 手工跑。
    WriteDmLiveRow(out);
    // 快照有效与否只看 COM2。
    out.valid = out.plcOk;
    return out.valid;
}

PlcOpResult FuelDevice::WriteRegister(unsigned int addr, unsigned int value) {
    return WriteRegisters(addr, std::vector<unsigned int>{value});
}

// 写一组 DM 字。执行顺序（顺序不能变）：
//   1) 配置层开关 write_enabled=false 时直接拒绝（防止现场误操作写坏 PLC 程序区）
//   2) 协议层边界校验（ValidateDmWrite），不合规连帧都不组
//   3) 仿真模式只回显不发送
//   4) 串口没开则返回中文原因（"指令未下发"），绝不假装成功
//   5) 真正下发并记录 TX/RX/结束码
// 注意：这里没有业务白名单，白名单在 command_router 里，两层的顺序是先白名单后边界。
PlcOpResult FuelDevice::WriteRegisters(unsigned int addr, const std::vector<unsigned int>& words) {
    std::lock_guard<std::mutex> lk(mu_);
    PlcOpResult out;
    if (!writeEnabled_) {
        out.message = "write disabled by config (write_enabled=false)";
        Logger::SerialLog().Warn("PLC write blocked: " + out.message);
        return out;
    }
    // 协议边界先于任何串口/模拟动作：地址、字数、字值不合规时连帧都不组。
    std::string bad;
    if (!omron::ValidateDmWrite(addr, words, bad)) {
        out.message = bad;
        Logger::SerialLog().Warn("PLC write blocked: " + bad);
        return out;
    }
    if (simulate_) {
        out.ok = true;
        out.tx = PreviewFrame(plcCfg_.unit, plcCfg_.encoding, addr, words);
        out.rx = "(simulated)";
        out.endCode = "0000";
        out.message = "simulated write accepted";
        Logger::SerialLog().Info("SIM write D" + omron::FormatAddress(addr, plcCfg_.encoding) + " <- " + out.tx);
        SimulateApplyLimitWrite(addr);
        return out;
    }
    // A click must never disappear silently: if COM2 is not open the frame is not
    // built at all and the caller gets a sentence it can show the operator.
    std::string oe;
    if (!EnsurePlcOpen(oe)) {
        out.message = "PLC 串口 COM2 未打开（" + oe + "），指令未下发";
        out.endCode = "----";
        Logger::SerialLog().Error("PLC write skipped: " + out.message);
        return out;
    }
    omron::HostLinkResult r = plc_.WriteDM(addr, words);
    out.ok = r.ok;
    out.tx = r.tx;
    out.rx = r.rx;
    out.endCode = r.endCode;
    out.message = r.message;
    if (r.ok)
        Logger::SerialLog().Info("PLC write ok: D" + omron::FormatAddress(addr, plcCfg_.encoding) +
                                " words=" + std::to_string(words.size()));
    else
        Logger::SerialLog().Error("PLC write FAILED: " + r.message + " tx=" + util::frameToText(r.tx));
    return out;
}

PlcOpResult FuelDevice::ReadRegisters(unsigned int addr, unsigned int count) {
    std::lock_guard<std::mutex> lk(mu_);
    PlcOpResult out;
    if (simulate_) {
        out.ok = true;
        out.tx = omron::BuildFinsReadFrame(plcCfg_.unit, addr, count);
        out.endCode = "0000";
        out.message = "simulated read";
        out.words.assign(count, 0);
        return out;
    }
    omron::HostLinkResult r = plc_.ReadDM(addr, count);
    out.ok = r.ok;
    out.tx = r.tx;
    out.rx = r.rx;
    out.endCode = r.endCode;
    out.message = r.message;
    out.words = plc_.LastWords();
    return out;
}

// 模块接口：Engine 只按注册表调这几样，不再逐个写 if。
bool FuelDevice::Start(std::string& err) {
    // PLC 自己的线程是 DevBus（由 Engine 启动），本模块没有额外线程。
    err.clear();
    return true;
}

std::vector<std::string> FuelDevice::ActionNames() const {
    return table_.Names();
}

std::string FuelDevice::Info() const {
    std::string s = std::string("COM2 ");
    s += simulate_ ? "仿真" : (IsOpen() ? "已打开" : "未打开");
    s += writeEnabled_ ? " · 允许写" : " · 禁止写";
    s += " · 动作 " + std::to_string(table_.Names().size()) + " 条";
    return s;
}

// 内置动作表：FuelDevice 自己持有（构造时 LoadDefaults 一次），不再读配置。
FuelDevice::FuelDevice() { table_.LoadDefaults(); }

// 动作执行：动作名 -> (地址, 值) -> 校验 -> 组帧 -> 写串口。
// 上层只知道动作名，不知道指令字、值，也不知道帧长什么样。
PlcOpResult FuelDevice::Execute(const std::string& action, const std::vector<unsigned int>& args) {
    PlcOpResult r;
    const ActionSpec* sp = table_.Find(action);
    if (!sp) {
        r.message = "未知动作名 \"" + action + "\"，指令未下发";
        Logger::SerialLog().Warn("PLC action rejected: " + r.message);
        return r;
    }
    if (sp->kind == ActionKind::Local) {
        r.ok = true;
        r.message = "本地动作，无报文";
        return r;
    }
    unsigned int addr = 0;
    if (!ParseRegOffset(sp->reg, addr)) {
        r.message = "动作表登记地址无法解析：" + sp->reg + "，指令未下发";
        Logger::SerialLog().Warn("PLC action rejected: " + r.message);
        return r;
    }
    const std::vector<unsigned int> words =
        (sp->kind == ActionKind::Batch) ? args : std::vector<unsigned int>{sp->value};

    std::string why;
    if (!Validate(*sp, addr, words, why)) {
        r.message = why;
        Logger::SerialLog().Warn("PLC action blocked (" + sp->name + "): " + why);
        return r;
    }
    return WriteRegisters(addr, words);
}

// 校验钩子。目前的规则（都能在动作表里查得到，不是手抄的）：
//   1) 地址+字数必须在动作表里有一条对应项（表被改错时这里会立刻失败）；
//   2) 批量动作字数必须正好等于表里的 count；
//   3) 定位坐标上限 12000（安全位置，不是 65535）。
bool FuelDevice::Validate(const ActionSpec& sp, unsigned int addr,
                          const std::vector<unsigned int>& words, std::string& why) const {
    const unsigned int count = static_cast<unsigned int>(words.size());
    if (!table_.IsAllowed(addr, count)) {
        why = "指令 D" + omron::FormatAddress(addr, omron::kPlcEncoding) + " x" +
              std::to_string(count) + " 不在动作表登记范围内，指令未下发";
        return false;
    }
    if (sp.kind == ActionKind::Batch && count != sp.count) {
        why = sp.name + " 需要正好 " + std::to_string(sp.count) + " 个字，收到 " +
              std::to_string(count) + " 个，指令未下发";
        return false;
    }
    if (sp.kind == ActionKind::Batch) {
        for (size_t i = 0; i < words.size(); ++i) {
            if (words[i] > 12000u) {
                why = "拒绝写入：D" + omron::FormatAddress(addr, omron::kPlcEncoding) + " 第 " +
                      std::to_string(i + 1) + " 个字 " + std::to_string(words[i]) +
                      " 超过坐标安全上限 12000，指令未下发";
                return false;
            }
        }
    }
    return true;
}

std::string FuelDevice::PreviewFrame(int unit, omron::AddrEncoding enc,
                                    unsigned int addr, const std::vector<unsigned int>& words) {
    (void)enc;   // FA frames are always hex-addressed; kept for signature compatibility
    return omron::BuildFinsWriteFrame(unit, addr, words);
}

} // namespace plc
