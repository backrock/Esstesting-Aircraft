#pragma once
// ============================================================================
// 设备层：欧姆龙 CP1H（Host Link，COM2）—— 只管 PLC，不碰 COM1
// ----------------------------------------------------------------------------
// 职责：把"一条 DM 字读/写"和"一块 50 字的 PLC 快照"变成结构化数据。
// COM1（RS485 模拟量/仪表总线）已经独立成 device/analog_service.h，
// 本文件既不持有它、也不驱动它，改 COM1 不需要动这里任何一行。
// 不负责：排队调度（那是 DevBus 的事）、业务判断（那是 command_router 的事）。
//
// 关键约定：
//   - PlcWordIndex 是"这一帧 50 字里的偏移"，不是 PLC 地址。
//     例如 W_LIMIT_STATUS = 24 表示 plcWords[24]，对应帧地址 DM0018（五十字块 0000~0032 的十六进制写法）。
//     旧工程 strIncoming2B[i] 的下标也是同一个数，两边一一对应。
//   - 状态字（到位/供气/点火/喷油）与读数取自同一帧，保证"看到的状态"
//     与"同一时刻的读数"是同一拍的数据。
//   - 仿真模式（simulate_）与真实模式共用同一套上层接口，
//     仿真端会延迟 1.5s 模拟 PLC 的到位回执，方便无硬件时跑流程。
// ============================================================================
// Device layer: Omron CP1H (Host Link, COM2) + ADAM analog input modules (Modbus RTU, COM1).
// Any number of analog modules can share one serial port; channels are mapped to
// engineering values through an explicit two-point calibration in service.json.
#include <string>
#include <vector>
#include <map>
#include <mutex>
#include "hostlink.h"
#include "action_table.h"
#include "fuel_simulator.h"
#include "../device_module.h"
#include "util/json_min.h"

namespace plc {

// One FA frame reads DM0000..DM0049 (50 words, 227-char response), exactly the
// constant in AForm4.cs. The enum is the block offset, not the PLC address:
//   W_LIMIT_STATUS = 24 means plcWords[24], i.e. the 25th word in this block,
// which is frame address DM0018 (hex, within the 50-word block 0000..0032).
enum PlcWordIndex : unsigned int {
    W_T1 = 0,              // 旧 LabelT1，x0.1 ℃
    W_T2 = 1,              // 旧 LabelT2，x0.1 ℃
    W_T3 = 2,              // 旧 LabelT3，x0.1 ℃
    W_T4 = 3,              // 旧 LabelT4，x0.1 ℃
    W_T5 = 4,              // 旧 LabelT5，x0.1 ℃
    W_T6 = 5,              // 旧 LabelT6，x0.1 ℃
    W_T7 = 6,              // 旧 LabelT7，x0.1 ℃
    W_T8 = 7,              // 旧 LabelT8，x0.1 ℃（与 T1..T7 一致；原工程 x0.00001 已废弃）
    W_T9 = 8,              // 旧 LabelT9，x0.1 ℃
    W_T10 = 9,             // 旧 LabelT10 / TextBox8，x0.1，报告里作液体流量

    // 进水 / 出水温度：偏移 12 / 14（D000C / D000E），旧工程 LabelDT12 / LabelDT14，x0.01 ℃。
    // 现场实测 DM12=2221 -> 22.21 ℃、DM14=2212 -> 22.12 ℃（现场联调记录）。照旧工程取这两路。
    W_WATER_IN = 12,
    W_WATER_OUT = 14,
    // 偏移 16（DM0010，帧地址）：旧工程 Form1D 的 LabelDT16 直接显示这一字，x0.01 ℃ 取液温
    // （与进水/出水同口径；PDF 把它写成状态加权字 3，待现场温度计定标）。
    W_LIQUID = 16,
    W_RS1 = 17,            // 旧 LabelRS1，热流/冷却水相关原始值
    W_TA2 = 19,             // 旧 LabelTA2，温度校准页原始值

    W_LIMIT_STATUS = 24,   // 旧 strIncoming2B[24]，限位到位字 = 帧地址 DM0018
    W_OUT_STATUS = 26,     // 旧 strIncoming2B[26]，供气/点火/喷油回读字 = 帧地址 DM001A

