// =============================================================================
// 采集循环 + 试验会话实现
//
// 一次循环（Loop）：
//   SampleOnce -> BuildData（把 PLC 快照转 DetectData）-> MergeModbus（取 Modbus 快照 JSON）
//   -> dataCb_ 通知上层 -> 日志节流（采集 5s 一条，PLC 连续失败 5s 一条）
//
// 注意事项：
//   - 这里不再写 CSV。数据落表（按秒平均行）与检测报告都由 WPF 生成，
//     服务端只提供实时值，避免两套落盘逻辑打架。
//   - plcFailStreak_ 用于抑制刷屏：PLC 掉线时不每拍都打错误日志。
// =============================================================================
#include "detect_flow.h"
#include <algorithm>
#include <chrono>
#include <cstdio>
#include "util/logger.h"
#include "util/time.h"

using util::Logger;

// 现场口径（与旧工程 Form1D 完全一致）：DM0018 按 4 位十进制字符串看。
// 旧工程 Form1D.Timer1_Tick（1139~1202 行）的原始取位，不折算、不换位：
//   LabelDT24 = strIncoming2B[24]，4 位十进制串，Form1D 用 Mid(str, N, 1) 取字符。
//   WEI1 = Mid(DT24,3,1) → 第 3 位（十位） → 流程里当 0096 温度到位
//   WEI2 = Mid(DT24,2,1) → 第 2 位（百位） → 流程里当 0097 热流到位
//   WEI3 = Mid(DT24,1,1) → 第 1 位（千位） → 流程里当 0098 样品到位
//   判据只认 1；个位（第 4 位）旧工程不取。
// 旧工程 AForm4 把 4 个十六进制字符转成整数再 ToString()（去前导零），所以不足 4 位时
// 高位按 0 处理，但取位规则不变：从右往左第 3/2/1 位。
bool LimitDigitIsOne(unsigned int raw, int kind) {
    const unsigned int low4 = raw % 10000u;
    unsigned int digit = 0;
    switch (kind) {
        case 1: digit = (low4 / 10u) % 10u; break;   // 温度：第 3 位
        case 2: digit = (low4 / 100u) % 10u; break;  // 热流：第 2 位
        case 3: digit = low4 / 1000u; break;         // 样品：第 1 位
        default: return false;
    }
    return digit == 1u;
}

// 采集值只进日志，不再落 CSV：Excel / 检测报告全部由 WPF 用自己每秒平均行生成。
static constexpr long long kAcqLogEveryMs = 5000;
static constexpr long long kPlcFailLogEveryMs = 5000;

std::string DetectData::ToJson() const {
    jsonx::Value v = jsonx::Value::MakeObject();
    v.set("timestamp", static_cast<long long>(timestamp)); v.set("ts", static_cast<long long>(timestamp));
    v.set("elapsed_ms", static_cast<long long>(elapsedMs)); v.set("run", running); v.set("running", running);
    v.set("t1", t1); v.set("t2", t2); v.set("pressure", pressure); v.set("flow", flow);
    v.set("plc_ok", plcOk); v.set("plc_end_code", plcEndCode); v.set("raw_frame", rawFrame); v.set("reg_text", regText);
    v.set("plc_starting", plcStarting); v.set("plc_start_sec", plcStartSec);
    v.set("status_limit_raw", static_cast<int>(statusLimitRaw));
    v.set("status_out_raw", static_cast<int>(statusOutRaw)); v.set("ack_temp", ackTemp); v.set("ack_heat", ackHeat);
    v.set("ack_sample", ackSample); v.set("out1", out1); v.set("out2", out2); v.set("out3", out3);
    // AR 区实时位置（只读，定位页三格显示用）
    v.set("ar_ok", arOk);
    v.set("ar_rot", arRot); v.set("ar_height", arHeight); v.set("ar_dist", arDist);
    v.set("ar_frame", arFrame);
    // D70~D77 诊断块（AR 窗口期读）：D74 = PLS2 脉冲目标值，定位页显示它、日志单独打印整块。
    v.set("dm0074", static_cast<int>(dm0074)); v.set("dm0075", static_cast<int>(dm0075));
    v.set("diag_d_ok", diagDOk);
    jsonx::Value dd = jsonx::Value::MakeArray();
    for (const auto& w : diagD) dd.push(jsonx::Value(static_cast<int>(w)));
    v.set("diag_d", dd);
    jsonx::Value ch = jsonx::Value::MakeObject(); for (const auto& kv : channels) ch.set(kv.first, kv.second);
    v.set("channels", ch); jsonx::Value inv = jsonx::Value::MakeArray();
    for (const auto& n : invalidChannels) inv.push(jsonx::Value(n));
    v.set("invalid_channels", inv); v.set("modbus_ok", modbusOk); if (modbus.isObject()) v.set("modbus", modbus);
    return v.dump(false, true);
}

