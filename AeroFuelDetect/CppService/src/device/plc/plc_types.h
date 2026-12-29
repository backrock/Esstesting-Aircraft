#pragma once
// ============================================================================
// PLC 数据类型（只放结构体与常量，不放任何行为）
// ----------------------------------------------------------------------------
// 为什么单独一个头：DeviceSnapshot / PlcOpResult 是"设备总线对外交的数据"，
// 业务层（DetectFlow / CommandRouter / CoreEngine）要按值取用，但不该因此把
// fuel_device.h 整份（含 HostLink、动作表、仿真器）拖进编译单元。
// 所以把纯数据类型提到这里：
//   fuel_device.h   —— 真正的设备实现（含帧、表、仿真），只给 device/plc 内部看
//   device_bus.h    —— 设备总线（串口唯一所有者），只 include 本文件
// 上层一律只见 device_bus.h，见不到 FuelDevice 这个类名。
//
// 这里的东西两个铁律：
//   1) 不写函数、不写类、不 include 任何设备实现头；
//   2) 字段名/语义与 PLC 帧一一对应，改字段必须同步协议文档。
// ============================================================================
#include <map>
#include <string>
#include <vector>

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

    // 偏移 12 / 14 / 16（DM000C / DM000E / DM0010）在真机上是**状态加权字 1 / 2 / 3**
    // （I:0.00~0.03 打包，1 / 2 编码；真机实测 08AD=2221、08A4=2212、08AE=2222），不是水温。
    // 按 x0.01 当温度读只会得到 22.21 ℃ 这类假值，所以：
    //   - snapshot 的 channels 不再输出 t_water_in / t_water_out / t_liquid；
    //   - 进水 / 出水温度只认 T8 / T9（DM0007 / DM0008，x0.1，见 W_T8 / W_T9）。
    // 这三个偏移只在模拟器里保留，用来照真机把那几个状态字写进 DM 区。
    W_WATER_IN = 12,
    W_WATER_OUT = 14,
    W_LIQUID = 16,
    W_RS1 = 17,            // 旧 LabelRS1，热流/冷却水相关原始值
    W_TA2 = 19,             // 旧 LabelTA2，温度校准页原始值

    W_LIMIT_STATUS = 24,   // 旧 strIncoming2B[24]，限位到位字 = 帧地址 DM0018
    W_OUT_STATUS = 26,     // 旧 strIncoming2B[26]，供气/点火/喷油回读字 = 帧地址 DM001A

    // 其余偏移旧工程没有解释，但整块 50 字原样保存，读到什么就是什么。
    W_COUNT = 50
};

// 温度通道映射表：名字 ↔ 块内偏移，换算系数统一 0.1。
// 以前在 fuel_device.cpp 里按 t1..t10 手写两遍（channels 一遍、rawChannels 一遍，共 20 行），
// 换接线时容易只改一半；这里一张表走一次循环，两处都从这张表出。
struct TempChannelMap {
    const char* name;   // 快照 channels 里的键名，与 WPF 侧 T1..T9 对应
    unsigned int word;  // 块内偏移（不是 PLC 地址）
};

inline constexpr TempChannelMap kTempChannels[] = {
    { "t1",  W_T1  }, { "t2",  W_T2  }, { "t3",  W_T3  },
    { "t4",  W_T4  }, { "t5",  W_T5  }, { "t6",  W_T6  },
    { "t7",  W_T7  }, { "t8",  W_T8  }, { "t9",  W_T9  },
    { "t10", W_T10 }
};

inline constexpr unsigned int kTempChannelCount = sizeof(kTempChannels) / sizeof(kTempChannels[0]);

// 温度字统一 x0.1 换算（旧工程各 Label 都是 x0.1；原 T8 那套 x0.00001 已废弃）。
inline constexpr double kTempScale = 0.1;

// ---- D70~D77 诊断块（不在 50 字主读窗口里，只在 A 区窗口开着时按需读）----
// D74 = PLS2 装载的脉冲目标值（低字，D75 应为 0000），D70~D73 是相邻设定字。
// FINS 字地址按十六进制：D70 → 70 = 0x0046。
static constexpr unsigned int kD74Base = 0x0046;   // 0x46 = 70
static constexpr unsigned int kD74Count = 8;

// 一次读/写/动作执行的协议层结果（总线原样带回去给上层显示）。
struct PlcOpResult {
    bool ok = false;
    std::string tx;
    std::string rx;
    std::string endCode;
    std::string message;
    std::vector<unsigned int> words;
};

// 一拍 PLC 快照：50 字主读 + 状态字 + A 区位置 + D70~D77 诊断块，全部是"同一拍"的数据。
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

// 十进制取位 —— 全工程唯一实现（实现在 plc_types.cpp，无状态、不碰串口）。
// DM0018（到位字）、DM001A（输出回读字）都是"4 位十进制加权数"，四路各占一位，
// 必须一位一位地取（旧工程用 Mid(str, n, 1) 取字符），绝不能当二进制位掩码：
// 2222 是四路全"断"，不是 bit1。改这里，所有判到位、判输出的地方一起变。
//   place：1 = 个位、2 = 十位、3 = 百位、4 = 千位；返回该位是否等于 1。
bool DigitIsOne(unsigned int raw, int place);

} // namespace plc
