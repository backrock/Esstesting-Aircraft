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
// 仿真模式（cfg simulate=true）走 FuelSimulator::Build（fuel_simulator.cpp），
// 不碰任何串口，但输出的结构与真实模式完全一致，界面无法区分。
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

// ---- 串口负载相关的四个口径（改这里就够了，别散落在各函数里）----
// 【排查期总开关】2026-12-16：现场口径 = 除 50 字主读外一律不读（旧工程也只有这一条读帧）。
// true = 整个 PollDmExtensions 直接 return：A 区两帧、探针 1/2、B/G/D 诊断块全部不发帧。
// 2026-12-16 晚：现场要求恢复 A 区读（要看清"判到位那一刻距离差多少"），改回 false。
// 探针 1/2 仍由 kDiagAxisStatus / kDiagStuckProbe 单独控制，不受本开关影响。
constexpr bool kReadDisabledForProbe = false;
// 诊断块 B/G/D 默认关闭：只喂 dm_live csv，界面/流程都不消费，每轮多两条帧。
constexpr bool kReadDiagBlocks = false;
// A 区当前位置：一帧结束后再等 1 秒发下一帧；窗口最长 180 秒兜底。
// A 区一轮读回 6 + 6 字：位置 6 字（旋转/高度/距离）+ 状态 6 字（A280/A281、A326/A327，含 A324/A325 垫字）。
// 排查结束恢复原状：把两处 FinsReadArea 长度改回 4 / 2，再把这个常量改回 6、删掉落库到 ar[6..11] 的映射。
constexpr size_t kArTotalWords = 12;
constexpr long long kArReadEveryMs = 1000;
constexpr long long kArWatchMaxMs = 180000;
// 关窗判据（全工程只此一处，见 PollDmExtensions 里的"关窗的唯一判据"段）：
//   到位标志变 1 起算，先硬等 6 秒；三轴位置连续 3 秒完全不变 -> 认停住，关窗；
//   位置还在变就一直读，最后靠 180 秒安全网（kArWatchMaxMs）必停。
// 不再有"读数==目标即关"，也不再有"8 秒没相等兜底"：行程长短各设备不同，这两种都比不准。
constexpr long long kArSettleHoldMs = 6000;   // 到位后先等这么久，再开始判"停没停"
constexpr long long kArStillMs = 3000;        // 三轴位置连续这么久完全没变，算停住
// PLC 上电就绪握手：探测间隔 300 ms，最长等 90 秒（现场实测 59 秒）。
constexpr long long kPlcReadyProbeGapMs = 300;
constexpr long long kPlcReadyMaxMs = 90000;

// ===================== [临时探针] 排查“旋转完不动”专用 =====================
// 两块都是纯读（FINS 0101 读命令），不写 PLC 任何存储器，排查结束后整段删除：
//   1) kDiagAxisStatus：只控制 [DIAG] axis status 一行日志；状态字已随 A 区两帧读回（长度 4→6、2→6），不再单独发帧
//   2) kDiagStuckProbe：旋转已到位、但高度/距离 60 秒不动时，补一枪 A444 / A438 / A100~A107
// 排查期间保持 true；要做“干净基线”对比时把这里改 false 即可。
// 探针 1（不发帧，只把已有的 A 区读数按轴打一行日志）：保留，用来看"哪一轴在动、动多少"。
constexpr bool kDiagAxisStatus = true;
// 探针 2（卡住 6 s 补读 A444/A438/A100~A107，会额外发 3 条帧）：本次恢复 A 区读时先关掉，
// 它跟"看得清坐标"无关，只会多占串口。要看时改回 true。
constexpr bool kDiagStuckProbe = false;
constexpr long long kDiagStuckHoldMs = 6000;
// =================== [临时探针] 结束（删除时连字段一起删） ===================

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
    // AR 区实时位置（只读）：A276~A279 + A322~A323，给定位页显示当前坐标用。
    // 端口 0 旋转 A276/A277（低/高）、端口 1 升降 A278/A279、端口 2 前后 A322/A323。
    // FINS 字地址 = CX 十进制编号转十六进制：A276→0x0114、A322→0x0142。
    std::vector<unsigned int> ar;  // [0..1] 旋转，[2..3] 升降，[4..5] 前后（低字在前）
    // AR 读结果的状态：arOk 只在"两帧都成功"时为 true；连续失败到上限就置 false 并清 ar，
    // 界面回到 "--"，不拿上一次的旧值冒充实时位置。
    bool arOk = false;
    int arFailN = 0;               // 连续失败轮数（成功一轮即清零）
    long long lastArErrMs = 0;     // 失败日志限流：1 秒最多一条
    long long lastArLogMs = 0;     // 坐标日志：值变化即打，否则 2 秒一条心跳
    bool arHasLast = false;        // 是否已有上一次打出过的坐标（判断"变化"用）
    int arLastRot = 0, arLastHgt = 0, arLastDst = 0;
    // 最近一轮 AR 读的原始报文，给界面（定位页 / 状态监视页）原样显示。
    std::string arFrameText;
    // ---- A 区按需读窗口：开关 + 关窗判据，全工程只有 win 这一组状态 ----
    // 开：0096/0097/0098/001F 写成功（流程下发与定位页手动同一入口）、开机一次、界面按钮；
    // 关：到位后等 6 秒且位置停 3 秒、180 秒安全网、业务层 ar_read stop。
    struct ArWindow {
        bool on = false;                     // 窗口是否开启
        long long startMs = 0;               // 开窗时刻（算 180 s 安全网）
        long long lastRoundMs = 0;           // 上一轮 AR 读结束时刻（帧结束才计时）
        bool oneShot = false;                // 只读一次（开机 / 界面按钮）
        int limitKind = 0;                   // 到位位：1 温度(十位)/2 热流(百位)/3 样品(千位)/0 回原点(无位)
        long long arrivedMs = 0;             // 到位位变 1 的时刻；位掉了清零重新计
        bool hasPos = false;                 // 是否已记下三轴基准
        int lastRot = 0, lastHeight = 0, lastDist = 0;   // 上一轮三轴原始值（判"还在动"）
        long long lastMoveMs = 0;            // 三轴最后一次变化的时刻
    } win;
    // [临时探针] 卡死自检：坐标最后一次变化时刻 + 是否已补读过异常码（开窗时复位）
    struct StuckProbe {
        int prevRot = 0, prevHgt = 0, prevDst = 0;
        long long lastChangeMs = 0;
        bool done = false;
    } probe;
    // ---- D70~D77 诊断块（只在窗口期读，平时零帧）：D74 = PLS2 脉冲目标值，D75 应为 0000 ----
    struct D74Diag {
        unsigned int w[kD74Count]{};   // D70~D77 原样
        bool ok = false;
        bool hasLast = false;          // 是否已打过日志（判断"变化即打"）
        unsigned int lastLog[kD74Count]{};
        long long lastLogMs = 0;
    } d74dg;
    unsigned int lastLimitRaw = 0;     // 上一拍 D0024，用来抓"某一位 0→1"（判到位瞬间）
};