DetectFlow::~DetectFlow() {
    AcquireStop();
    StopTest();
}

bool DetectFlow::Init(const jsonx::Value& cfg, std::string& err) {
    std::lock_guard<std::mutex> lk(mu_);
    intervalMs_ = static_cast<int>(cfg.get("sample_interval_ms").asInt(500));
    if (intervalMs_ < 50) intervalMs_ = 50;
    Logger::Instance().Info("DetectFlow init: interval=" + std::to_string(intervalMs_) + "ms t1_source=plc");
    return true;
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

// 快照 -> DetectData：数值取自 PLC 同一帧；到位三位按 LimitDigitIsOne 从 DM0018 取；
// 试验计时只在 testActive_ 为真时累加（停止后 elapsedMs 归零，界面不再计时）。
void DetectFlow::BuildData(const plc::DeviceSnapshot& s, DetectData& out) {
    out.timestamp=s.ts; out.t1=s.t1; out.t2=s.t2;
    out.pressure=s.channels.count("pressure")?s.channels.at("pressure"):0.0; out.flow=s.channels.count("flow")?s.channels.at("flow"):0.0;
    out.channels=s.channels; out.plcOk=s.plcOk; out.plcEndCode=s.plcEndCode; out.plcMessage=s.plcMessage; out.rawFrame=s.plcRx; out.regText=s.plcRegText;
    out.plcStarting=s.plcStarting; out.plcStartSec=s.plcStartSec;
    out.statusLimitRaw=s.statusLimitRaw; out.statusOutRaw=s.statusOutRaw;
    out.ackTemp=LimitDigitIsOne(s.statusLimitRaw,1); out.ackHeat=LimitDigitIsOne(s.statusLimitRaw,2); out.ackSample=LimitDigitIsOne(s.statusLimitRaw,3);
    out.out1=s.out1; out.out2=s.out2; out.out3=s.out3;
    out.arRot=s.arRot; out.arHeight=s.arHeight; out.arDist=s.arDist; out.arOk=s.arOk;
    out.arFrame=s.arFrameText;
    out.dm0074=s.dm0074; out.dm0075=s.dm0075; out.diagDOk=s.diagDOk;
    out.diagD.assign(s.diagD, s.diagD + plc::kD74Count);
    out.running=testActive_.load(); const long long start=testStartMs_.load();
    out.elapsedMs=out.running&&start>0?s.ts-start:0;
}

void DetectFlow::MergeModbus(DetectData& out) {
    if (!modbus_) return; out.modbus=modbus_->JsonValue(); out.modbusOk=modbus_->AnyOnline();
    // 2026-12-05：开路哨兵值（0x8000）不再判有效性、不再归零。
    // 设备读出来是什么就显示什么（÷100 之后是 327.68）；诊断也正好能看到它是哨兵而不是真温度。
    std::sort(out.invalidChannels.begin(),out.invalidChannels.end());out.invalidChannels.erase(std::unique(out.invalidChannels.begin(),out.invalidChannels.end()),out.invalidChannels.end());
}

bool DetectFlow::SampleOnce(DetectData& out) {
    // 采集线程不碰串口：设备总线没在跑就当这一拍没数据（不再有直读 FuelDevice 的兜底）。
    if(!bus_||!bus_->Running())return false;
    plc::DeviceSnapshot snap;
    {
        plc::DevRequest req;req.kind=plc::ReqKind::Poll;req.prio=plc::ReqPrio::Poll;req.tag="poll";
        const plc::DevResult r=bus_->Submit(req);if(r.abandoned)return false;snap=r.snap;
        if(!r.ok){snap.plcOk=false;snap.plcMessage=r.why.empty()?"device busy":r.why;}
    }
    DetectData data;BuildData(snap,data);MergeModbus(data);
    std::string log;
    {
        std::lock_guard<std::mutex> lk(mu_);
        const std::string reason=data.plcMessage.empty()?"unknown":data.plcMessage;
        if(data.plcOk){ if(plcFailStreak_>0){log="PLC read recovered after "+std::to_string(plcFailStreak_)+" failed ticks";plcFailStreak_=0;} }
        else if(data.plcStarting){
            // PLC 上电初始化没完成：不算通讯中断、不累计失败、不刷日志（C++ 那边已打"启动中/就绪"）。
            plcFailStreak_=0;
        }
        else {++plcFailStreak_;if(data.timestamp-lastPlcFailLogMs_>=kPlcFailLogEveryMs){lastPlcFailLogMs_=data.timestamp;log="PLC read failed ("+std::to_string(plcFailStreak_)+" ticks): "+reason;}}
        ++idx_;
        // 50 字块换算后的有效值不再写 CSV，按 5 秒抽样写一条日志留痕。
        if(data.timestamp-lastAcqLogMs_>=kAcqLogEveryMs){
            lastAcqLogMs_=data.timestamp;
            if(log.empty())log="acq t1="+FormatDouble(data.t1,2)+" t2="+FormatDouble(data.t2,2)+" p="+FormatDouble(data.pressure,4)+" f="+FormatDouble(data.flow,3)+" ok="+(data.plcOk?"1":"0")+" reg="+data.regText;
        }
        last_=data;
        // 进"待取"内存块：满了整段作废（说明 UI 停了 19 秒以上），从这一拍重新开始。
        if(pending_.size()>=kPendingCap){dropped_+=static_cast<unsigned>(pending_.size());pending_.clear();}
        pending_.push_back(data);
    }
    if(!log.empty())EmitLog(log);out=data;return true;
}
std::string DetectFlow::FormatDouble(double v,int decimals){char b[48];std::snprintf(b,sizeof(b),"%.*f",decimals,v);return b;}
void DetectFlow::Loop(){while(acquire_.load()){DetectData d;if(SampleOnce(d)&&dataCb_)dataCb_(d);std::this_thread::sleep_for(std::chrono::milliseconds(intervalMs_));}}

void DetectFlow::StartTest(const std::string& tag) {
    (void)tag;
    {
        std::lock_guard<std::mutex> lk(mu_);
        if (testActive_.load()) return;
        testStartMs_ = util::NowMs(); testActive_ = true; idx_ = 0;
    }
    EmitLog("test session started (data rows belong to the WPF table)");
}
void DetectFlow::StopTest() {
    std::string message;
    {
        std::lock_guard<std::mutex> lk(mu_);
        if (!testActive_.load()) return;
        testActive_ = false; testStartMs_ = 0;
        message = "test session stopped, samples=" + std::to_string(idx_);
    }
    EmitLog(message);
}
void DetectFlow::Reset(){
    // 2026-12-05：不能在持 mu_ 时调 EmitLog —— EmitLog 内部也要拿同一把非递归 mu_，
    // 同线程二次加锁会把整个引擎（apiMu_ 也被调用方握着）一起卡死。
    {
        std::lock_guard<std::mutex> lk(mu_);
        idx_=0;testStartMs_=0;
        // 新一轮：待取样本与丢帧计数一起归零，界面不会把上一轮残留当新数据。
        pending_.clear();dropped_=0;
    }
    EmitLog("reset: counters cleared (no PLC command issued)");
}
DetectData DetectFlow::LastData()const{std::lock_guard<std::mutex> lk(mu_);return last_;}

// 一次取走全部待取样本并清空队列（swap 换出，锁内只做指针交换，不做序列化）。
bool DetectFlow::TakePending(std::vector<DetectData>& out, unsigned& dropped) {
    std::lock_guard<std::mutex> lk(mu_);
    out.clear();
    out.swap(pending_);
    dropped = dropped_;
    dropped_ = 0;
    return !out.empty();
}


