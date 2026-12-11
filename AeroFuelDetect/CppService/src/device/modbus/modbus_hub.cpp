// =============================================================================
// 以太网 I/O 采集实现。整体流程：
//   Init（解析 service.json 的 modbus 段）
//   -> ApplyOverrides（用采集参数页 acq_params.json 覆盖地址/标定）
//   -> Start（起后台线程）
//   -> Loop 每 poll_ms 调一次 PollOnce（逐模块连接/读取/换算/发布）
//   -> JsonValue 打包进 snapshot 给 WPF
//
// 数据源优先级（PollOnce 里体现）：
//   汇总口 aggregator（从站 APP，一次 24 字）在线 -> 直连模块 (.11/.12) 不轮询
//   汇总口掉线 -> 直连模块接管；主源恢复后按 retryAfterMs（5s 退避）再探
//
// 掉线处理：DropDevice 删除该模块所有通道值（不是写 0，因为 0 会被误读成真实读数），
// 并在 invalid_ 里打标记，界面据此显示"无数据"。
// =============================================================================
#include "modbus_hub.h"
#include <chrono>
#include <cmath>
#include "util/logger.h"
#include "util/time.h"

namespace modbus {
namespace {

// 按小数位格式化工程值，用于 JSON 输出（避免 0.30000000000004 这种浮点尾巴）。
std::string Fmt(double v, int decimals) {
    char buf[64];
    std::snprintf(buf, sizeof(buf), "%.*f", decimals, v);
    return std::string(buf);
}

} // namespace

ModbusHub::~ModbusHub() { Stop(); }

// 解析 modbus 配置并校验：通道 index 必须落在本次读取的字块内，
// 否则直接判定配置错误（返回 false），避免越界读到别的通道数据。
// 每个通道的换算方式二选一：divide（纯除法）或两点量程；两者都没填时退回除法并标"未标定"。
bool ModbusHub::Init(const jsonx::Value& cfg, std::string& err) {
    devices_.clear();
    values_.clear();
    valueTs_.clear();
    enabled_ = cfg.get("enabled").asBool(false);
    simulate_ = cfg.get("simulate").asBool(false);
    simStartMs_ = util::NowMs();
    pollMs_ = static_cast<int>(cfg.get("poll_ms").asInt(400));
    if (pollMs_ < 100) pollMs_ = 100;
    if (simulate_)
        util::Logger::ModbusLog().Info("modbus simulate = true (values only, no frames, poll " +
                                 std::to_string(pollMs_) + " ms)");

    const jsonx::Value& arr = cfg.get("devices");
    for (size_t i = 0; i < arr.size(); ++i) {
        const jsonx::Value& d = arr.at(i);
        MbDeviceState st;
        st.cfg.key = d.get("key").asString("dev" + std::to_string(i));
        st.cfg.name = d.get("name").asString(st.cfg.key);
        st.cfg.role = d.get("role").asString("");
        st.cfg.ip = d.get("ip").asString("192.168.1.11");
        st.cfg.port = static_cast<int>(d.get("port").asInt(502));
        st.cfg.unit = static_cast<int>(d.get("unit").asInt(1));
        st.cfg.function = static_cast<int>(d.get("function").asInt(4));
        st.cfg.start = static_cast<int>(d.get("start").asInt(0));
        st.cfg.count = static_cast<int>(d.get("count").asInt(8));
        st.cfg.connectTimeoutMs = static_cast<int>(d.get("connect_timeout_ms").asInt(800));
        st.cfg.enabled = d.get("enabled").asBool(true);
        st.cfg.fallback = d.get("fallback").asBool(false);

        const jsonx::Value& chs = d.get("channels");
        for (size_t c = 0; c < chs.size(); ++c) {
            const jsonx::Value& cv = chs.at(c);
            MbChannelConfig ch;
            ch.name = cv.get("name").asString("");
            ch.alias = cv.get("alias").asString("");
            ch.index = static_cast<int>(cv.get("index").asInt(0));
            ch.isSigned = cv.get("signed").asBool(true);
            if (cv.has("divide")) {
                ch.divideMode = true;
                ch.div = cv.get("divide").asDouble(100.0);
            } else {
                // Two-point calibration: (raw - 原值1) / (原值2 - 原值1) * (max - min) + min.
                // Until the operator fills 原值1/原值2 on the parameter page the span is
                // zero; fall back to the plain divisor instead of reporting engLow=0.
                ch.rawLow = cv.get("raw_low").asDouble(0.0);
                ch.rawHigh = cv.get("raw_high").asDouble(0.0);
                ch.engLow = cv.get("eng_low").asDouble(0.0);
                ch.engHigh = cv.get("eng_high").asDouble(100.0);
                ch.div = cv.get("fallback_divide").asDouble(100.0);
                ch.divideMode = (ch.rawHigh == ch.rawLow);
            }
            ch.unit = cv.get("unit").asString("");
            ch.decimals = static_cast<int>(cv.get("decimals").asInt(2));
            // scale: divideMode only means "no raw span", so it is not calibrated.
            ch.calibrated = !(ch.divideMode && !cv.has("divide"));
            if (ch.name.empty()) continue;
            if (ch.index < 0 || ch.index >= st.cfg.count) {
                err = "channel " + ch.name + " index " + std::to_string(ch.index) +
                      " outside block (" + st.cfg.key + " count=" + std::to_string(st.cfg.count) + ")";
                return false;
            }
            st.cfg.channels.push_back(ch);
        }
        if (!st.cfg.enabled) {
            util::Logger::ModbusLog().Info("modbus device disabled: " + st.cfg.key);
        }
        devices_.push_back(std::move(st));
    }
    // service.json 也可以直接指定数据源（acq_params.json 里的同名字段优先级更高）。
    if (!devices_.empty()) SetSourceMode(cfg.get("source_mode").asString("aggregator"));

    if (enabled_ && devices_.empty()) {
        err = "modbus_tcp enabled but no devices configured";
        return false;
    }
    util::Logger::ModbusLog().Info("modbus tcp: devices=" + std::to_string(devices_.size()) +
                                  " poll=" + std::to_string(pollMs_) + "ms enabled=" +
                                  (enabled_ ? "true" : "false"));
    return true;
}

// 模块接口：一行状态（进快照 modules 段，UI 只做展示，不改协议）
std::string ModbusHub::Info() const {
    if (simulate_) return "Modbus TCP · 仿真 · 三路值（无报文）";
    int on = 0;
    {
        std::lock_guard<std::mutex> lk(mu_);
        for (const auto& d : devices_) if (d.online) ++on;
        return "Modbus TCP · " + std::to_string(on) + "/" + std::to_string(devices_.size()) +
               " 台在线" + (running_.load() ? " · 采集中" : " · 未采集");
    }
}

void ModbusHub::Start() {    if (!enabled_ || running_.load() || devices_.empty()) return;
    running_ = true;
    thread_ = std::thread(&ModbusHub::Loop, this);
}

void ModbusHub::Stop() {
    running_ = false;
    if (thread_.joinable() && std::this_thread::get_id() != thread_.get_id()) thread_.join();
    for (auto& d : devices_) d.client.Close();
    std::lock_guard<std::mutex> lk(mu_);
    for (auto& d : devices_) d.online = false;
}

void ModbusHub::SetSourceMode(const std::string& mode) {
    // 注意：不加锁——调用它的两个地方（Init / ApplyOverrides）都在启动阶段，
    // 且 ApplyOverrides 自己已经持锁，这里再加一次会死锁。
    for (auto& d : devices_) {
        if (mode == "direct") {
            // 直连模式：汇总口停掉，两张模块从"备用"升成主用，自己算标定。
            if (d.cfg.role == "aggregator") { d.cfg.enabled = false; }
            else { d.cfg.fallback = false; }
        } else {
            if (d.cfg.role == "aggregator") { d.cfg.enabled = true; }
            else { d.cfg.fallback = true; }
        }
    }
    util::Logger::ModbusLog().Info(std::string("modbus source mode = ") +
                                  (mode == "direct" ? "direct (.11/.12)" : "aggregator (slave20)"));
}

void ModbusHub::ApplyOverrides(const jsonx::Value& ov) {
    std::lock_guard<std::mutex> lk(mu_);
    const jsonx::Value& odevs = ov.get("devices");
    for (size_t i = 0; i < odevs.size(); ++i) {
        const jsonx::Value& o = odevs.at(i);
        const std::string key = o.get("key").asString("");
        for (auto& d : devices_) {
            if (d.cfg.key != key) continue;
            if (o.has("ip")) d.cfg.ip = o.get("ip").asString(d.cfg.ip);
            if (o.has("port")) d.cfg.port = static_cast<int>(o.get("port").asInt(d.cfg.port));
            if (o.has("unit")) d.cfg.unit = static_cast<int>(o.get("unit").asInt(d.cfg.unit));
            if (o.has("function")) d.cfg.function = static_cast<int>(o.get("function").asInt(d.cfg.function));
            if (o.has("start")) d.cfg.start = static_cast<int>(o.get("start").asInt(d.cfg.start));
            if (o.has("count")) d.cfg.count = static_cast<int>(o.get("count").asInt(d.cfg.count));
            if (o.has("enabled")) d.cfg.enabled = o.get("enabled").asBool(d.cfg.enabled);
            util::Logger::ModbusLog().Info("acq override " + key + ": " + d.cfg.ip + ":" + std::to_string(d.cfg.port) +
                                          " unit=" + std::to_string(d.cfg.unit) +
                                          " fc=" + std::to_string(d.cfg.function) +
                                          " start=" + std::to_string(d.cfg.start) +
                                          " count=" + std::to_string(d.cfg.count));
        }
    }

    const jsonx::Value& chs = ov.get("channels");
    for (const auto& kv : chs.members()) {
        const jsonx::Value& c = kv.second;
        for (auto& d : devices_) {
            // 采集参数页只管两张直连模块（.11 模拟量 / .12 热电阻）的两点标定。
            // 从站 APP 汇总口（role=aggregator）的 24 个字是 APP 已经算好的工程量，
            // 换算方式只由 service.json 的 divide 决定——这里绝不能拿 4000/20000 的
            // 4~20 mA 标定去覆盖它，否则 APP 的 -99 会被换算成 -9.95 这种假数。
            if (d.cfg.role != "analog" && d.cfg.role != "pt100") continue;
            for (auto& ch : d.cfg.channels) {
                if (ch.name != kv.first) continue;
                if (c.has("min")) ch.engLow = c.get("min").asDouble(ch.engLow);
                if (c.has("max")) ch.engHigh = c.get("max").asDouble(ch.engHigh);
                // 采集参数页存的 raw1/raw2 是现场实测的两个原值点；两者相等（含都是 0）
                // 说明这一项没填过，不能拿它覆盖 service.json 的标定——否则每次采样都退回
                // /100，4 mA 零点 4016 被算成 40.16 bar，正好撞上 pressure_max=40 报假警。
                const double o1 = c.has("raw1") ? c.get("raw1").asDouble(0.0) : 0.0;
                const double o2 = c.has("raw2") ? c.get("raw2").asDouble(0.0) : 0.0;
                const bool hasSpan = c.has("raw1") && c.has("raw2") && o1 != o2;
                if (hasSpan) {
                    ch.rawLow = o1;
                    ch.rawHigh = o2;
                }
                ch.divideMode = (ch.rawHigh == ch.rawLow);
                ch.calibrated = !ch.divideMode;
                util::Logger::ModbusLog().Info("acq calib " + kv.first +
                                              ": raw " + std::to_string(ch.rawLow) + ".." + std::to_string(ch.rawHigh) +
                                              " -> " + std::to_string(ch.engLow) + ".." + std::to_string(ch.engHigh) +
                                              (ch.divideMode ? " (未标定: fallback /100)"
                                                             : (hasSpan ? " (两点标定, acq_params)" : " (两点标定, modbus.json)")));
            }
        }
    }

    // 数据源开关（采集参数页）：改的是"用 APP 汇总口还是直连两张模块"，
    // 属于链路选择，和标定一样在启动时应用，改完重启程序生效。
    const std::string mode = ov.get("source_mode").asString("");
    if (mode == "aggregator" || mode == "direct") SetSourceMode(mode);
}

unsigned int ModbusHub::RawFromEng(const MbChannelConfig& ch, double eng) {    double raw = 0.0;
    if (ch.divideMode) {
        raw = eng * (ch.div == 0.0 ? 1.0 : ch.div);
    } else if (ch.engHigh != ch.engLow) {
        raw = ch.rawLow + (eng - ch.engLow) * (ch.rawHigh - ch.rawLow) / (ch.engHigh - ch.engLow);
    }
    if (raw < 0.0) raw = 0.0;
    if (raw > 65535.0) raw = 65535.0;
    return static_cast<unsigned int>(raw + 0.5);
}

// 采集线程主体：周期 = pollMs_（默认 400ms），Stop() 通过 running_ 标志退出。
void ModbusHub::Loop() {
    while (running_.load()) {
        PollOnce();
        std::this_thread::sleep_for(std::chrono::milliseconds(pollMs_));
    }
}

// 原始字 -> 工程值（全工程唯一的换算入口，曲线、状态页、报告都用它）：
//   除法模式：值 = 原始 / div（PT100 是 /100，即 0.01℃ 分辨率）
//   量程模式：值 = engLow + (raw - rawLow) * (engHigh - engLow) / (rawHigh - rawLow)
// 带符号通道先按 int16 解释（0x8000 以上视为负数），无符号通道原样使用。
double ModbusHub::Scale(const MbChannelConfig& ch, unsigned int raw) {
    if (ch.divideMode) {
        const double v = ch.isSigned ? static_cast<double>(static_cast<short>(raw)) : static_cast<double>(raw);
        return v / (ch.div == 0.0 ? 1.0 : ch.div);
    }
    const double r = ch.isSigned ? static_cast<double>(static_cast<short>(raw)) : static_cast<double>(raw);
    if (ch.rawHigh == ch.rawLow) return ch.engLow;
    return ch.engLow + (r - ch.rawLow) * (ch.engHigh - ch.engLow) / (ch.rawHigh - ch.rawLow);
}

// 网线拔掉/模块断电时，values_ 里还留着上一次成功读到的数字。以前没人清，
// MergeModbus 就继续把这些旧值往界面和趋势曲线里灌，界面看上去"线拔了
// 还真机在出数"。这里把该模块的通道值归零并标成 invalid，界面据此显示无数据，
// 而不是拿旧值冒充在线。
void ModbusHub::DropDevice(MbDeviceState& d) {
    std::lock_guard<std::mutex> lk(mu_);
    for (const auto& ch : d.cfg.channels) {
        // 掉线就删值，不写 0：0 在换算后是"真有 0 bar / 0 L/min"，界面分不出来。
        values_.erase(ch.name);
        valueTs_.erase(ch.name);
        invalid_.insert(ch.name);
        if (!ch.alias.empty()) {
            values_.erase(ch.alias);
            valueTs_.erase(ch.alias);
            invalid_.insert(ch.alias);
        }
    }
}

// 仿真：只产出物理值，不组 MBAP、不开 socket。三路曲线按时序缓慢摆动：
//   压力 0.55~0.65 bar（120 s 周期）、流量 75~85 L/min（90 s）、温度 24.5~25.5 ℃（180 s）。
// 数值写进 values_（曲线/快照都从这里取），设备状态标成 online + "simulated"，
// 这样界面既能画出曲线，又能一眼看出不是真机数据。
void ModbusHub::SimulatePoll() {
    const long long now = util::NowMs();
    const double t = static_cast<double>(now - simStartMs_) / 1000.0;
    const double pi2 = 2.0 * 3.14159265358979323846;
    const double pressure = 0.60 + 0.05 * std::sin(pi2 * t / 120.0);
    const double flow = 80.0 + 5.0 * std::sin(pi2 * t / 90.0 + 1.0);
    const double temp = 25.0 + 0.5 * std::sin(pi2 * t / 180.0);

    std::lock_guard<std::mutex> lk(mu_);
    values_.clear();
    invalid_.clear();

    const auto put = [&](const std::string& name, double v) {
        values_[name] = v;
        valueTs_[name] = now;
    };
    put("pressure", pressure);
    put("flow", flow);
    for (int i = 1; i <= 8; ++i) {
        const std::string n = std::to_string(i);
        put("pressure" + n, pressure + 0.01 * (i - 1));   // 支路间给一点差异，别八路完全一样
        put("flow" + n, flow + 0.5 * (i - 1));
        put("pt" + n, temp + 0.1 * (i - 1));
    }

    // 设备状态：显示在线但带 simulated 标记；raw 按通道反算，采集参数页也能看到工程量。
    for (auto& d : devices_) {
        if (!d.cfg.enabled) continue;
        d.raw.assign(static_cast<size_t>(d.cfg.count), 0u);
        for (const auto& ch : d.cfg.channels) {
            const auto it = values_.find(ch.name);
            const double eng = (it != values_.end()) ? it->second : 0.0;
            if (ch.index >= 0 && ch.index < static_cast<int>(d.raw.size()))
                d.raw[static_cast<size_t>(ch.index)] = RawFromEng(ch, eng);
        }
        d.online = true;
        d.error = "simulated (no frame)";
        d.updatedMs = now;
        ++d.okCount;
        d.errCount = 0;
    }
}

void ModbusHub::PollOnce() {
    // 仿真：完全不走 TCP，按时间直接给值（压力/流量/温度三路）。
    if (simulate_) {
        SimulatePoll();
        return;
    }    // 主源优先：从站 APP 的汇总口（24 字）在线时，备用模块（.11/.12 直连）完全不轮询，
    // 既省一次 TCP 连接，也不会和从站 APP 抢 MT3A 的两个客户端名额。
    bool primaryUp = false;
    for (const auto& d : devices_) {
        if (d.cfg.enabled && !d.cfg.fallback && d.online) { primaryUp = true; break; }
    }
    const long long now = util::NowMs();

    for (auto& d : devices_) {
        if (!d.cfg.enabled) continue;

        if (d.cfg.fallback && primaryUp) {
            if (d.online) {
                DropDevice(d);
                d.online = false;
                d.error = "standby (primary online)";
                util::Logger::ModbusLog().Info("modbus " + d.cfg.key + " -> standby (primary source online)");
            }
            continue;
        }
        // 主源掉线时按 5 s 退避重试，别让每个采集周期都卡满一次连接超时。
        if (!d.cfg.fallback && !d.online && now < d.retryAfterMs) continue;

        const bool wasOnline = d.online;
        if (!d.client.Connected()) {
            std::string cerr;
            if (!d.client.Connect(d.cfg.ip, d.cfg.port, d.cfg.connectTimeoutMs, &cerr)) {
                ++d.errCount;
                d.online = false;
                d.error = cerr;
                if (!d.cfg.fallback) d.retryAfterMs = util::NowMs() + 5000;
                DropDevice(d);
                if (wasOnline) util::Logger::ModbusLog().Warn("modbus " + d.cfg.key + " offline: " + cerr);
                continue;
            }
        }
        std::vector<unsigned int> words;
        std::string rerr;
        if (!d.client.ReadRegisters(d.cfg.unit, d.cfg.function, static_cast<unsigned int>(d.cfg.start),
                                    static_cast<unsigned int>(d.cfg.count), words, &rerr)) {
            ++d.errCount;
            d.online = false;
            d.error = rerr;
            if (!d.client.Connected()) d.client.Close();
            if (!d.cfg.fallback) d.retryAfterMs = util::NowMs() + 5000;
            DropDevice(d);
            if (wasOnline) util::Logger::ModbusLog().Warn("modbus " + d.cfg.key + " read failed: " + rerr);
            continue;
        }
        d.online = true;
        d.error.clear();
        d.retryAfterMs = 0;
        d.updatedMs = util::NowMs();
        ++d.okCount;

        std::map<std::string, double> add;
        for (const auto& ch : d.cfg.channels) {
            const unsigned int w = words[static_cast<size_t>(ch.index)];
            // 2026-12-05：0x8000（开路哨兵）不再标记无效，按原值发布。
            // 现场要求「设备读出来是什么就是什么，32768 ÷100 = 327.68 该显示就显示」，
            // 由界面/报告自己判断，服务端不做有效性裁决。
            const double v = Scale(ch, w);
            add[ch.name] = v;
            if (!ch.alias.empty()) add[ch.alias] = v;
        }
        {
            std::lock_guard<std::mutex> lk(mu_);
            d.raw = words;
            const long long ts = d.updatedMs;
            for (const auto& kv : add) {
                values_[kv.first] = kv.second;
                valueTs_[kv.first] = ts;
            }
            // 这一轮读成功：清掉本模块之前（掉线时由 DropDevice 打的）无效标记，
            // 恢复后界面要能重新显示数值。0x8000 的哨兵值本身不再打标记。
            for (const auto& ch : d.cfg.channels) {
                invalid_.erase(ch.name);
                if (!ch.alias.empty()) invalid_.erase(ch.alias);
            }
        }
        if (!wasOnline) {
            std::string msg = "modbus " + d.cfg.key + " online (" + d.cfg.ip + ":" + std::to_string(d.cfg.port) +
                              ", " + std::to_string(words.size()) + " regs)";
            util::Logger::ModbusLog().Info(msg);
        }
    }
}

// 取全部通道的最近工程值（拷贝，调用方可随意持有）。
std::map<std::string, double> ModbusHub::Values() const {
    std::lock_guard<std::mutex> lk(mu_);
    return values_;
}

// 按通道名（或别名）取一个工程值；通道不存在（含已因掉线被删除）返回 false。
bool ModbusHub::Get(const std::string& name, double& out) const {
    std::lock_guard<std::mutex> lk(mu_);
    const auto it = values_.find(name);
    if (it == values_.end()) return false;
    out = it->second;
    return true;
}

// 至少一块模块在线才返回 true；状态栏"采集：在线/离线"用这个判断。
bool ModbusHub::AnyOnline() const {
    std::lock_guard<std::mutex> lk(mu_);
    for (const auto& d : devices_) {
        if (d.online) return true;
    }
    return false;
}

bool ModbusHub::IsCalibrated(const std::string& name) const {
    std::lock_guard<std::mutex> lk(mu_);
    for (const auto& d : devices_) {
        for (const auto& ch : d.cfg.channels) {
            if (ch.name == name || (!ch.alias.empty() && ch.alias == name)) return ch.calibrated;
        }
    }
    return false;
}

bool ModbusHub::IsInvalid(const std::string& name) const {
    std::lock_guard<std::mutex> lk(mu_);
    return invalid_.find(name) != invalid_.end();
}

std::string ModbusHub::DeviceJson(const MbDeviceState& d) {
    jsonx::Value o = jsonx::Value::MakeObject();
    o.set("key", d.cfg.key);
    o.set("name", d.cfg.name);
    o.set("role", d.cfg.role);
    o.set("ip", d.cfg.ip);
    o.set("port", d.cfg.port);
    o.set("unit", d.cfg.unit);
    o.set("function", d.cfg.function);
    o.set("start", d.cfg.start);
    o.set("count", d.cfg.count);
    o.set("enabled", d.cfg.enabled);
    o.set("online", d.online);
    o.set("error", d.error);
    o.set("updated_ms", d.updatedMs);
    o.set("ok_count", d.okCount);
    o.set("err_count", d.errCount);

    jsonx::Value raw = jsonx::Value::MakeArray();
    for (unsigned int w : d.raw) raw.push(jsonx::Value(static_cast<int>(w)));
    o.set("raw", raw);

    jsonx::Value eng = jsonx::Value::MakeObject();
    jsonx::Value bad = jsonx::Value::MakeArray();
    if (d.online && d.raw.size() >= static_cast<size_t>(d.cfg.count)) {
        for (const auto& ch : d.cfg.channels) {
            const unsigned int w = d.raw[static_cast<size_t>(ch.index)];
            eng.set(ch.name, Scale(ch, w));
            // 不再把 0x8000 标成 invalid：界面按原值显示，由现场自行判断线路。
        }
    }
    o.set("eng", eng);
    o.set("invalid", bad);
    return o.dump(false, true);
}

jsonx::Value ModbusHub::JsonValue() const {
    jsonx::Value root = jsonx::Value::MakeObject();
    root.set("enabled", enabled_);
    root.set("simulate", simulate_);   // true => 值来自仿真，没有报文；界面据此显示“仿真”
    root.set("poll_ms", pollMs_);
    root.set("ok", AnyOnline());

    jsonx::Value vals = jsonx::Value::MakeObject();
    jsonx::Value inv = jsonx::Value::MakeArray();
    {
        std::lock_guard<std::mutex> lk(mu_);
        for (const auto& kv : values_) vals.set(kv.first, kv.second);
        for (const auto& n : invalid_) inv.push(jsonx::Value(n));
    }
    root.set("values", vals);
    root.set("invalid", inv);

    jsonx::Value arr = jsonx::Value::MakeArray();
    for (const auto& d : devices_) {
        jsonx::Value one;
        if (jsonx::parse(DeviceJson(d), one, nullptr)) arr.push(one);
    }
    root.set("devices", arr);
    return root;
}

std::string ModbusHub::Json() const { return JsonValue().dump(false, true); }

} // namespace modbus


