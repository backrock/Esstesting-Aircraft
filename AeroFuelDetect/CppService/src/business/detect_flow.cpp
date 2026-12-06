#include "detect_flow.h"
#include <algorithm>
#include <chrono>
#include <cstdio>
#include <sstream>
#include "report/report_csv.h"
#include "util/fileio.h"
#include "util/logger.h"
#include "util/paths.h"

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
    "plc_ok,plc_end_code,reg_text,seq";
static constexpr long long kPlcFailLogEveryMs = 5000;

std::string DetectData::ToJson() const {
    jsonx::Value v = jsonx::Value::MakeObject();
    v.set("timestamp", static_cast<long long>(timestamp)); v.set("ts", static_cast<long long>(timestamp));
    v.set("elapsed_ms", static_cast<long long>(elapsedMs)); v.set("test_minutes", testMinutes);
    v.set("remaining_ms", static_cast<long long>(remainingMs)); v.set("run", running); v.set("running", running);
    v.set("t1", t1); v.set("t2", t2); v.set("pressure", pressure); v.set("temperature", temperature); v.set("flow", flow);
    v.set("plc_ok", plcOk); v.set("plc_end_code", plcEndCode); v.set("raw_frame", rawFrame); v.set("reg_text", regText);
    v.set("seq", seqText); v.set("seq_text", seqText); v.set("status_limit_raw", static_cast<int>(statusLimitRaw));
    v.set("status_out_raw", static_cast<int>(statusOutRaw)); v.set("ack_temp", ackTemp); v.set("ack_heat", ackHeat);
    v.set("ack_sample", ackSample); v.set("out1", out1); v.set("out2", out2); v.set("out3", out3);
    jsonx::Value ch = jsonx::Value::MakeObject(); for (const auto& kv : channels) ch.set(kv.first, kv.second);
    v.set("channels", ch); jsonx::Value inv = jsonx::Value::MakeArray();
    for (const auto& n : invalidChannels) inv.push(jsonx::Value(n));
    v.set("invalid_channels", inv); v.set("modbus_ok", modbusOk); if (modbus.isObject()) v.set("modbus", modbus);
    return v.dump(false, true);
}

DetectFlow::~DetectFlow() {
    AcquireStop();
    StopTest();
    StopReportCsv();
}

bool DetectFlow::Init(device::FuelDevice* dev, const jsonx::Value& cfg, std::string& err) {
    if (!dev) { err = "null device"; return false; }
    std::lock_guard<std::mutex> lk(mu_);
    dev_ = dev; cfg_ = cfg;
    intervalMs_ = static_cast<int>(cfg.get("sample_interval_ms").asInt(500));
    if (intervalMs_ < 50) intervalMs_ = 50;
    // 数据目录由调度在启动时注入运行视图；兜底值同样写死在 util::paths。
    dataDir_ = cfg.get("data_dir").asString(util::EngineDataDir());
    const jsonx::Value& cc = cfg.get("csv");
    if (cc.has("max_mb")) { const double mb = cc.get("max_mb").asDouble(50.0); maxCsvBytes_ = mb <= 0 ? 0 : static_cast<long long>(mb * 1024.0 * 1024.0); }
    const jsonx::Value& rep = cfg.get("report");
    repPressCh_ = rep.get("pressure_channel").asString("pressure"); repTempCh_ = rep.get("temp_channel").asString("pt1");
    repFlowCh_ = rep.get("flow_channel").asString("flow");
    EnsureContinuousCsv();
    Logger::Instance().Info("DetectFlow init: interval=" + std::to_string(intervalMs_) + "ms t1_source=plc");
    return true;
}

std::string DetectFlow::TodayTag() {
    std::string day = storage::LocalTimeStamp(false).substr(0, 10); day.erase(std::remove(day.begin(), day.end(), '-'), day.end()); return day;
}

void DetectFlow::EnsureContinuousCsv() {
    const std::string day = TodayTag();
    if (continuous_.IsOpen() && day == dayTag_ && (maxCsvBytes_ <= 0 || continuous_.BytesWritten() < maxCsvBytes_)) return;
    if (continuous_.IsOpen()) continuous_.Close();
    int part = 1; std::string path;
    for (;;) {
        path = dataDir_ + "\\acq_" + day; if (part > 1) path += "_part" + std::to_string(part); path += ".csv";
        if (maxCsvBytes_ > 0) { const long long sz = util::FileSizeUtf8(path); if (sz >= 0 && sz >= maxCsvBytes_) { ++part; continue; } }
        break;
    }
    std::string e;
    if (!continuous_.Open(path, kCsvHeader, e)) { Logger::Instance().Warn("continuous CSV not opened: " + e); return; }
    dayTag_ = day; Logger::Instance().Info("continuous CSV: " + path);
}