    // 其余偏移旧工程没有解释，但整块 50 字原样保存，读到什么就是什么。
    W_COUNT = 50
};

// ---- D70~D77 诊断块（不在 50 字主读窗口里，只在 A 区窗口开着时按需读）----
// D74 = PLS2 装载的脉冲目标值（低字，D75 应为 0000），D70~D73 是相邻设定字。
// FINS 字地址按十六进制：D70 → 70 = 0x0046。
static constexpr unsigned int kD74Base = 0x0046;   // 0x46 = 70
static constexpr unsigned int kD74Count = 8;

// 坐标 <-> 真实脉冲：旧工程口径，1 坐标 = 10 脉冲。全工程只此这一对函数，别再写 ×10 / ÷10。
constexpr long long kPulsePerCoord = 10;
long long CoordToPulse(long long coord);       // 坐标 -> 脉冲
long long PulseToCoord(long long pulse);       // 脉冲 -> 坐标

// 8 字坐标批 D006E~D0075 的三个距离字下标（0 基）：字2=温度、字4=热流、字6=样品。
// 界面和 C++ 都引这三个常量，别各写 1/3/5。
constexpr size_t kPosWordTemp = 1;
constexpr size_t kPosWordHeat = 3;
constexpr size_t kPosWordSample = 5;

// 十进制取位 —— 全工程唯一实现。
// DM0018（到位字）、DM001A（输出回读字）都是"4 位十进制加权数"，四路各占一位，
// 必须一位一位地取（旧工程用 Mid(str, n, 1) 取字符），绝不能当二进制位掩码：
// 2222 是四路全"断"，不是 bit1。改这里，所有判到位、判输出的地方一起变。
//   place：1 = 个位、2 = 十位、3 = 百位、4 = 千位；返回该位是否等于 1。
bool DigitIsOne(unsigned int raw, int place);

struct PlcOpResult {
    bool ok = false;
    std::string tx;
    std::string rx;
    std::string endCode;
    std::string message;
    std::vector<unsigned int> words;
};

struct DeviceSnapshot {
    long long ts = 0;
    bool valid = false;
    std::string error;

    double t1 = 0.0;
    double t2 = 0.0;
    std::map<std::string, double> channels;   // engineering values by channel name
    std::map<std::string, int> rawChannels;   // raw register values for traceability

    bool plcOk = false;
    std::string plcTx;
    std::string plcRx;
    std::string plcEndCode;
    std::string plcMessage;
    std::string plcRegText;                   // "D006E=0100 D006F=0200 ..."
    unsigned int plcWords[W_COUNT]{};

    // 状态字直接取同一个 50 字块里的固定下标：
    //   W_LIMIT_STATUS -> 到位状态
    //   W_OUT_STATUS   -> 供气/点火/喷油输出状态
    unsigned int statusOutRaw = 0;
    unsigned int statusLimitRaw = 0;
    bool out1 = false, out2 = false, out3 = false;

    // AR 区实时位置（只读）：低字在前拼成 32 位有符号数。
    //   CX 编号是十进制，FINS 字地址按十六进制：A275→0x0113、A277→0x0115、A322→0x0142。
    //   旋转 A275/A276：±4348 ↔ ±90°
    //   高度 A277/A278：÷10 = 界面坐标（3450 -> 345）
    //   距离 A322/A323：÷10 = 界面坐标（7370 -> 737）
    int arRot = 0;
    int arHeight = 0;
    int arDist = 0;
    bool arOk = false;
    // PLC 上电就绪握手：true = 还在等 PLC 完成上电初始化（现场实测约 59 s）。
    // 这段期间不发 50 字主读、不发扩展读、不发 AR 读，界面显示"PLC 启动中"，
    // 不弹故障、不记通信中断、不刷屏。
    bool plcStarting = false;
    int plcStartSec = 0;
    // 最近一轮 AR 读的原始报文（TX/RX/结束码/字值），定位页与状态监视页直接显示，
    // 现场不用翻串口日志也能核对"到底读到什么"。仿真模式填"仿真模式：未发送 AR 帧"。
    std::string arFrameText;

    // ---- D70~D77 诊断块（只在 AR 窗口期读）----
    // D74 = PLS2 脉冲目标值，D75 应为 0000。运动过程中每个扫描周期都在重写，
    // 跑完保持最后写入值，所以窗口内或事后读到的都是同一个数。
    unsigned int diagD[kD74Count]{};   // D70~D77 原样
    unsigned int dm0074 = 0;           // D74（脉冲目标值，低字）
    unsigned int dm0075 = 0;           // D75（应为 0000）
    bool diagDOk = false;              // 这一轮是否读到
};

class FuelDevice : public module::DeviceModule {
public:
    FuelDevice();

