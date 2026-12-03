#pragma once
// Acquisition + test-session business flow.
// Runs one background polling thread, keeps a continuous CSV and one CSV per test
// session, evaluates simple limit alarms and serialises real-time payloads for IPC.
#include <atomic>
#include <functional>
#include <map>
#include <mutex>
#include <string>
#include <thread>
#include <vector>
#include "device/device_bus.h"
#include "device/fuel_device.h"
#include "device/modbus_hub.h"
#include "storage/csv_writer.h"
#include "util/json_min.h"

struct DetectData {
    long long timestamp = 0;        // epoch ms
    long long elapsedMs = 0;        // since test start, 0 when idle
    int testMinutes = 0;            // IniSetting SCANSHUC10: planned run length (minutes)
    long long remainingMs = 0;      // planned length minus elapsed, 0 when idle
    bool running = false;           // test session active
    double t1 = 0.0;
    double t2 = 0.0;
    double pressure = 0.0;
    double temperature = 0.0;       // alias of t1 for legacy clients
    double flow = 0.0;
    std::map<std::string, double> channels;
    std::vector<std::string> invalidChannels;  // 0x8000 / 0x7FFF style open-circuit inputs
    bool alarm = false;
    std::string alarmInfo;
    bool plcOk = false;
    std::string plcEndCode;
    std::string plcMessage;         // 本轮读失败的原因：timeout / FCS mismatch / end code …（只进日志）
    std::string rawFrame;           // last PLC response frame (ASCII)
    std::string regText;            // "D0010=0001 D0011=0002 ..."
    std::string seqText;            // 自动时序已删除，恒为空；字段保留是为了 CSV/快照列不变
    bool modbusOk = false;          // any Ethernet I/O module answering
    jsonx::Value modbus;            // {"enabled":..,"values":{..},"devices":[..]}

    // 回读状态字（只读，供界面提示"已下发但未到位"，不参与任何下发）：
    //   statusLimitRaw = DM0024 原值，ackTemp/ackHeat/ackSample 按旧 Form1D 的字符位判据
    //   statusOutRaw   = DM0026 原值，out1/out2/out3 是 D0014/D0015/D0016 的回读灯
    unsigned int statusLimitRaw = 0;
    unsigned int statusOutRaw = 0;
    bool ackTemp = false;
    bool ackHeat = false;
    bool ackSample = false;
    bool out1 = false, out2 = false, out3 = false;

    std::string ToJson() const;     // real-time payload for the UI snapshot
};

// 旧 Form1D 的回读判据：DM0024 的 4 位十六进制串里第 posFromLeft（1..4，从左数）
// 位是否等于字符 "1"。旧代码用 Mid(Text,3,1)/Mid(2,1)/Mid(1,1) 判断 WEI1..WEI3。
// 公开出来只是为了自检能覆盖它，运行期唯一的调用点是 DetectFlow::BuildData。
bool LimitDigitIsOne(unsigned int raw, int posFromLeft);

class DetectFlow {
public:
    using DataCb = std::function<void(const DetectData&)>;
    using LogCb = std::function<void(const std::string&)>;
    using StatusCb = std::function<void(const DetectData&)>;

    DetectFlow() = default;
    ~DetectFlow();

    bool Init(device::FuelDevice* dev, const jsonx::Value& cfg, std::string& err);

    bool AcquireStart();     // begins the polling thread (service lifetime)
    void AcquireStop();

    void StartTest(const std::string& tag = std::string());   // UI "start test": opens a new session CSV
    // Planned test length from IniSetting.ini SCANSHUC10 (minutes).
    void SetTestMinutes(int m) { testMinutes_ = m; }
    void StopTest();
    void Reset();            // clears counters, no PLC write

    bool TestRunning() const { return testActive_.load(); }
    DetectData LastData() const;
    std::string SessionCsvPath() const;
    std::string ContinuousCsvPath() const;

    // ---- 17(+1)-column report CSV, the file the Excel report pastes into 原始数据 ----
    // Started by the UI "开始试验" button (Core_StartReport) and stopped by
    // "停止" (Core_StopReport). One row per acquisition tick while the test runs.
    // Column 18 carries the old Form1D LabelJILU stage so the report can average
    // per stage (3 / 5 / 7 / 11, skip first 120 ticks) like the old program did.
    void SetIni(const std::map<std::string, std::string>* ini) { ini_ = ini; }
    void SetReportMinDelta(double c) { reportMinDeltaC_ = c; }
    void SetReportStage(int stage) { reportStage_ = stage; }
    // 把以太网模块（192.168.1.11/.12）的工程值贴到快照上，只给报告 CSV 的三列用。
    // 采集循环和 --rpt-csv 命令行都要调，否则命令行出的 CSV 会退回 PLC / ini 口径。
    void AnnotateModbus(device::DeviceSnapshot& snap) const;
    int ReportStage() const { return reportStage_; }
    // tag 非空时文件名带流程名：rpt_TEMP_CAL_20261203_104000.csv。
    // 这样一次测一条、每次一份文件，跑几条不会串到同一个 CSV 里。
    std::string StartReportCsv(const std::string& tag = std::string());  // returns the new file path ("" on failure)
    std::string StopReportCsv();         // returns the file path that was closed
    bool ReportActive() const { return reportOn_; }
    std::string ReportCsvPath() const { return reportPath_; }