bool DetectFlow::AcquireStart() {
    if (acquire_.load()) return true;
    acquire_ = true;
    try { thread_ = std::thread(&DetectFlow::Loop, this); }
    catch (...) { acquire_ = false; return false; }
    return true;
}
void DetectFlow::AcquireStop() {
    acquire_ = false;
    if (thread_.joinable() && std::this_thread::get_id() != thread_.get_id()) thread_.join();
}
void DetectFlow::EmitLog(const std::string& text) {
    LogCb cb;
    { std::lock_guard<std::mutex> lk(mu_); cb = logCb_; }
    if (cb) cb(text); else Logger::Instance().Info(text);
}

void DetectFlow::BuildData(const device::DeviceSnapshot& s, DetectData& out) {
    out.timestamp=s.ts; out.t1=s.t1; out.t2=s.t2; out.temperature=s.t1;
    out.pressure=s.channels.count("pressure")?s.channels.at("pressure"):0.0; out.flow=s.channels.count("flow")?s.channels.at("flow"):0.0;
    out.channels=s.channels; out.plcOk=s.plcOk; out.plcEndCode=s.plcEndCode; out.plcMessage=s.plcMessage; out.rawFrame=s.plcRx; out.regText=s.plcRegText;
    out.seqText.clear(); out.statusLimitRaw=s.statusLimitRaw; out.statusOutRaw=s.statusOutRaw;
    out.ackTemp=LimitDigitIsOne(s.statusLimitRaw,3); out.ackHeat=LimitDigitIsOne(s.statusLimitRaw,2); out.ackSample=LimitDigitIsOne(s.statusLimitRaw,1);
    out.out1=s.out1; out.out2=s.out2; out.out3=s.out3;
    out.running=testActive_.load(); const long long start=testStartMs_.load();
    out.elapsedMs=out.running&&start>0?s.ts-start:0; out.testMinutes=testMinutes_.load();
    out.remainingMs=out.running?std::max<long long>(0,static_cast<long long>(out.testMinutes)*60000LL-out.elapsedMs):0;
}

void DetectFlow::MergeModbus(DetectData& out) {
    if (!modbus_) return; out.modbus=modbus_->JsonValue(); out.modbusOk=modbus_->AnyOnline();
    // 2026-12-05：开路哨兵值（0x8000）不再判有效性、不再归零。
    // 设备读出来是什么就显示什么（÷100 之后是 327.68）；诊断也正好能看到它是哨兵而不是真温度。
    std::sort(out.invalidChannels.begin(),out.invalidChannels.end());out.invalidChannels.erase(std::unique(out.invalidChannels.begin(),out.invalidChannels.end()),out.invalidChannels.end());
}
void DetectFlow::AnnotateModbus(device::DeviceSnapshot& snap) const {
    if(!modbus_)return; snap.modbusOk=modbus_->AnyOnline(); double v=0;
    if(modbus_->Get(repPressCh_,v)&&!modbus_->IsInvalid(repPressCh_))snap.modbusPressureBar=v;
    if(modbus_->Get(repTempCh_,v)&&!modbus_->IsInvalid(repTempCh_))snap.modbusTempC=v;
    if(modbus_->Get(repFlowCh_,v)&&!modbus_->IsInvalid(repFlowCh_))snap.modbusFlowLpm=v;
}

bool DetectFlow::SampleOnce(DetectData& out) {
    if(!dev_)return false;
    device::DeviceSnapshot snap;
    if(bus_&&bus_->Running()){
        device::DevRequest req;req.kind=device::ReqKind::Poll;req.prio=device::ReqPrio::Poll;req.tag="poll";
        const device::DevResult r=bus_->Submit(req);if(r.abandoned)return false;snap=r.snap;
        if(!r.ok){snap.plcOk=false;snap.plcMessage=r.why.empty()?"device busy":r.why;}
    }else dev_->Poll(snap);
    AnnotateModbus(snap); DetectData data;BuildData(snap,data);MergeModbus(data);
    std::string log;
    {
        std::lock_guard<std::mutex> lk(mu_);
        const std::string reason=data.plcMessage.empty()?"unknown":data.plcMessage;
        if(data.plcOk){ if(plcFailStreak_>0){log="PLC read recovered after "+std::to_string(plcFailStreak_)+" failed ticks";plcFailStreak_=0;} }
        else {++plcFailStreak_;if(data.timestamp-lastPlcFailLogMs_>=kPlcFailLogEveryMs){lastPlcFailLogMs_=data.timestamp;log="PLC read failed ("+std::to_string(plcFailStreak_)+" ticks): "+reason;}}
        ++idx_;char idxBuf[32];std::snprintf(idxBuf,sizeof(idxBuf),"%lld",static_cast<long long>(idx_));
        std::vector<std::string> row={idxBuf,std::to_string(data.timestamp),storage::LocalTimeStamp(true),std::to_string(data.elapsedMs),data.running?"1":"0",FormatDouble(data.t1,3),FormatDouble(data.t2,3),FormatDouble(data.pressure,4),FormatDouble(data.flow,3),data.plcOk?"1":"0",data.plcEndCode,data.regText,data.seqText};
        EnsureContinuousCsv();continuous_.WriteRow(row);if(testActive_.load()&&session_.IsOpen())session_.WriteRow(row);
        if(reportOn_){static const std::map<std::string,std::string> empty;const auto& ini=ini_?*ini_:empty;auto rr=report::FromSnapshot(snap,ini,static_cast<int>(reportIdx_),reportMinDeltaC_);rr.stage=reportStage_;++reportIdx_;std::string e;if(!report::Append(reportPath_,rr,e)){reportOn_=false;log="report CSV failed: "+e;}}
        last_=data;
    }
    if(!log.empty())EmitLog(log);out=data;return true;
}
std::string DetectFlow::FormatDouble(double v,int decimals){char b[48];std::snprintf(b,sizeof(b),"%.*f",decimals,v);return b;}
void DetectFlow::Loop(){while(acquire_.load()){DetectData d;if(SampleOnce(d)&&dataCb_)dataCb_(d);std::this_thread::sleep_for(std::chrono::milliseconds(intervalMs_));}}

