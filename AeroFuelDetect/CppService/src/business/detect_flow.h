#pragma once
// Acquisition + test-session business flow.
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
    long long timestamp = 0;
    long long elapsedMs = 0;
    int testMinutes = 0;
    long long remainingMs = 0;
    bool running = false;
    double t1 = 0.0, t2 = 0.0, pressure = 0.0, temperature = 0.0, flow = 0.0;
    std::map<std::string, double> channels;
    std::vector<std::string> invalidChannels;
    bool alarm = false;
    std::string alarmInfo;
    bool plcOk = false;
    std::string plcEndCode, plcMessage, rawFrame, regText, seqText;
    bool modbusOk = false;
    jsonx::Value modbus;
    unsigned int statusLimitRaw = 0, statusOutRaw = 0;
    bool ackTemp = false, ackHeat = false, ackSample = false;
    bool out1 = false, out2 = false, out3 = false;
    std::string ToJson() const;
};

bool LimitDigitIsOne(unsigned int raw, int posFromLeft);

class DetectFlow {
public:
    using DataCb = std::function<void(const DetectData&)>;
    using LogCb = std::function<void(const std::string&)>;
    using StatusCb = std::function<void(const DetectData&)>;
    DetectFlow() = default;
    ~DetectFlow();
    bool Init(device::FuelDevice* dev, const jsonx::Value& cfg, std::string& err);
    bool AcquireStart();
    void AcquireStop();
    void StartTest(const std::string& tag = std::string());
    void SetTestMinutes(int m) { testMinutes_ = m; }
    void StopTest();
    void Reset();
    bool TestRunning() const { return testActive_.load(); }
    DetectData LastData() const;
    std::string SessionCsvPath() const;
    std::string ContinuousCsvPath() const;
    void SetIni(const std::map<std::string, std::string>* ini) {
        // Ini is loaded before acquisition starts; keep an owned snapshot so later
        // CoreEngine INI reloads never invalidate a pointer used by the sampler.
        std::lock_guard<std::mutex> lk(mu_);
        iniSnapshot_ = ini ? *ini : std::map<std::string, std::string>{};
        ini_ = &iniSnapshot_;
    }
    void SetReportMinDelta(double c) { std::lock_guard<std::mutex> lk(mu_); reportMinDeltaC_ = c; }
    void SetReportStage(int stage) { std::lock_guard<std::mutex> lk(mu_); reportStage_ = stage; }
    void AnnotateModbus(device::DeviceSnapshot& snap) const;
    int ReportStage() const { std::lock_guard<std::mutex> lk(mu_); return reportStage_; }
    std::string StartReportCsv(const std::string& tag = std::string());
    std::string StopReportCsv();
    bool ReportActive() const { std::lock_guard<std::mutex> lk(mu_); return reportOn_; }
    std::string ReportCsvPath() const { std::lock_guard<std::mutex> lk(mu_); return reportPath_; }
    void SetDataCallback(DataCb cb) { dataCb_ = std::move(cb); }
    void SetLogCallback(LogCb cb) { logCb_ = std::move(cb); }
    void SetStatusCallback(StatusCb cb) { statusCb_ = std::move(cb); }
    void SetModbus(device::ModbusHub* hub) { modbus_ = hub; }
    void SetBus(device::DevBus* bus) { bus_ = bus; }
    bool SampleOnce(DetectData& out);

private:
    void Loop();
    std::atomic<int> testMinutes_{5};
    void BuildData(const device::DeviceSnapshot& s, DetectData& out);
    void MergeModbus(DetectData& out);
    void EvaluateAlarm(DetectData& out);
    void EmitLog(const std::string& text);
    static std::string FormatDouble(double v, int decimals);
    void EnsureContinuousCsv();
    static std::string TodayTag();
    static bool LooksOpenCircuit(double v);
    device::FuelDevice* dev_ = nullptr;
    device::DevBus* bus_ = nullptr;
    device::ModbusHub* modbus_ = nullptr;
    jsonx::Value cfg_;
    int intervalMs_ = 500;
    std::string dataDir_ = "data";
    double alarmPressureMax_ = 1e9, alarmPressureMin_ = -1e9, alarmTempMax_ = 1e9, alarmFlowMax_ = 1e9;
    bool alarmEnabled_ = true, alarmSkipUncalibrated_ = true, t1FromPt100_ = false;
    long long maxCsvBytes_ = 50LL * 1024 * 1024;
    std::string dayTag_;
    std::thread thread_;
    std::atomic<bool> acquire_{false}, testActive_{false};
    mutable std::mutex mu_;
    DetectData last_;
    std::atomic<long long> testStartMs_{0};
    long long idx_ = 0;
    storage::CsvWriter continuous_, session_;
    std::string sessionPath_;
    std::map<std::string, std::string> iniSnapshot_;
    const std::map<std::string, std::string>* ini_ = nullptr;
    bool reportOn_ = false;
    std::string reportPath_;
    long long reportIdx_ = 0;
    int reportStage_ = 0;
    double reportMinDeltaC_ = 1.0;
    std::string repPressCh_ = "pressure", repTempCh_ = "pt1", repFlowCh_ = "flow";
    DataCb dataCb_;
    LogCb logCb_;
    StatusCb statusCb_;
    bool lastAlarm_ = false;
    int plcFailStreak_ = 0;
    long long lastPlcFailLogMs_ = 0;
};
