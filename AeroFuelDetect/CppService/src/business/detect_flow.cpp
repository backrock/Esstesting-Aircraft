#include "detect_flow.h"
#include <algorithm>
#include <chrono>
#include <cstdio>
#include <sstream>
#include "report/report_csv.h"
#include "util/fileio.h"
#include "util/logger.h"

using util::Logger;

// 旧 Form1D 的回读判据（Form1D.cs 1156-1201）：把 DM0024 的 4 位十六进制串当字符看，
//   Mid(text,3,1) == "1" -> LabelWEI1（温度校准到位）
//   Mid(text,2,1) == "1" -> LabelWEI2（热流校准到位）
//   Mid(text,1,1) == "1" -> LabelWEI3（样品测试到位）
// 也就是"第 N 个半字节等于 1"，不是 bit0/1/2。这里按同一判据复算，保证界面提示与
// 旧程序的门槛一致。真机用 CX-Programmer 在线监视确认字定义后，再决定是否改成位定义。
bool LimitDigitIsOne(unsigned int raw, int posFromLeft) {
    const int shift = 4 * (4 - posFromLeft);
    return ((raw >> shift) & 0xFu) == 1u;
}

static const char* kCsvHeader =
    "idx,timestamp_ms,local_time,elapsed_ms,run,t1_c,t2_c,pressure,flow,"
    "alarm,alarm_text,plc_ok,plc_end_code,reg_text,seq";

// 连续多少个采集周期读不到 PLC 才升为"通讯丢失"报警。一次失败不算：现场 38400-7E2、
// 一帧 50 字（227 字符回应），偶发单帧超时是正常的。
static constexpr int kPlcAlarmTicks = 3;
// 同一串连续失败里，原因行最多每 5 秒写一次日志，避免 500 ms 一条把日志刷爆。
static constexpr long long kPlcFailLogEveryMs = 5000;

// ---------------------------------------------------------------- DetectData

std::string DetectData::ToJson() const {
    jsonx::Value v = jsonx::Value::MakeObject();
    v.set("timestamp", static_cast<long long>(timestamp));
    v.set("ts", static_cast<long long>(timestamp));
    v.set("elapsed_ms", static_cast<long long>(elapsedMs));
    v.set("test_minutes", static_cast<int>(testMinutes));
    v.set("remaining_ms", static_cast<long long>(remainingMs));
    v.set("run", running);
    v.set("running", running);
    v.set("t1", t1);
    v.set("t2", t2);
    v.set("pressure", pressure);
    v.set("temperature", temperature);
    v.set("flow", flow);
    v.set("isAlarm", alarm);
    v.set("alarm", alarm);
    v.set("alarmInfo", alarmInfo);
    v.set("alarm_text", alarmInfo);
    v.set("plc_ok", plcOk);
    v.set("plc_end_code", plcEndCode);
    v.set("raw_frame", rawFrame);
    v.set("reg_text", regText);
    v.set("seq", seqText);
    v.set("seq_text", seqText);

    // 回读状态字：原始值给现场核对，三个到位灯给界面提示用（只读）。
    v.set("status_limit_raw", static_cast<int>(statusLimitRaw));
    v.set("status_out_raw", static_cast<int>(statusOutRaw));
    v.set("ack_temp", ackTemp);
    v.set("ack_heat", ackHeat);
    v.set("ack_sample", ackSample);
    v.set("out1", out1);
    v.set("out2", out2);
    v.set("out3", out3);

    jsonx::Value ch = jsonx::Value::MakeObject();
    for (const auto& kv : channels) ch.set(kv.first, kv.second);
    v.set("channels", ch);
    jsonx::Value inv = jsonx::Value::MakeArray();
    for (const auto& n : invalidChannels) inv.push(jsonx::Value(n));
    v.set("invalid_channels", inv);
    v.set("modbus_ok", modbusOk);
    if (modbus.isObject()) v.set("modbus", modbus);
    return v.dump(false, true);
}

// ---------------------------------------------------------------- DetectFlow

DetectFlow::~DetectFlow() { AcquireStop(); }