void DetectFlow::StartTest(const std::string& tag) {
    std::string message;
    {
        std::lock_guard<std::mutex> lk(mu_);
        if(testActive_.load())return;
        testStartMs_=device::NowMs();testActive_=true;idx_=0;
        std::string name=storage::LocalTimeStamp(false);for(char& c:name)if(c==' '||c==':')c='_';
        sessionPath_=dataDir_+"\\test_"+(tag.empty()?std::string():tag+"_")+name+".csv";
        std::string e;
        if(session_.Open(sessionPath_,kCsvHeader,e))message="test session started: "+sessionPath_;
        else message="test session CSV failed: "+e;
    }
    EmitLog(message);StartReportCsv(tag);
}
void DetectFlow::StopTest() {
    std::string message;
    {
        std::lock_guard<std::mutex> lk(mu_);
        if(!testActive_.load())return;
        testActive_=false;testStartMs_=0;
        message="test session stopped, rows="+std::to_string(session_.RowCount())+" file="+session_.Path();
        // 2026-12-06：报告 CSV 是攒批落盘，会话结束必须显式关一次，
        // 否则缓冲区里的行还在内存里，出 xlsx 时读到的是半截文件。
        // 这里不受 testActive_ 影响：只 armed、没开测试的场次也要收干净。
        session_.Close();reportOn_=false;report::CloseCsv();
    }
    EmitLog(message);
}
void DetectFlow::Reset(){
    // 2026-12-05：不能在持 mu_ 时调 EmitLog —— EmitLog 内部也要拿同一把非递归 mu_，
    // 同线程二次加锁会把整个引擎（apiMu_ 也被调用方握着）一起卡死。
    {
        std::lock_guard<std::mutex> lk(mu_);
        idx_=0;testStartMs_=0;
    }
    EmitLog("reset: counters cleared (no PLC command issued)");
}
DetectData DetectFlow::LastData()const{std::lock_guard<std::mutex> lk(mu_);return last_;}
std::string DetectFlow::SessionCsvPath()const{std::lock_guard<std::mutex> lk(mu_);return session_.Path();}
std::string DetectFlow::ContinuousCsvPath()const{std::lock_guard<std::mutex> lk(mu_);return continuous_.Path();}
std::string DetectFlow::StartReportCsv(const std::string& tag) {
    std::string path, error;
    {
        std::lock_guard<std::mutex> lk(mu_);
        reportOn_=false;reportIdx_=0;reportStage_=0;
        report::CloseCsv();   // 上一场的行先落盘再开新文件
        std::string stamp=storage::LocalTimeStamp(false);for(char& c:stamp)if(c==' '||c==':')c='_';
        path=dataDir_+"\\rpt_"+(tag.empty()?std::string():tag+"_")+stamp+".csv";
        FILE* fp=util::FopenUtf8(path,"wb");
        if(!fp){error="report CSV could not be created: "+path;reportPath_.clear();}
        else if(std::fprintf(fp,"%s\r\n",report::CsvHeader())<0||std::fclose(fp)!=0){error="report CSV header write failed: "+path;reportPath_.clear();}
        else{reportPath_=path;reportOn_=true;}
    }
    if(!error.empty()){EmitLog(error);return {};}
    EmitLog("report CSV recording: "+path);return path;
}
std::string DetectFlow::StopReportCsv(){std::string path;{std::lock_guard<std::mutex> lk(mu_);path=reportPath_;reportOn_=false;report::CloseCsv();}if(!path.empty())EmitLog("report CSV closed: "+path);return path;}
void DetectFlow::FlushCsv(){std::lock_guard<std::mutex> lk(mu_);continuous_.Flush();session_.Flush();report::FlushCsv();}