    // module::DeviceModule（Engine 按注册表遍历，不再直接调 FuelDevice 的方法）
    const char* Name() const override { return "plc"; }
    bool LoadConfig(const jsonx::Value& root, std::string& err) override;
    bool Open() override;
    bool Start(std::string& err) override;   // 采集线程由 DevBus 管，这里只是占位
    void Stop() override { Close(); }
    std::string Info() const override;
    std::vector<std::string> ActionNames() const override;

    void Close();
    bool IsOpen() const;

    bool Poll(DeviceSnapshot& out);

    PlcOpResult WriteRegister(unsigned int addr, unsigned int value);
    PlcOpResult WriteRegisters(unsigned int addr, const std::vector<unsigned int>& words);
    PlcOpResult ReadRegisters(unsigned int addr, unsigned int count);

    // 上层（Router/DevBus）只给"动作名 + 参数"，地址、值、帧全由本模块自己决定：
    //   查动作表 -> 校验（Validate）-> 组帧（hostlink）-> 写串口。
    // 以后协议变了只改 hostlink / action_table，不动 Router。
    PlcOpResult Execute(const std::string& action, const std::vector<unsigned int>& args);

    // A 区当前位置（只读）的开关：mode = once（单次）/ start（开窗口）/ stop（关窗口）。
    // 窗口只在 0096/0097/0098/001F 下发成功、开机就绪后、界面点"读当前位置"时打开；
    // 一帧完全结束后再等 1 秒才发下一帧，到位/停止即关，最长 180 s 兜底。
    PlcOpResult ArReadCommand(const std::string& mode);

    bool Simulate() const { return simulate_; }
    bool WriteEnabled() const { return writeEnabled_; }
    const jsonx::Value& RawConfig() const { return raw_; }

    // Diagnostics: opens nothing, prints the frame that would be sent for a write.
    static std::string PreviewFrame(int unit, omron::AddrEncoding enc,
                                    unsigned int addr, const std::vector<unsigned int>& words);

private:
    // 动作合法性/安全性校验的预留钩子：目前只有"字数必须等于动作表"和"坐标 ≤12000"，
    // 以后加规则（超范围、互锁、顺序）都往这里加，Router 不参与判断。
    bool Validate(const ActionSpec& sp, unsigned int addr,
                  const std::vector<unsigned int>& words, std::string& why) const;

    // 主轮询之后的扩展读：G 块量程每 60 s、E/D/B 块每 2 s，供 dm_live csv 落盘用。
    void PollDmExtensions();
    // 判到位那一拍（D0024 某一位 0→1）自动核对 D74 脉冲目标值与 A322 实到距离，
    // 差超过 kD74GapWarn 就写一条 Warn —— 用来抓"没走到位却判到位"。
    void CheckArrivalAgainstD74(DeviceSnapshot& out);
    // Reopens COM2 when it is not open (rate limited). Every write and every poll
    // goes through this, so unplugging / closing the old bench software recovers
    // instead of leaving the process dead until a restart.
    bool EnsurePlcOpen(std::string& err);

    jsonx::Value raw_;
    // 内置动作表（编译期钉死，构造时 LoadDefaults 一次，进程内共用这一份）
    ActionMap table_;
    bool simulate_ = true;
    bool writeEnabled_ = true;
    int sampleIntervalMs_ = 500;
    std::string logDir_ = "logs";
    std::string dataDir_ = "data";

    omron::HostLinkConfig plcCfg_;
    omron::HostLink plc_;

    // COM1（模拟量）不在这里：见 device/analog_service.h。

    long long lastOpenAttemptMs_ = 0;
    std::string lastOpenError_;

    // ---- PLC 上电就绪握手（读 D0000 x1 三次判据：@ 开头 / 前缀 0040 / FCS 通过）----
    bool plcReadied_ = false;          // false = 还没握手成功，主读不发
    long long plcProbeStartMs_ = 0;    // 本轮探测起点（0 = 尚未开始）
    long long lastProbeMs_ = 0;        // 上次探测时刻（间隔 300 ms）
    bool plcReadyTimeoutLogged_ = false;
    int plcReadFailN_ = 0;             // 主读连续失败次数（>=3 认为 PLC 掉电，重新握手）
    bool arBootReadDone_ = false;      // 开机就绪后已读过一次当前位置

    // ---- 仅仿真用：无 PLC 时造一份同构快照 + 模拟定位/回原点的到位回执 ----
    // 实现已拆到 fuel_simulator.h/.cpp（审计 #21）；本类只留一个调用点。
    FuelSimulator sim_;

    std::mutex mu_;
};

} // namespace plc

