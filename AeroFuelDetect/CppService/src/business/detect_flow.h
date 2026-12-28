#pragma once
// ============================================================================
// 采集与试验会话流程（服务端）
// ----------------------------------------------------------------------------
// 两件事：
//   1) 采集循环：每 intervalMs（默认 500ms）取一份快照（PLC + Modbus），
//      合并成 DetectData，通过 dataCb_ 推给上层（WPF 直调 DLL 时同步回调）。
//   2) 试验会话：StartTest/StopTest 只负责标记"试验进行中"与计时起点，
//      真正按秒落表的是 WPF 侧（CoreBridge/ReportService），
//      服务端不再决定"哪些算试验数据"——那份规则在界面流程里。
// 到位判据 LimitDigitIsOne 的口径见函数注释，是 UI"等设备到位"与流程门控的依据。
// ============================================================================
// Acquisition + test-session business flow.
#include <atomic>
#include <functional>
#include <map>
#include <mutex>
#include <string>
#include <thread>
#include <vector>
#include "device/plc/device_bus.h"   // PLC 唯一入口（含 PlcOpResult / DeviceSnapshot 纯数据）
#include "util/json_min.h"

namespace modbus { class ModbusHub; }   // 以太网模块门面：这里只做前置声明，实现头留在 .cpp

struct DetectData {
    long long timestamp = 0;
    long long elapsedMs = 0;
    bool running = false;
    double t1 = 0.0, t2 = 0.0, pressure = 0.0, flow = 0.0;
    std::map<std::string, double> channels;
    std::vector<std::string> invalidChannels;
    bool plcOk = false;
    // PLC 上电就绪握手未完成：true 时 plcOk=false，但这不是通信中断，
    // 界面只显示"PLC 启动中（n s）"，不弹故障、不记通信中断。
    bool plcStarting = false;
    int plcStartSec = 0;
    std::string plcEndCode, plcMessage, rawFrame, regText;
    bool modbusOk = false;
    jsonx::Value modbus;
    unsigned int statusLimitRaw = 0, statusOutRaw = 0;
    bool ackTemp = false, ackHeat = false, ackSample = false;
    bool out1 = false, out2 = false, out3 = false;
    // AR 区实时位置（只读）：旋转 ±4348 ↔ ±90°，高度/距离 ÷10 即界面坐标。
    int arRot = 0, arHeight = 0, arDist = 0;
    bool arOk = false;
    // 最近一轮 AR 读的原始报文（TX/RX/结束码），供定位页与状态监视页按原样显示。
    std::string arFrame;
    // D70~D77 诊断块（只在 AR 窗口期读到）：D74 = PLS2 脉冲目标值，D75 应为 0000。
    // 定位页显示 D74，串口日志单独打印整块。
    unsigned int dm0074 = 0, dm0075 = 0;
    bool diagDOk = false;
    std::vector<unsigned int> diagD;   // D70~D77 原样
    std::string ToJson() const;
};

// 到位判据：DM0018 的每一位，按旧工程 Form1D 的取位口径判断是否等于 1。
// kind：1 = 温度（0096，从右第 3 位）、2 = 热流（0097，第 2 位）、3 = 样品（0098，第 1 位）。
bool LimitDigitIsOne(unsigned int raw, int kind);

class DetectFlow {
public:
    using DataCb = std::function<void(const DetectData&)>;
    using LogCb = std::function<void(const std::string&)>;
    using StatusCb = std::function<void(const DetectData&)>;
    DetectFlow() = default;
    ~DetectFlow();
    bool Init(const jsonx::Value& cfg, std::string& err);
    bool AcquireStart();
    void AcquireStop();
    void StartTest(const std::string& tag = std::string());
    void StopTest();
    void Reset();
    bool TestRunning() const { return testActive_.load(); }
    DetectData LastData() const;
    void SetDataCallback(DataCb cb) { dataCb_ = std::move(cb); }
    void SetLogCallback(LogCb cb) { logCb_ = std::move(cb); }
    void SetStatusCallback(StatusCb cb) { statusCb_ = std::move(cb); }
    void SetModbus(modbus::ModbusHub* hub) { modbus_ = hub; }
    void SetBus(plc::DevBus* bus) { bus_ = bus; }
    bool SampleOnce(DetectData& out);
    // 读接口：把"待取"的样本全部取走并清空（不保留历史，也没有读取位置）。
    // 一帧就是长度 1 的数组，没新帧就是空数组；返回值 false 表示这次没取到。
    bool TakePending(std::vector<DetectData>& out, unsigned& dropped);

private:
    void Loop();
    void BuildData(const plc::DeviceSnapshot& s, DetectData& out);
    void MergeModbus(DetectData& out);
    void EmitLog(const std::string& text);
    static std::string FormatDouble(double v, int decimals);
    plc::DevBus* bus_ = nullptr;     // PLC 唯一入口：本类不持有 FuelDevice，不碰串口
    modbus::ModbusHub* modbus_ = nullptr;
    int intervalMs_ = 500;
    std::thread thread_;
    std::atomic<bool> acquire_{false}, testActive_{false};
    mutable std::mutex mu_;
    DetectData last_;
    // 待取样本：只是一块内存，最多 kPendingCap 条。UI 停了太久就整段作废重来，
    // dropped_ 记录作废条数，下一次取数时随最后一帧一起报出去。
    static constexpr size_t kPendingCap = 64;
    std::vector<DetectData> pending_;
    unsigned dropped_ = 0;
    std::atomic<long long> testStartMs_{0};
    long long idx_ = 0;
    DataCb dataCb_;
    LogCb logCb_;
    StatusCb statusCb_;
    int plcFailStreak_ = 0;
    long long lastPlcFailLogMs_ = 0;
    long long lastAcqLogMs_ = 0;
};