bool DetectFlow::Init(device::FuelDevice* dev, const jsonx::Value& cfg, std::string& err) {
    if (!dev) { err = "null device"; return false; }
    dev_ = dev;
    cfg_ = cfg;
    intervalMs_ = static_cast<int>(cfg.get("sample_interval_ms").asInt(500));
    if (intervalMs_ < 50) intervalMs_ = 50;
    dataDir_ = cfg.get("data_dir").asString("data");

    const jsonx::Value& al = cfg.get("alarm");
    alarmEnabled_ = al.get("enabled").asBool(true);
    alarmPressureMax_ = al.get("pressure_max").asDouble(1e9);
    alarmPressureMin_ = al.get("pressure_min").asDouble(-1e9);
    alarmTempMax_ = al.get("temperature_max").asDouble(1e9);
    alarmFlowMax_ = al.get("flow_max").asDouble(1e9);

    // Continuous acquisition file: one file per day, rolled when the size cap is
    // hit. A full day at 2 rows/s is a few hundred MB, so a fixed single file is
    // not acceptable on site.
    const jsonx::Value& csvCfg = cfg.get("csv");
    if (csvCfg.has("max_mb")) {
        const double mb = csvCfg.get("max_mb").asDouble(50.0);
        maxCsvBytes_ = mb <= 0.0 ? 0 : static_cast<long long>(mb * 1024.0 * 1024.0);
    }

    // T1 固定取 PLC DM0 的热电偶值。以太网模块（modbus_tcp）已改成独立链路，只供
    // 曲线用，不再覆盖 T1，所以旧的 t1_from_pt100 开关作废（配置里留着不读）。
    // 报告 CSV 的三列（流体压力/温度/流量）各自指向哪个模块通道，也从配置读。
    const jsonx::Value& rep = cfg.get("report");
    repPressCh_ = rep.get("pressure_channel").asString("pressure");
    repTempCh_ = rep.get("temp_channel").asString("pt1");
    repFlowCh_ = rep.get("flow_channel").asString("flow");
    EnsureContinuousCsv();

    Logger::Instance().Info("DetectFlow init: interval=" + std::to_string(intervalMs_) + "ms alarm=" +
                            (alarmEnabled_ ? "on" : "off") + " t1_source=plc");
    return true;
}

// 0x8000 (-32768) on a PT100/analog input and 0x7FFF (32767) on a thermocouple word
// are "input open / not wired" markers, not temperatures. Left alone they show up
// as -327.68 C on screen and poison the CSV forever.
bool DetectFlow::LooksOpenCircuit(double v) {
    if (v != v) return true;                 // NaN
    if (v <= -300.0) return true;            // -327.68 / -3276.8 style
    if (v >= 1500.0) return true;             // 3276.7 (0x7FFF * 0.1) and above
    return false;
}

std::string DetectFlow::TodayTag() {
    std::string day = storage::LocalTimeStamp(false).substr(0, 10); // YYYY-MM-DD
    day.erase(std::remove(day.begin(), day.end(), '-'), day.end());
    return day;
}

void DetectFlow::EnsureContinuousCsv() {
    const std::string day = TodayTag();
    // Reopen when: not open, day changed, or the current part reached csv_max_mb.
    if (continuous_.IsOpen() && day == dayTag_ &&
        (maxCsvBytes_ <= 0 || continuous_.BytesWritten() < maxCsvBytes_)) {
        return;
    }
    if (continuous_.IsOpen()) continuous_.Close();

    // Pick the first part of today that still has room: acq_YYYYMMDD.csv,
    // acq_YYYYMMDD_part2.csv, _part3 ... so a restart never appends to a full file.
    int part = 1;
    std::string path;
    for (;;) {
        path = dataDir_ + "\\acq_" + day;
        if (part > 1) path += "_part" + std::to_string(part);
        path += ".csv";
        if (maxCsvBytes_ > 0) {
            // util::FileSizeUtf8, not std::filesystem::file_size: the data dir sits
            // under a Chinese path and the narrow filesystem call reports -1 there.
            const long long sz = util::FileSizeUtf8(path);
            if (sz >= 0 && sz >= maxCsvBytes_) { ++part; continue; }
        }
        break;
    }
    std::string e;
    if (!continuous_.Open(path, kCsvHeader, e)) {
        Logger::Instance().Warn("continuous CSV not opened: " + e);
        return;
    }
    dayTag_ = day;
    Logger::Instance().Info("continuous CSV: " + path);
}