    void SetDataCallback(DataCb cb) { dataCb_ = std::move(cb); }
    void SetLogCallback(LogCb cb) { logCb_ = std::move(cb); }
    void SetStatusCallback(StatusCb cb) { statusCb_ = std::move(cb); }

    // Ethernet I/O modules (Modbus TCP). When set, their engineering values
    // override the PLC/simulated pressure, flow and PT100 temperatures.
    void SetModbus(device::ModbusHub* hub) { modbus_ = hub; }

    // 设备线程（DevBus）：设置后每一拍的 PLC 读取都投 POLL 档请求，
    // 采集线程不再直接碰串口。没设置时退回 dev_->Poll（单元测试）。
    void SetBus(device::DevBus* bus) { bus_ = bus; }

    // 2026-12-01: 自动时序删除后，这里不再需要"时序步骤供应器"。seqText 恒为空，
    // CSV 的 seq 列照旧存在（空值），不影响历史文件的列结构。

    // One synchronous sample (used to answer an on-demand runtime-data request).
    bool SampleOnce(DetectData& out);

private:
    void Loop();
    std::atomic<int> testMinutes_{5};
    void BuildData(const device::DeviceSnapshot& s, DetectData& out);
    void MergeModbus(DetectData& out);
    void EvaluateAlarm(DetectData& out);
    void EmitLog(const std::string& text);
    static std::string FormatDouble(double v, int decimals);
    // Opens / rolls the continuous CSV: new file when the day changes or when the
    // current part reaches csv_max_mb. Old files are never deleted automatically —
    // the operator manages them by hand.
    void EnsureContinuousCsv();
    static std::string TodayTag();
    static bool LooksOpenCircuit(double v);

    device::FuelDevice* dev_ = nullptr;
    device::DevBus* bus_ = nullptr;
    device::ModbusHub* modbus_ = nullptr;
    jsonx::Value cfg_;
    int intervalMs_ = 500;
    std::string dataDir_ = "data";
    double alarmPressureMax_ = 1e9;
    double alarmPressureMin_ = -1e9;
    double alarmTempMax_ = 1e9;
    double alarmFlowMax_ = 1e9;
    bool alarmEnabled_ = true;
    // When true the alarm check ignores channels that are not two-point calibrated.
    // A raw 4 mA zero divided by 100 lands exactly on 40 bar and raised a false
    // "pressure high" on site; uncalibrated values must not drive alarms.
    bool alarmSkipUncalibrated_ = true;
    // T1 comes from PLC DM0. The PT100 module used to overwrite it and pushed an
    // open channel (-327.68 C) onto the screen; opt in only if that is really wanted.
    bool t1FromPt100_ = false;
    long long maxCsvBytes_ = 50LL * 1024 * 1024;
    std::string dayTag_;

    std::thread thread_;
    std::atomic<bool> acquire_{false};
    std::atomic<bool> testActive_{false};

    mutable std::mutex mu_;
    DetectData last_;
    long long testStartMs_ = 0;
    long long idx_ = 0;

    storage::CsvWriter continuous_;
    storage::CsvWriter session_;
    std::string sessionPath_;

    // Report CSV state (see StartReportCsv above).
    const std::map<std::string, std::string>* ini_ = nullptr;
    bool reportOn_ = false;
    std::string reportPath_;
    long long reportIdx_ = 0;
    int reportStage_ = 0;
    double reportMinDeltaC_ = 1.0;
    // 报告 CSV 里"流体压力 kPa / 流体温度 ℃ / 流体流量"三列取哪几个以太网模块通道
    // （config report.pressure_channel / temp_channel / flow_channel，改配置即可，不用重编）。
    std::string repPressCh_ = "pressure";
    std::string repTempCh_ = "pt1";
    std::string repFlowCh_ = "flow";

    DataCb dataCb_;
    LogCb logCb_;
    StatusCb statusCb_;
    bool lastAlarm_ = false;

    // PLC 读失败定级（2026-12-02 现场日志）：600 ms 超时 + 50 字长帧会偶发丢一帧，
    // 以前一次失败就报 "PLC communication lost"，报警灯乱闪且日志里没有原因。
    // 现在：单周期失败只记一行原因，连续 3 个周期都失败才报警。
    int plcFailStreak_ = 0;
    long long lastPlcFailLogMs_ = 0;
};

