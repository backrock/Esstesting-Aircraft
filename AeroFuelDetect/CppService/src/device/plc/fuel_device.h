#pragma once
// ============================================================================
// 设备层：欧姆龙 CP1H（Host Link，COM2）—— 只管 PLC，不碰 COM1
// ----------------------------------------------------------------------------
// 职责：把"一条 DM 字读/写"和"一块 50 字的 PLC 快照"变成结构化数据。
// COM1（RS485 模拟量/仪表总线）已经独立成 device/analog_service.h，
// 本文件既不持有它、也不驱动它，改 COM1 不需要动这里任何一行。
// 不负责：排队调度（那是 DevBus 的事）、业务判断（那是 command_router 的事）。
//
// 对外边界（2026-12-28 收敛）：
//   本类是"设备实现"，只给 device/plc 内部与自检工具用。上层（Engine / Router /
//   DetectFlow）一律不 include 这个头，只见 device/plc/plc_types.h（类型）与
//   device/plc/device_bus.h（总线）。加字段先想"要不要给上层看"，要给才进 plc_types.h。
//
// 关键约定：
//   - PlcWordIndex 是"这一帧 50 字里的偏移"，不是 PLC 地址（定义在 plc_types.h）。
//     例如 W_LIMIT_STATUS = 24 表示 plcWords[24]，对应帧地址 DM0018（五十字块 0000~0032 的十六进制写法）。
//     旧工程 strIncoming2B[i] 的下标也是同一个数，两边一一对应。
//   - 状态字（到位/供气/点火/喷油）与读数取自同一帧，保证"看到的状态"
//     与"同一时刻的读数"是同一拍的数据。
//   - 仿真模式（simulate_）与真实模式共用同一套上层接口，
//     仿真端会延迟 1.5s 模拟 PLC 的到位回执，方便无硬件时跑流程。
// ============================================================================
#include <string>
#include <vector>
#include <map>
#include <mutex>
#include "plc_types.h"     // PlcWordIndex / PlcOpResult / DeviceSnapshot：打包给总线的数据类型
#include "hostlink.h"
#include "action_table.h"
#include "fuel_simulator.h"
#include "../device_module.h"
#include "util/json_min.h"

namespace plc {

// 坐标 <-> 真实脉冲：旧工程口径，1 坐标 = 10 脉冲。全工程只此这一对函数，别再写 ×10 / ÷10。
constexpr long long kPulsePerCoord = 10;
long long CoordToPulse(long long coord);       // 坐标 -> 脉冲
long long PulseToCoord(long long pulse);       // 脉冲 -> 坐标

// 8 字坐标批 D006E~D0075 的读取已经不需要下标常量：A 区窗口不再"拿目标比读数"，
// 只看到位标志 + 三轴位置停没停（见 fuel_device.cpp 的"关窗的唯一判据"段）。

// 十进制取位 DigitIsOne 已移到 plc_types.h（上层判到位也要用，实现在 plc_types.cpp），
// 本文件不再声明它：改取位口径只改那一处。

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

    // 动作表只读外借：表归设备模块独有，上层（DevBus/Router）只借来查名字与描述，
    // 不许自己再建第二份（否则改表会有一份不同步）。返回引用在设备存活期间有效。
    const ActionMap& Actions() const { return table_; }

    // Diagnostics: opens nothing, prints the frame that would be sent for a write.
    static std::string PreviewFrame(int unit, omron::AddrEncoding enc,
                                    unsigned int addr, const std::vector<unsigned int>& words);

private:
    // 动作合法性/安全性校验的预留钩子：目前只有"字数必须等于动作表"和"坐标 ≤12000"，
    // 以后加规则（超范围、互锁、顺序）都往这里加，Router 不参与判断。
    bool Validate(const ActionSpec& sp, unsigned int addr,
                  const std::vector<unsigned int>& words, std::string& why) const;

    // 主轮询之后的扩展读：A 区按需读（窗口期 1 秒一帧）、G 块量程每 60 s、E/D/B 块每 2 s。
    // limitStatusWord = 本拍主读里的 DM0018（到位字），关窗判据要用，不再单独读。
    void PollDmExtensions(unsigned int limitStatusWord);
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