bool DetectFlow::AcquireStart() {
    if (acquire_.load()) return true;
    acquire_ = true;
    thread_ = std::thread(&DetectFlow::Loop, this);
    return true;
}

void DetectFlow::AcquireStop() {
    acquire_ = false;
    if (thread_.joinable() && std::this_thread::get_id() != thread_.get_id())
        thread_.join();
}

// Single sink. core_engine wires logCb_ to CommandRouter::Log, which itself writes
// Logger and the UI ring; doing both here printed every ALARM twice at the same
// millisecond in the on-site log. Only fall back to Logger when no callback is set.
void DetectFlow::EmitLog(const std::string& text) {
    if (logCb_) {
        logCb_(text);
        return;
    }
    Logger::Instance().Info(text);
}

void DetectFlow::EvaluateAlarm(DetectData& out) {
    out.alarm = false;
    out.alarmInfo.clear();
    if (!alarmEnabled_) return;
    std::ostringstream os;
    auto ch = [&](const char* name, double def) {
        auto it = out.channels.find(name);
        return it == out.channels.end() ? def : it->second;
    };
    // A channel is "not usable for limits" when it has no raw span (divide-only,
    // e.g. analog with raw_low==raw_high) or when the input is open. On site the
    // uncalibrated pressure read 4016/100 = 40.16 bar and tripped "pressure high".
    // 报警只看 PLC/串口这条线的通道；以太网模块是独立链路，不参与任何报警判据。
    auto unusable = [&](const char* name) {
        const auto& inv = out.invalidChannels;
        return !inv.empty() &&
               std::find(inv.begin(), inv.end(), std::string(name)) != inv.end();
    };
    const double p = ch("pressure", out.pressure);
    const double t = ch("t1", out.t1);
    const double f = ch("flow", out.flow);
    if (!unusable("pressure")) {
        if (p > alarmPressureMax_) os << "pressure high (" << p << ">" << alarmPressureMax_ << ") ";
        if (p < alarmPressureMin_) os << "pressure low (" << p << "<" << alarmPressureMin_ << ") ";
    }
    if (!unusable("t1") && !LooksOpenCircuit(t)) {
        if (t > alarmTempMax_) os << "temperature high (" << t << ">" << alarmTempMax_ << ") ";
    }
    if (!unusable("flow")) {
        if (f > alarmFlowMax_) os << "flow high (" << f << ">" << alarmFlowMax_ << ") ";
    }
    if (!out.plcOk && plcFailStreak_ >= kPlcAlarmTicks) os << "PLC communication lost ";
    out.alarmInfo = os.str();
    out.alarm = !out.alarmInfo.empty();
}

void DetectFlow::BuildData(const device::DeviceSnapshot& s, DetectData& out) {
    out.timestamp = s.ts;
    out.t1 = s.t1;
    out.t2 = s.t2;
    out.temperature = s.t1;
    out.pressure = s.channels.count("pressure") ? s.channels.at("pressure") : 0.0;
    out.flow = s.channels.count("flow") ? s.channels.at("flow") : 0.0;
    out.channels = s.channels;
    out.plcOk = s.plcOk;
    out.plcEndCode = s.plcEndCode;
    out.plcMessage = s.plcMessage;
    out.rawFrame = s.plcRx;
    out.regText = s.plcRegText;
    out.seqText.clear();   // 自动时序已删除，这一列恒为空（列本身保留，不改 CSV 结构）

    // 回读：只搬运，不解释成动作。DM0024 的三个到位灯按旧程序的字符位判据，
    // DM0026 的三路输出去回读直接取 PLC 已经算好的位。
    out.statusLimitRaw = s.statusLimitRaw;
    out.statusOutRaw = s.statusOutRaw;
    out.ackTemp = LimitDigitIsOne(s.statusLimitRaw, 3);
    out.ackHeat = LimitDigitIsOne(s.statusLimitRaw, 2);
    out.ackSample = LimitDigitIsOne(s.statusLimitRaw, 1);
    out.out1 = s.out1;
    out.out2 = s.out2;
    out.out3 = s.out3;
    out.running = testActive_.load();
    out.elapsedMs = out.running && testStartMs_ > 0 ? (s.ts - testStartMs_) : 0;
    out.testMinutes = testMinutes_.load();
    const long long planned = static_cast<long long>(out.testMinutes) * 60000LL;
    out.remainingMs = out.running ? std::max<long long>(0LL, planned - out.elapsedMs) : 0;
}