DmLiveState g_dmLive;

// 32 位量按"低字在前、高字在后"拼接（PDF：D62/D63、D64/D65 等）。
unsigned LowHigh32(const std::vector<unsigned int>& w, size_t idx) {
    if (idx + 1 >= w.size()) return 0u;
    return (w[idx] & 0xFFFFu) | ((w[idx + 1] & 0xFFFFu) << 16);
}

// 16 位有符号坐标字 -> 真实脉冲。
long long SignedPulse(unsigned raw) {
    const int v = (raw & 0x8000u) ? static_cast<int>(raw | 0xFFFF0000u) : static_cast<int>(raw);
    return CoordToPulse(v);
}

// 32 位有符号值（低字在前）-> 真实脉冲，位置字可能是负坐标。
long long LowHigh32Pulse(const std::vector<unsigned int>& w, size_t idx) {
    const unsigned u = LowHigh32(w, idx);
    const long long v = (u & 0x80000000u) ? static_cast<long long>(u) - 4294967296LL
                                          : static_cast<long long>(u);
    return CoordToPulse(v);
}

// ---- AR 位置日志（16 进制口径，现场要能直接和 CX 监视对上） ----
std::string ArHex4(unsigned v) {
    char b[8];
    std::snprintf(b, sizeof(b), "%04X", v & 0xFFFFu);
    return std::string(b);
}

// 一次 AR 读失败的可读描述：结束码 + 解析/长度原因（来自 HostLinkResult）。
std::string ArFailText(const omron::HostLinkResult& r) {
    if (r.ok) return "ok";
    std::string s = "FAIL endCode=" + (r.endCode.empty() ? std::string("----") : r.endCode);
    if (!r.message.empty()) s += " reason=" + r.message;
    return s;
}

// 一次 AR 读的原始报文行：TX / RX / 结束码，界面直接照原样显示，不做缩写。
std::string ArReadLine(const omron::HostLinkResult& r) {
    std::string s = "TX=" + r.tx + " RX=" + r.rx +
                    " endCode=" + (r.endCode.empty() ? std::string("----") : r.endCode);
    if (!r.ok) s += " FAIL reason=" + r.message;
    return s;
}