void DetectFlow::MergeModbus(DetectData& out) {
    if (!modbus_) return;
    // 以太网模块（192.168.1.11/.12）是独立的一条链路：只走网线，和 COM1/COM2/COM3
    // 那套串口/PLC 逻辑互不相干，只是恰好放在同一个引擎里跑。按现场要求它只供
    // "真实实时数据"（曲线）用——不写 PLC 通道、不参与报警判据、不进连续 CSV、
    // 不进报告 CSV。所以这里只把 modbus 段和在线标志放进快照，不再往 channels /
    // pressure / flow / t1 里合并（以前合并会让拔网线后的旧值冒充实测，也会把
    // 40.16 bar 这种未标定值灌进报警和报告）。
    out.modbus = modbus_->JsonValue();
    out.modbusOk = modbus_->AnyOnline();

    // PLC thermocouple words: 0x7FFF (32767) marks an open probe and used to reach the
    // screen as 3276.7 C. Only temperature-like channels are checked, because a flow
    // reading can legitimately be above the 1500 threshold used here.
    auto isTempName = [](const std::string& n) {
        return n.compare(0, 2, "pt") == 0 || n.compare(0, 1, "t") == 0;
    };
    for (auto& kv : out.channels) {
        if (!isTempName(kv.first) || kv.second == 0.0) continue;
        if (LooksOpenCircuit(kv.second)) {
            kv.second = 0.0;
            out.invalidChannels.push_back(kv.first);
        }
    }
    if (out.t1 != 0.0 && LooksOpenCircuit(out.t1)) {
        out.invalidChannels.push_back("t1");
        out.t1 = 0.0;
        out.temperature = 0.0;
    }
    std::sort(out.invalidChannels.begin(), out.invalidChannels.end());
    out.invalidChannels.erase(std::unique(out.invalidChannels.begin(), out.invalidChannels.end()),
                              out.invalidChannels.end());
}

void DetectFlow::AnnotateModbus(device::DeviceSnapshot& snap) const {
    if (!modbus_) return;
    // 取的是"随断链归零"的缓存值；模块没在线或该通道没数，就保持 NaN，
    // 报告那边会自动退回 PLC 的 DM / ini 的人工值。
    snap.modbusOk = modbus_->AnyOnline();
    double v = 0.0;
    if (modbus_->Get(repPressCh_, v) && !modbus_->IsInvalid(repPressCh_)) snap.modbusPressureBar = v;
    if (modbus_->Get(repTempCh_, v) && !modbus_->IsInvalid(repTempCh_)) snap.modbusTempC = v;
    if (modbus_->Get(repFlowCh_, v) && !modbus_->IsInvalid(repFlowCh_)) snap.modbusFlowLpm = v;
}

bool DetectFlow::SampleOnce(DetectData& out) {
    if (!dev_) return false;
    device::DeviceSnapshot snap;
    if (bus_ && bus_->Running()) {
        // 采集线程只投 POLL 档请求：允许丢旧帧（只留最新），但绝不和写动作抢串口。
        // 被更新的一帧顶掉（superseded）时这一拍直接跳过，不写 CSV、不记告警，
        // 否则会把"帧被更新"误判成"PLC 读失败"。
        device::DevRequest req;
        req.kind = device::ReqKind::Poll;
        req.prio = device::ReqPrio::Poll;
        req.tag = "poll";
        const device::DevResult r = bus_->Submit(req);
        if (r.abandoned) return false;
        snap = r.snap;
        if (!r.ok) {
            snap.plcOk = false;
            snap.plcMessage = r.why.empty() ? "device busy" : r.why;
        }
    } else {
        dev_->Poll(snap);
    }
    AnnotateModbus(snap);

    DetectData data;
    BuildData(snap, data);
    MergeModbus(data);

    // PLC 读失败：先留痕、再去抖，别一帧超时就报"通讯丢失"。
    //   - 单个周期失败：记一行原因（timeout / FCS mismatch / end code / malformed…），
    //     同一串失败里每 5 秒最多记一行；
    //   - 连续 kPlcAlarmTicks 个周期都失败：EvaluateAlarm 才判 PLC communication lost；
    //   - 恢复：记一行，写明连续丢了几个周期。
    // CSV 的 plc_ok 列仍写本周期原始结果，不受去抖影响。
    const std::string plcReason = data.plcMessage.empty() ? std::string("unknown") : data.plcMessage;
    if (!data.plcOk) {
        ++plcFailStreak_;
        if (data.timestamp - lastPlcFailLogMs_ >= kPlcFailLogEveryMs) {
            lastPlcFailLogMs_ = data.timestamp;
            EmitLog("PLC read failed (" + std::to_string(plcFailStreak_) + " tick(s) in a row, will alarm at " +
                    std::to_string(kPlcAlarmTicks) + "): " + plcReason);
        }
    } else if (plcFailStreak_ > 0) {
        EmitLog("PLC read recovered after " + std::to_string(plcFailStreak_) + " failed tick(s)");
        plcFailStreak_ = 0;
    }

    EvaluateAlarm(data);

    if (data.alarm && !lastAlarm_) {
        std::string msg = "ALARM: " + data.alarmInfo;
        if (plcFailStreak_ >= kPlcAlarmTicks)
            msg += "(PLC unreadable for " + std::to_string(plcFailStreak_) + " ticks, last error: " + plcReason +
                   ")";
        EmitLog(msg);
    } else if (!data.alarm && lastAlarm_) {
        EmitLog("alarm cleared");
    }
    lastAlarm_ = data.alarm;

    // CSV rows: one continuous stream plus one per test session.
    std::string reportErr;
    {
        std::lock_guard<std::mutex> lk(mu_);
        ++idx_;
        char idxBuf[32];
        std::snprintf(idxBuf, sizeof(idxBuf), "%lld", static_cast<long long>(idx_));
        std::vector<std::string> row = {
            idxBuf,
            std::to_string(data.timestamp),
            storage::LocalTimeStamp(true),
            std::to_string(data.elapsedMs),
            data.running ? "1" : "0",
            FormatDouble(data.t1, 3),
            FormatDouble(data.t2, 3),
            FormatDouble(data.pressure, 4),
            FormatDouble(data.flow, 3),
            data.alarm ? "1" : "0",
            data.alarmInfo,
            data.plcOk ? "1" : "0",
            data.plcEndCode,
            data.regText,
            data.seqText,
        };
        // Day change or size cap: roll to the next part before appending.
        EnsureContinuousCsv();
        continuous_.WriteRow(row);
        if (testActive_.load() && session_.IsOpen()) session_.WriteRow(row);
        if (reportOn_) {
            static const std::map<std::string, std::string> kNoIni;
            report::RptRow rr =
                report::FromSnapshot(snap, ini_ ? *ini_ : kNoIni, static_cast<int>(reportIdx_),
                                     reportMinDeltaC_);
            rr.stage = reportStage_;
            ++reportIdx_;
            if (!report::Append(reportPath_, rr, reportErr)) reportOn_ = false;
        }
        last_ = data;
    }
    if (!reportErr.empty()) EmitLog("report CSV failed: " + reportErr);

    out = data;
    return true;
}