// 三组坐标进串口日志（同时镜像到引擎总日志 + 界面"系统运行日志"）：
// 值变化即打一行，没变化每 2 秒打一条心跳，避免 300 ms 轮询把日志刷爆。
void LogArPositionIfNeeded(long long now) {
    if (g_dmLive.ar.size() != kArTotalWords) return;
    const int rot = static_cast<int>(LowHigh32(g_dmLive.ar, 0));
    const int hgt = static_cast<int>(LowHigh32(g_dmLive.ar, 2));
    const int dst = static_cast<int>(LowHigh32(g_dmLive.ar, 4));
    const bool changed = !g_dmLive.arHasLast || rot != g_dmLive.arLastRot ||
                         hgt != g_dmLive.arLastHgt || dst != g_dmLive.arLastDst;
    if (!changed && now - g_dmLive.lastArLogMs < 2000) return;
    g_dmLive.arHasLast = true;
    g_dmLive.arLastRot = rot;
    g_dmLive.arLastHgt = hgt;
    g_dmLive.arLastDst = dst;
    g_dmLive.lastArLogMs = now;
    char buf[320];
    std::snprintf(buf, sizeof(buf),
                  "[AR] A275=%s %s A277=%s %s A322=%s %s | 旋转=%d (%.1f°) 高度=%d (%.1f) 距离=%d (%.1f)",
                  ArHex4(g_dmLive.ar[0]).c_str(), ArHex4(g_dmLive.ar[1]).c_str(),
                  ArHex4(g_dmLive.ar[2]).c_str(), ArHex4(g_dmLive.ar[3]).c_str(),
                  ArHex4(g_dmLive.ar[4]).c_str(), ArHex4(g_dmLive.ar[5]).c_str(),
                  rot, rot / 4348.0 * 90.0, hgt, static_cast<double>(PulseToCoord(hgt)),
                  dst, static_cast<double>(PulseToCoord(dst)));
    Logger::SerialLog().Info(buf);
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

// 坐标 <-> 脉冲（唯一实现）：1 坐标 = 10 脉冲，旧工程 ×10 口径。必须放在匿名命名空间之外。
long long CoordToPulse(long long coord) { return coord * kPulsePerCoord; }
long long PulseToCoord(long long pulse) { return pulse / kPulsePerCoord; }

// 十进制取位 DigitIsOne 已移到 plc_types.cpp（上层判到位也要用，避免上层为此 include 设备头）。
// 本文件继续按同一口径调用 plc::DigitIsOne，不再有第二份 %10 取位。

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
    // 每次开串口都重新握手：PLC 可能刚上电，或刚被断电重启。
    plcReadied_ = false;
    plcProbeStartMs_ = 0;
    lastProbeMs_ = 0;
    plcReadyTimeoutLogged_ = false;
    plcReadFailN_ = 0;
    arBootReadDone_ = false;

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
    // 重开串口后先重新握手，不把"上次会话的已就绪"当真。
    plcReadied_ = false;
    plcProbeStartMs_ = 0;
    lastProbeMs_ = 0;
    plcReadyTimeoutLogged_ = false;
    plcReadFailN_ = 0;
    arBootReadDone_ = false;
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

void FuelDevice::PollDmExtensions(unsigned int limitStatusWord) {
    // ================= 排查期总开关（2026-12-16） =================
    // 旧工程只有一条读帧：读 D0000 起 50 字（@00FA0000000000101820000000032）。
    // 没有 A 区读、没有诊断块读、没有写后回读。现在按"除 50 字外一律不读"的口径，
    // 本函数整体屏蔽（A 区两帧 0x0114/0x0142、探针 1 状态字日志、探针 2 A444/A438/A100~A107、
    // 以及本来就没开的 B/G/D 诊断块）。代码全部保留，排查结束删掉这一行 return 即可恢复。
    // 同时保留：50 字主读、PLC 就绪握手（读 D0000 1 字）。
    if (kReadDisabledForProbe) return;
    // ============================================================
    const long long now = util::NowMs();
    // ---- 诊断块 B/G/D：默认关闭（kReadDiagBlocks = false）----
    // 这三块只喂 dm_live_*.csv，界面与流程都不消费；每轮多两条帧会把串口占满，
    // 50 字主读的间隔被顶到 600 ms 以上。要现场排查时把这个常量改回 true 即可。
    if (kReadDiagBlocks) {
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
    }   // end if (kReadDiagBlocks)

    // ---- A 区当前位置：按需读，不再每轮读 ----
    //   开窗：0096 / 0097 / 0098 / 001F 下发成功、开机就绪后读一次、界面点"读当前位置"；
    //   关窗：流程到位或停止（业务层发 ar_read stop）、读失败到上限、或 180 s 兜底。
    //   节奏：上一帧完全结束后再等 1 秒才发下一帧（成功失败一样），不是固定节拍。
    if (g_dmLive.win.on && now - g_dmLive.win.startMs >= kArWatchMaxMs) {
        g_dmLive.win.on = false;
        Logger::SerialLog().Warn("[AR] watch auto-stopped after " +
                                 std::to_string(kArWatchMaxMs / 1000) + " s (no stop signal received)");
    }
    // 两个标志同时为 true（窗口在跑，又压了一次"读当前位置"或开机单读）时以窗口为准：
    // 直接把一次性读吃掉，否则它会绕过下面 1 秒间隔，在两个窗口帧之间多插一帧。
    if (g_dmLive.win.on && g_dmLive.win.oneShot) g_dmLive.win.oneShot = false;
    const bool arOneShot = g_dmLive.win.oneShot;
    g_dmLive.win.oneShot = false;
    if (!g_dmLive.win.on && !arOneShot) return;                                // 空闲：一条 AR 帧都不发
    if (!arOneShot && now - g_dmLive.win.lastRoundMs < kArReadEveryMs) return;    // 帧结束再等 1 秒
    // AR 区实时位置：A276~A279（旋转低/高 + 升降低/高）、A322~A323（前后低/高）。
    // 三轴位置字的权威口径（与 PLC 程序 MOV 段、probe_demo 文档一致）：
    //   端口 0 旋转 A276/A277、端口 1 升降 A278/A279、端口 2 前后 A322/A323——低字在前。
    // 只读，不参与任何动作判定；每轮都读，界面才能跟着机构走。
    // FINS 区码 "B3" = AR 区。CX 给的是十进制编号，报文里的字地址必须是十六进制：
    // A276 → 276 = 0x0114，A322 → 322 = 0x0142。与旧工程 D110 → 0x006E 同一个换算口径。
    // 2026-12-14 修正：原来从 A275（0x0113）起读 4 字，整体偏了整整一个字——
    // 旋转变成 A275|A276<<16（真值被抬到高字，显示 = 真值×65536），
    // 高度变成 A277|A278<<16（取到的是旋转高字 FFFF 或高度低字），
    // 现场看到 5898240.0° / 145817600.0 / 6553.5 就是这个原因。
    // 距离 A322/A323 地址本来是对的，现场 2407.0 正常，正好当对照。
    // 两次读之间 LastWords 会被覆盖，所以每读一次立刻搬走。
    // 读失败必须留痕：结果写进串口日志（1 秒最多一条），连续 3 次失败就清 ar、
    // 置 arOk=false，界面回到 "--"；恢复后打一条恢复日志。
    // 位置 + 状态一帧读回（不连续的两块用"起点提前、长度拉长"合成两条帧）：
    //   0x0114 起 6 字 = A276 A277 A278 A279 A280 A281
    //     旋转低/高、升降低/高、旋转状态、高度状态 —— 本来就连着，一帧搞定
    //   0x0142 起 6 字 = A322 A323 A324 A325 A326 A327
    //     距离低/高、A324/A325（读回不用，白白带 2 字）、距离状态 A326、A327
    //   每帧多读 2 字只多 8 字符（≈2.3 ms），比原来多两条帧（≈20 ms/条）便宜得多。
    // 排查结束要恢复原状：两条 FinsReadArea 长度改回 4 / 2，删掉下面两段状态映射与 [DIAG] 那行即可。
    const omron::HostLinkResult r1 = plc_.FinsReadArea("B3", 0x0114, 6);   // A276~A281
    if (r1.ok) {
        if (g_dmLive.ar.size() != kArTotalWords) g_dmLive.ar.assign(kArTotalWords, 0u);
        const auto& w1 = plc_.LastWords();
        for (size_t i = 0; i < 4 && i < w1.size(); ++i) g_dmLive.ar[i] = w1[i];   // A276~A279 → ar[0..3]
        if (w1.size() >= 6) {
            g_dmLive.ar[6] = w1[4];                                              // A280 旋转状态
            g_dmLive.ar[7] = w1[5];                                              // A281 高度状态
        }
    }
    const omron::HostLinkResult r2 = plc_.FinsReadArea("B3", 0x0142, 6);   // A322~A327
    if (r2.ok) {
        if (g_dmLive.ar.size() != kArTotalWords) g_dmLive.ar.assign(kArTotalWords, 0u);
        const auto& w2 = plc_.LastWords();
        for (size_t i = 0; i < 2 && i < w2.size(); ++i) g_dmLive.ar[4 + i] = w2[i]; // A322/A323 → ar[4..5]
        if (w2.size() >= 6) {
            g_dmLive.ar[8] = w2[2];                                              // A324（读回不用）
            g_dmLive.ar[9] = w2[3];                                              // A325（读回不用）
            g_dmLive.ar[10] = w2[4];                                             // A326 距离状态
            g_dmLive.ar[11] = w2[5];                                             // A327
        }
    }

    // [临时探针 1：kDiagAxisStatus] 只打一行日志，不再单独发帧（状态字已随上面两帧读回）
    if (kDiagAxisStatus && r1.ok && r2.ok) {
        Logger::SerialLog().Info("[DIAG] axis status: A280/A281=" + ArHex4(g_dmLive.ar[6] & 0xFFFFu) +
                                 "/" + ArHex4(g_dmLive.ar[7] & 0xFFFFu) +
                                 " A326/A327=" + ArHex4(g_dmLive.ar[10] & 0xFFFFu) +
                                 "/" + ArHex4(g_dmLive.ar[11] & 0xFFFFu));
    }

    g_dmLive.arFrameText = "A276~A281(0x0114) | " + ArReadLine(r1) + "\nA322~A327(0x0142) | " + ArReadLine(r2);

    // ============================ 关窗的唯一判据 ============================
    // 全工程只有这一段决定"读够了没有、要不要关 A 区窗口"，流程下发和定位页手动下发走同一段。
    // 三步（2026-12-28 改，取代原来的"读数==目标即关 / 8 秒没相等兜底"）：
    //   1) 到位标志（DM0018 十位/百位/千位；001F 回原点没有位，从开窗就当到位）变 1 起算；
    //   2) 到位后先硬等 kArSettleHoldMs（6 秒），这段时间一帧都不少读；
    //   3) 三轴（旋转/高度/距离）连续 kArStillMs（3 秒）完全相同 -> 认停住，关窗；
    //      还在变就一直读下去，最后靠 180 秒安全网（kArWatchMaxMs）必停。
    // 位置只看 A 区原始三轴，不比"目标"，因为行程时间各设备不同，拿目标比必然提前关。
    if (g_dmLive.win.on && r2.ok && g_dmLive.ar.size() >= 6) {
        const int rotNow = static_cast<int>(LowHigh32(g_dmLive.ar, 0));      // A276/A277
        const int heightNow = static_cast<int>(LowHigh32(g_dmLive.ar, 2));   // A278/A279
        const int distNow = static_cast<int>(LowHigh32(g_dmLive.ar, 4));     // A322/A323
        // 三轴基准 / 变化检测：任一轴变了就把"最后一次动的时刻"刷成现在
        if (!g_dmLive.win.hasPos) {
            g_dmLive.win.hasPos = true;
            g_dmLive.win.lastRot = rotNow;
            g_dmLive.win.lastHeight = heightNow;
            g_dmLive.win.lastDist = distNow;
            g_dmLive.win.lastMoveMs = now;
        } else if (rotNow != g_dmLive.win.lastRot ||
                   heightNow != g_dmLive.win.lastHeight ||
                   distNow != g_dmLive.win.lastDist) {
            g_dmLive.win.lastRot = rotNow;
            g_dmLive.win.lastHeight = heightNow;
            g_dmLive.win.lastDist = distNow;
            g_dmLive.win.lastMoveMs = now;
        }
        // 到位标志：001F 回原点没有位（kind 0），开窗即视为到位；其余看对应那一位
        const bool arrivedNow = g_dmLive.win.limitKind == 0 ||
                                DigitIsOne(limitStatusWord, g_dmLive.win.limitKind + 1);
        if (arrivedNow) {
            if (g_dmLive.win.arrivedMs == 0) g_dmLive.win.arrivedMs = now;
        } else {
            g_dmLive.win.arrivedMs = 0;   // 机构又走了（位掉回 0）：重新起算 6 秒
        }
        if (g_dmLive.win.arrivedMs != 0 &&
            now - g_dmLive.win.arrivedMs >= kArSettleHoldMs &&
            now - g_dmLive.win.lastMoveMs >= kArStillMs) {
            char buf[240];
            std::snprintf(buf, sizeof(buf),
                          "[ARR] 位置停住关窗：到位 %lld s、位置连续 %lld s 不变，共读 %lld s"
                          "（旋转 %.1f 高度 %.1f 距离 %.1f）",
                          (now - g_dmLive.win.arrivedMs) / 1000, kArStillMs / 1000,
                          (now - g_dmLive.win.startMs) / 1000,
                          static_cast<double>(PulseToCoord(rotNow)),
                          static_cast<double>(PulseToCoord(heightNow)),
                          static_cast<double>(PulseToCoord(distNow)));
            Logger::SerialLog().Info(buf);
            g_dmLive.win.on = false;
            g_dmLive.win.hasPos = false;
            g_dmLive.win.arrivedMs = 0;
        }
    }
    // =======================================================================

    // ---- D70~D77 诊断块（D74 = PLS2 脉冲目标值）----
    // 只在 AR 窗口期读（与 A 区同一个开关），平时零帧，不给 50 字主读添负担。
    // D74 运动过程中每个扫描周期都在重写，跑完保持最后写入值，所以窗口内读到就是最终值。
    // 日志带 A322 实到距离，现场一眼就能看出"目标 68E2、实到 6668"这种差。
    {
        const omron::HostLinkResult r3 = plc_.ReadDM(kD74Base, kD74Count);
        if (r3.ok) {
            const auto& w3 = plc_.LastWords();
            for (size_t i = 0; i < kD74Count; ++i)
                g_dmLive.d74dg.w[i] = (i < w3.size()) ? w3[i] : 0u;
            g_dmLive.d74dg.ok = true;
            const bool changed = !g_dmLive.d74dg.hasLast ||
                std::memcmp(g_dmLive.d74dg.lastLog, g_dmLive.d74dg.w, sizeof(unsigned int) * kD74Count) != 0;
            if (changed || now - g_dmLive.d74dg.lastLogMs >= 2000) {
                g_dmLive.d74dg.hasLast = true;
                std::memcpy(g_dmLive.d74dg.lastLog, g_dmLive.d74dg.w, sizeof(unsigned int) * kD74Count);
                g_dmLive.d74dg.lastLogMs = now;
                const int dstNow = static_cast<int>(LowHigh32(g_dmLive.ar, 4));
                const bool arHas = g_dmLive.ar.size() >= 6;
                char buf[300];
                std::snprintf(buf, sizeof(buf),
                              "[D74] D70=%04X D71=%04X D72=%04X D73=%04X D74=%04X D75=%04X | A322=%04X 距离=%d(%.1f)",
                              g_dmLive.d74dg.w[0], g_dmLive.d74dg.w[1], g_dmLive.d74dg.w[2], g_dmLive.d74dg.w[3],
                              g_dmLive.d74dg.w[4], g_dmLive.d74dg.w[5],
                              arHas ? g_dmLive.ar[4] : 0u, dstNow, static_cast<double>(PulseToCoord(dstNow)));
                Logger::SerialLog().Info(buf);
            }
        } else {
            g_dmLive.d74dg.ok = false;
        }
    }

    // 这一轮（三帧）到此结束，下一次读至少等 1 秒（见上面的 kArReadEveryMs）。
    g_dmLive.win.lastRoundMs = util::NowMs();

    const bool arOkNow = r1.ok && r2.ok;
    if (arOkNow) {
        if (g_dmLive.arFailN != 0)
            Logger::SerialLog().Info("[AR] read recovered after " +
                                     std::to_string(g_dmLive.arFailN) + " failed round(s)");
        g_dmLive.arFailN = 0;
        if (!g_dmLive.arOk) {
            g_dmLive.arOk = true;
            Logger::SerialLog().Info("[AR] live position available (A276 / A322)");
        }
        LogArPositionIfNeeded(now);
    } else {
        ++g_dmLive.arFailN;
        if (now - g_dmLive.lastArErrMs >= 1000) {
            g_dmLive.lastArErrMs = now;
            Logger::SerialLog().Warn("[AR] read failed (" + std::to_string(g_dmLive.arFailN) +
                                     " round(s) consecutive): A276=" + ArFailText(r1) +
                                     "; A322=" + ArFailText(r2));
        }
        if (g_dmLive.arFailN >= 3 && g_dmLive.arOk) {
            g_dmLive.arOk = false;
            g_dmLive.ar.assign(kArTotalWords, 0u);
            g_dmLive.arHasLast = false;
            g_dmLive.lastArLogMs = 0;
            Logger::SerialLog().Error("[AR] live position lost (" +
                                      std::to_string(g_dmLive.arFailN) +
                                      " consecutive failures) - UI shows '--' until it reads again");
        }
    }

    // ---- [临时探针 2：kDiagStuckProbe] 只读，命中一次即只补一枪，排查完整段删除 ----
    // 命中条件：旋转已经转到位（≠0）、高度和距离都还是 0，且三轴一起连续 60 秒没有任何变化。
    // 这时补读 A444（旋转停止异常码）、A438（距离停止异常码）、A100~A107（异常履历 8 条），
    //   原始帧：@00FA0000000000101B301BC00000107*（A444 1 字）
    //           @00FA0000000000101B301B600000172*（A438 1 字）
    //           @00FA0000000000101B300640000080C*（A100~A107 8 字）
    if (kDiagStuckProbe && arOkNow && g_dmLive.ar.size() == kArTotalWords) {
        const int rot = static_cast<int>(LowHigh32(g_dmLive.ar, 0));
        const int hgt = static_cast<int>(LowHigh32(g_dmLive.ar, 2));
        const int dst = static_cast<int>(LowHigh32(g_dmLive.ar, 4));
        if (rot != g_dmLive.probe.prevRot || hgt != g_dmLive.probe.prevHgt ||
            dst != g_dmLive.probe.prevDst) {
            g_dmLive.probe.prevRot = rot;
            g_dmLive.probe.prevHgt = hgt;
            g_dmLive.probe.prevDst = dst;
            g_dmLive.probe.lastChangeMs = now;
        } else if (!g_dmLive.probe.done && rot != 0 && hgt == 0 && dst == 0 &&
                   now - g_dmLive.probe.lastChangeMs >= kDiagStuckHoldMs) {
            g_dmLive.probe.done = true;
            Logger::SerialLog().Warn("[DIAG] stuck: rot=" + ArHex4(static_cast<unsigned>(rot) & 0xFFFFu) +
                                     " hgt=0 dst=0 for " + std::to_string(kDiagStuckHoldMs / 1000) +
                                     " s, probing A444/A438/A100~A107");
            const omron::HostLinkResult p0 = plc_.FinsReadArea("B3", 0x01BC, 1);  // A444
            std::string v0;
            if (p0.ok) { const std::vector<unsigned int> w = plc_.LastWords();
                v0 = w.empty() ? std::string("----") : ArHex4(w[0] & 0xFFFFu); }
            else v0 = "FAIL:" + ArFailText(p0);
            const omron::HostLinkResult p1 = plc_.FinsReadArea("B3", 0x01B6, 1);  // A438
            std::string v1;
            if (p1.ok) { const std::vector<unsigned int> w = plc_.LastWords();
                v1 = w.empty() ? std::string("----") : ArHex4(w[0] & 0xFFFFu); }
            else v1 = "FAIL:" + ArFailText(p1);
            const omron::HostLinkResult p2 = plc_.FinsReadArea("B3", 0x0064, 8);  // A100~A107
            std::string v2;
            if (p2.ok) {
                const std::vector<unsigned int> w = plc_.LastWords();
                for (size_t i = 0; i < w.size(); ++i) v2 += (i ? " " : "") + ArHex4(w[i] & 0xFFFFu);
            } else v2 = "FAIL:" + ArFailText(p2);
            Logger::SerialLog().Warn("[DIAG] A444(rot stop code)=" + v0 + " A438(dist stop code)=" + v1 +
                                     " A100~A107=" + (v2.empty() ? std::string("----") : v2));
        }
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
        sim_.Build(out);
        out.arFrameText = "SIM: no AR frame sent";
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
    // ---- PLC 上电就绪握手 ----
    // CP1H 上电要做单元识别 / IO 存储器清除 / 自诊断 / 程序恢复（手册 2-4-4），
    // 现场实测约 59 秒。这段期间发帧只会拿到半截应答（34 字符 / 一屏 '?'），
    // 所以先握手再读：界面显示"PLC 启动中"，不弹故障、不记通信中断、不刷屏。
    if (plcReady && !plcReadied_) {
        const long long nowP = util::NowMs();
        if (plcProbeStartMs_ == 0) {
            plcProbeStartMs_ = nowP;
            Logger::SerialLog().Info("PLC 启动中：开始就绪探测（读 D0000 1 字，间隔 300 ms，上限 90 s）");
        }
        if (nowP - lastProbeMs_ >= kPlcReadyProbeGapMs) {
            lastProbeMs_ = nowP;
            // 三条同时满足才算就绪：'@' 开头、前缀 @00FA0040（结束码 0000）、长度正确且 FCS 通过。
            // ParseFinsResponse 已经把这三条都校验过，pr.ok 就是结论；失败不改帧，只重发。
            const omron::HostLinkResult pr = plc_.ReadDM(0, 1);
            if (pr.ok) {
                plcReadied_ = true;
                plcReadyTimeoutLogged_ = false;
                Logger::SerialLog().Info("PLC ready after " +
                                         std::to_string((nowP - plcProbeStartMs_) / 1000) + " s");
            }
        }
        if (!plcReadied_) {
            out.plcOk = false;
            out.plcStarting = true;
            out.plcStartSec = static_cast<int>((util::NowMs() - plcProbeStartMs_) / 1000);
            out.plcEndCode = "----";
            out.plcMessage = "PLC 启动中（" + std::to_string(out.plcStartSec) + " s）";
            out.arFrameText = "PLC 启动中，未发送 AR 帧";
            out.valid = false;
            out.error.clear();
            if (out.plcStartSec >= static_cast<int>(kPlcReadyMaxMs / 1000) && !plcReadyTimeoutLogged_) {
                plcReadyTimeoutLogged_ = true;
                Logger::SerialLog().Error("PLC 启动超过 " + std::to_string(kPlcReadyMaxMs / 1000) +
                                          " s 仍未就绪（继续每 300 ms 探一次：查 PLC 运行开关 / COM2 电缆）");
            }
            return false;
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
        if (!r.ok) {
            // 连续三次读失败：多半是 PLC 断电/重启，回到"启动中"重新握手，不刷通信中断。
            if (++plcReadFailN_ >= 3 && plcReadied_) {
                plcReadied_ = false;
                plcProbeStartMs_ = 0;
                plcReadyTimeoutLogged_ = false;
                Logger::SerialLog().Warn("PLC 主读连续失败 " + std::to_string(plcReadFailN_) +
                                         " 次：回到上电就绪握手");
            }
        } else {
            plcReadFailN_ = 0;
            if (!arBootReadDone_) {
                // 开机就绪后读一次当前位置，界面一进来就有数；之后只在需要时读。
                arBootReadDone_ = true;
                g_dmLive.win.oneShot = true;
            }
        }
    }

    // 主块读完、A 块已拷贝后，再补读扩展块（E/D/B/G）；不覆盖 out.plcWords。
    // 主块失败时 AR 也不可能刷新：直接作废，别拿上一轮的坐标冒充实时值。
    if (out.plcOk) {
        // 主块第 25 字（DM0018 限位到位字）随主读一起进来，关窗判据要用它，不再单独读一次。
        PollDmExtensions(out.plcWords[W_LIMIT_STATUS]);
    } else {
        g_dmLive.ar.assign(kArTotalWords, 0u);
        g_dmLive.arOk = false;
        g_dmLive.arFailN = 0;
        g_dmLive.arHasLast = false;
    }

    // AR 区实时位置（旋转 / 高度 / 距离），低字在前拼 32 位有符号。
    // arOk 由 PollDmExtensions 维护：两帧读成都成功才为 true，连续失败 3 轮即置 false。
    if (out.plcOk && g_dmLive.arOk && g_dmLive.ar.size() == kArTotalWords) {
        out.arRot = static_cast<int>(LowHigh32(g_dmLive.ar, 0));
        out.arHeight = static_cast<int>(LowHigh32(g_dmLive.ar, 2));
        out.arDist = static_cast<int>(LowHigh32(g_dmLive.ar, 4));
        out.arOk = true;
    }
    // 原始报文每轮都带上（成功/失败都带），界面据此判断"到底读到什么"。
    out.arFrameText = g_dmLive.arFrameText.empty() ? "no AR frame read yet" : g_dmLive.arFrameText;

    // ---- D70~D77 诊断块（只在 AR 窗口期读到）带进快照，定位页显示 D74、日志已单独打印 ----
    if (g_dmLive.d74dg.ok) {
        for (size_t i = 0; i < kD74Count; ++i) out.diagD[i] = g_dmLive.d74dg.w[i];
        out.dm0074 = g_dmLive.d74dg.w[4];
        out.dm0075 = g_dmLive.d74dg.w[5];
        out.diagDOk = true;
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
        // 取位走 plc::DigitIsOne（全工程唯一实现），不再在这里写 %10。
        out.out1 = DigitIsOne(out.statusOutRaw, 1);   // 个位 = 101.04 风机
        out.out2 = DigitIsOne(out.statusOutRaw, 2);   // 十位 = 101.05 点火
        out.out3 = DigitIsOne(out.statusOutRaw, 3);   // 百位 = 101.06 循环油门
        // 到位判据只保留一份实现：business\detect_flow.cpp 的 LimitDigitIsOne()
        // 直接吃 statusLimitRaw，这里不再重复取位，免得改一处漏一处。

        if (out.channels.count("t1")) out.t1 = out.channels["t1"];
        if (out.channels.count("t2")) out.t2 = out.channels["t2"];
    }
    // 判到位那一拍核对 D74 目标脉冲与 A322 实到距离：只在 D0024 某一位 0→1 那一拍打一条 Warn。
    if (out.plcOk) CheckArrivalAgainstD74(out);

    // 常驻轮询自动落盘，不需要用 --dm-map 手工跑。
    WriteDmLiveRow(out);
    // 快照有效与否只看 COM2。
    out.valid = out.plcOk;
    return out.valid;
}

// 判到位那一拍（D0024 的某一位 0→1）核对 D74（PLS2 目标脉冲）与 A322（实到距离）：
// 目标 68E2（26850）、实到 6668（26216）、差 027A（634），一条 Warn 就够现场定性。
// 阈值 100 脉冲；差 ≤ 阈值不打（正常收尾的那点余差不算故障）。
// 取位口径（与 detect_flow.cpp 的 LimitDigitIsOne 同一份实现依据，旧工程 Form1D.Timer1_Tick）：
//   DM0018（plcWords[24]）当 4 位十进制串看，Mid(str,3,1)=十位 → WEI1 → 温度；
//                                Mid(str,2,1)=百位 → WEI2 → 热流；
//                                Mid(str,1,1)=千位 → WEI3 → 样品；
//   个位（第 4 位）旧工程不取。别写成“百位温度/十位热流/个位样品”，那是错的。
void FuelDevice::CheckArrivalAgainstD74(DeviceSnapshot& out) {
    constexpr long long kD74GapWarn = 100;
    const unsigned int cur = out.statusLimitRaw;
    const unsigned int prev = g_dmLive.lastLimitRaw;
    g_dmLive.lastLimitRaw = cur;
    if (prev == cur) return;
    // 取位只走 DigitIsOne（同一份实现，与 detect_flow 的 LimitDigitIsOne 口径一致）：
    // 十位 = 温度、百位 = 热流、千位 = 样品，个位旧工程不取。
    const bool tOn = DigitIsOne(cur, 2) && !DigitIsOne(prev, 2);
    const bool hOn = DigitIsOne(cur, 3) && !DigitIsOne(prev, 3);
    const bool sOn = DigitIsOne(cur, 4) && !DigitIsOne(prev, 4);
    if (!tOn && !hOn && !sOn) return;
    if (!g_dmLive.d74dg.ok || !g_dmLive.arOk) return;
    const unsigned int tgtLo = g_dmLive.d74dg.w[4];     // D74 低字
    const unsigned int tgtHi = g_dmLive.d74dg.w[5];     // D75（应为 0000）
    const long long tgt = tgtHi == 0u ? static_cast<long long>(tgtLo)
                                      : static_cast<long long>((static_cast<unsigned long long>(tgtHi) << 16) | tgtLo);
    const long long actual = static_cast<long long>(LowHigh32(g_dmLive.ar, 4));   // A322/A323
    const long long gap = tgt >= actual ? tgt - actual : actual - tgt;
    if (tgt == 0 || gap <= kD74GapWarn) return;
    const char* who = tOn ? "温度位" : (hOn ? "热流位" : "样品位");
    char buf[400];
    std::snprintf(buf, sizeof(buf),
                  "[D74] 判到位（%s）但脉冲目标 %04X(%lld) 与实到 A322=%04X(%lld) 差 %04X(%lld)",
                  who, tgtLo, tgt, g_dmLive.ar[4], actual,
                  static_cast<unsigned>(gap & 0xFFFFu), gap);
    Logger::SerialLog().Warn(buf);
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
        sim_.OnLimitWrite(addr, words, plcCfg_.encoding);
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
    if (!plcReadied_) {
        // 上电初始化没完成时写帧同样会掉进半截应答的坑，而且写不能重发，所以直接拒。
        out.message = "PLC 启动中（上电初始化未完成），指令未下发；等界面提示 PLC 已就绪后再按";
        out.endCode = "----";
        Logger::SerialLog().Warn("PLC write blocked: " + out.message);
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
    // 定位/回原点指令下发成功 -> 打开 A 区当前位置的按需读窗口（0096/0097/0098/001F）。
    // 只在这四条成功后开，别的地方不开。关窗判据在 PollDmExtensions 里（全工程只此一处）：
    // 到位后等 6 s + 位置停 3 s、180 秒安全网。
    if (!kReadDisabledForProbe && r.ok && (addr == 0x0096u || addr == 0x0097u || addr == 0x0098u || addr == 0x001Fu)) {
        g_dmLive.win.on = true;
        g_dmLive.win.startMs = util::NowMs();
        g_dmLive.win.lastRoundMs = 0;      // 立刻读第一条
        // 本窗口看哪一位到位标志：096 温度(十位) / 097 热流(百位) / 098 样品(千位) / 001F 无位(0)
        g_dmLive.win.limitKind = (addr == 0x0096u) ? 1 : ((addr == 0x0097u) ? 2 : ((addr == 0x0098u) ? 3 : 0));
        g_dmLive.win.arrivedMs = 0;
        g_dmLive.win.hasPos = false;
        g_dmLive.win.lastMoveMs = 0;
        g_dmLive.probe.prevRot = 0; g_dmLive.probe.prevHgt = 0; g_dmLive.probe.prevDst = 0;  // [临时探针]
        g_dmLive.probe.lastChangeMs = 0; g_dmLive.probe.done = false;                 // [临时探针]
        const char* kindText = (g_dmLive.win.limitKind == 1) ? "温度位"
                             : ((g_dmLive.win.limitKind == 2) ? "热流位"
                             : ((g_dmLive.win.limitKind == 3) ? "样品位" : "回原点（没有到位位）"));
        Logger::SerialLog().Info("[AR] watch start after D" +
                                 omron::FormatAddress(addr, plcCfg_.encoding) + " write ok（等 " +
                                 kindText + " 后 " + std::to_string(kArSettleHoldMs / 1000) +
                                 " s、位置停 " + std::to_string(kArStillMs / 1000) + " s 关窗）");
    }
    // 失败日志只看 r.ok：早先这里写成 else，只要写的不是那四个地址（006E 坐标批、
    // 0014/0015/0016 供气/点火/喷油）就一律记 ERROR，成功也会打出
    // "PLC write FAILED: ok (wrote N words)" 这种自相矛盾的行（2026-12-18 真机日志里 11 条）。
    if (!r.ok)
        Logger::SerialLog().Error("PLC write FAILED: " + r.message + " tx=" + util::frameToText(r.tx));
    return out;
}

PlcOpResult FuelDevice::ReadRegisters(unsigned int addr, unsigned int count) {
    std::lock_guard<std::mutex> lk(mu_);
    PlcOpResult out;
    // [排查期 2026-12-16] 双保险：这条"任意地址读"的唯一调用者是
    // command_router.cpp 的写后回读（已由 kVerifyAfterWrite=false 关掉；全工程无其它调用者），
    // 这里再挡一道，即使将来把回读接回来也发不出帧。
    if (kReadDisabledForProbe) {
        out.ok = false;
        out.message = "读寄存器已临时屏蔽（排查期只保留 50 字主读）";
        return out;
    }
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

// A 区当前位置的开关（在设备线程上执行，只改状态、不碰串口）。
// 真正的读在 PollDmExtensions 里：窗口开着或无一次单读时才发帧，
// 而且一帧完全结束后再等 1 秒（kArReadEveryMs）才发下一帧。
PlcOpResult FuelDevice::ArReadCommand(const std::string& mode) {
    PlcOpResult out;
    const long long now = util::NowMs();
    // [排查期] 除 50 字主读外一律不读：AR 窗口/单读一律不受理，界面点"读当前位置"直接得到这句提示。
    if (kReadDisabledForProbe && mode != "stop") {
        out.ok = false;
        out.message = "A 区读已临时屏蔽（排查期只保留 50 字主读）";
        return out;
    }
    if (mode == "start") {
        g_dmLive.win.on = true;
        g_dmLive.win.startMs = now;
        g_dmLive.win.lastRoundMs = 0;      // 立刻读第一条
        // 手动开窗没有"指令下发"，也没有到位位：kind 0 从开窗就按到位算，
        // 位置停 3 秒（且已等够 6 秒）就关；要看更久用「刷新」再点，或流程下发时自动开。
        g_dmLive.win.limitKind = 0;
        g_dmLive.win.arrivedMs = 0;
        g_dmLive.win.hasPos = false;
        g_dmLive.win.lastMoveMs = 0;
        g_dmLive.probe.prevRot = 0; g_dmLive.probe.prevHgt = 0; g_dmLive.probe.prevDst = 0;  // [临时探针]
        g_dmLive.probe.lastChangeMs = 0; g_dmLive.probe.done = false;                 // [临时探针]
        out.ok = true;
        out.message = "AR 按需读已开启（1 秒一帧，位置停 3 秒即关，最长 " +
                      std::to_string(kArWatchMaxMs / 1000) + " s）";
        Logger::SerialLog().Info("[AR] watch start（按需读窗口开启）");
        return out;
    }
    if (mode == "stop") {
        g_dmLive.win.on = false;
        g_dmLive.win.oneShot = false;      // 停止时连没执行的一次性读一起作废，停了就不再发 AR 帧
        out.ok = true;
        out.message = "AR 按需读已停止";
        // [排查期] 窗口从来没开过（start/once 一律被拒），这行"窗口关闭"日志会误导人，屏蔽掉。
        if (!kReadDisabledForProbe)
            Logger::SerialLog().Info("[AR] watch stop（按需读窗口关闭）");
        return out;
    }
    if (mode == "once") {
        g_dmLive.win.oneShot = true;
        out.ok = true;
        out.message = "AR 单次读已排队";
        Logger::SerialLog().Info("[AR] one-shot read queued");
        return out;
    }
    out.message = "未知的 ar_read mode \"" + mode + "\"（只认 once / start / stop）";
    Logger::SerialLog().Warn("AR read rejected: " + out.message);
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