std::string DetectFlow::FormatDouble(double v, int decimals) {
    char buf[48];
    std::snprintf(buf, sizeof(buf), "%.*f", decimals, v);
    return std::string(buf);
}

void DetectFlow::Loop() {
    while (acquire_.load()) {
        DetectData d;
        if (SampleOnce(d) && dataCb_) dataCb_(d);
        std::this_thread::sleep_for(std::chrono::milliseconds(intervalMs_));
    }
}

void DetectFlow::StartTest(const std::string& tag) {
    if (testActive_.exchange(true)) {
        EmitLog("start test ignored: already running");
        return;
    }
    testStartMs_ = device::NowMs();
    {
        std::lock_guard<std::mutex> lk(mu_);
        idx_ = 0;
    }
    // Per-session CSV, e.g. data/test_TEMP_CAL_2026-11-27_14_30_12.csv
    std::string name = storage::LocalTimeStamp(false); // "YYYY-MM-DD HH:MM:SS"
    for (char& c : name) if (c == ' ' || c == ':') c = '_';
    const std::string prefix = tag.empty() ? std::string() : (tag + "_");
    sessionPath_ = dataDir_ + "\\test_" + prefix + name + ".csv";
    std::string e;
    if (session_.Open(sessionPath_, kCsvHeader, e))
        EmitLog("test session started (" + std::to_string(testMinutes_.load()) + " min, IniSetting SCANSHUC10), CSV: " + sessionPath_);
    else
        EmitLog("test session started but CSV failed: " + e);
    // 报告 CSV 跟会话同时开：一次测试一个 rpt 文件，报告就用这一份。
    StartReportCsv(tag);
}

void DetectFlow::StopTest() {
    if (!testActive_.exchange(false)) return;
    {
        std::lock_guard<std::mutex> lk(mu_);
    }
    if (session_.IsOpen()) {
        EmitLog("test session stopped, rows=" + std::to_string(session_.RowCount()) + " file=" + session_.Path());
        session_.Close();
    } else {
        EmitLog("test session stopped (no CSV was open)");
    }
    // 会话停 → 报告 CSV 一起收，报告就用刚收起的这份。
    StopReportCsv();
}

void DetectFlow::Reset() {
    {
        std::lock_guard<std::mutex> lk(mu_);
        idx_ = 0;
    }
    testStartMs_ = 0;
    EmitLog("reset: counters cleared (no PLC command issued)");
}

DetectData DetectFlow::LastData() const {
    std::lock_guard<std::mutex> lk(mu_);
    return last_;
}

std::string DetectFlow::SessionCsvPath() const { return sessionPath_; }
std::string DetectFlow::ContinuousCsvPath() const { return continuous_.Path(); }

std::string DetectFlow::StartReportCsv(const std::string& tag) {
    {
        std::lock_guard<std::mutex> lk(mu_);
        reportIdx_ = 0;
    }
    reportStage_ = 0;
    // File name only: the drive letter must not be touched by the ':' -> '_' fix.
    std::string stamp = storage::LocalTimeStamp(false);   // "YYYY-MM-DD HH:MM:SS"
    for (char& c : stamp) {
        if (c == ' ' || c == ':') c = '_';
    }
    const std::string prefix = tag.empty() ? std::string() : (tag + "_");
    reportPath_ = dataDir_ + "\\rpt_" + prefix + stamp + ".csv";

    // Rewrite the header every time so a rerun never appends to the old file.
    FILE* fp = util::FopenUtf8(reportPath_, "wb");
    if (!fp) {
        EmitLog("report CSV could not be created: " + reportPath_);
        reportPath_.clear();
        return std::string();
    }
    std::fprintf(fp, "%s\r\n", report::CsvHeader());
    std::fclose(fp);

    reportOn_ = true;
    EmitLog("report CSV recording: " + reportPath_);
    return reportPath_;
}

std::string DetectFlow::StopReportCsv() {
    const std::string path = reportPath_;
    reportOn_ = false;
    if (!path.empty()) EmitLog("report CSV closed: " + path);
    return path;
}

