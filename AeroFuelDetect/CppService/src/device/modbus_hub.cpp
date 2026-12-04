#include "modbus_hub.h"
#include <chrono>
#include <cmath>
#include <cstdio>
#include "device/fuel_device.h"   // device::NowMs()
#include "platform/modbus_mock.h"
#include "util/logger.h"

namespace device {
namespace {

std::string Fmt(double v, int decimals) {
    char buf[64];
    std::snprintf(buf, sizeof(buf), "%.*f", decimals, v);
    return std::string(buf);
}

} // namespace

ModbusHub::~ModbusHub() { Stop(); }

bool ModbusHub::Init(const jsonx::Value& cfg, std::string& err) {
    devices_.clear();
    values_.clear();
    valueTs_.clear();
    enabled_ = cfg.get("enabled").asBool(false);
    pollMs_ = static_cast<int>(cfg.get("poll_ms").asInt(400));
    if (pollMs_ < 100) pollMs_ = 100;
    mockMode_ = cfg.get("mock").asBool(false);
    mockPort_ = static_cast<int>(cfg.get("mock_port").asInt(15020));
    if (mockMode_) mock_.reset(new mbnet::MockServer());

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
            util::Logger::Instance().Info("modbus device disabled: " + st.cfg.key);
        }
        devices_.push_back(std::move(st));
    }
    // service.json 也可以直接指定数据源（acq_params.json 里的同名字段优先级更高）。
    if (!devices_.empty()) SetSourceMode(cfg.get("source_mode").asString("aggregator"));

    if (enabled_ && devices_.empty()) {
        err = "modbus_tcp enabled but no devices configured";
        return false;
    }
    util::Logger::Instance().Info("modbus tcp: devices=" + std::to_string(devices_.size()) +
                                  " poll=" + std::to_string(pollMs_) + "ms enabled=" +
                                  (enabled_ ? "true" : "false"));
    return true;
}

void ModbusHub::Start() {
    if (!enabled_ || running_.load() || devices_.empty()) return;
    if (mockMode_ && mock_.get()) {
        std::string me;
        if (!mock_->Start(static_cast<unsigned short>(mockPort_), &me)) {
            util::Logger::Instance().Warn("modbus mock slave failed: " + me + " - falling back to real IPs");
            mockMode_ = false;
        } else {
            // Point every module at the loopback slave so the UI has live values
            // on a bench without the 192.168.1.x network. Each module gets its own
            // unit id there, because on site they are separate IPs with unit 1.
            int unit = 0;
            for (auto& d : devices_) {
                d.cfg.ip = "127.0.0.1";
                d.cfg.port = static_cast<int>(mock_->Port());
                if (d.cfg.enabled) d.cfg.unit = ++unit;
            }
            util::Logger::Instance().Warn("modbus MOCK MODE: data comes from the loopback slave on 127.0.0.1:" +
                                          std::to_string(mock_->Port()) + " (set \"mock\": false on site)");
        }
    }
    running_ = true;
    thread_ = std::thread(&ModbusHub::Loop, this);
}

void ModbusHub::Stop() {
    running_ = false;
    if (thread_.joinable() && std::this_thread::get_id() != thread_.get_id()) thread_.join();
    for (auto& d : devices_) d.client.Close();
    if (mock_) mock_->Stop();
    std::lock_guard<std::mutex> lk(mu_);
    for (auto& d : devices_) d.online = false;
}

void ModbusHub::RefreshMockWords() {
    if (!mock_.get()) return;
    const double sec = static_cast<double>(NowMs() % 600000) / 1000.0;   // 10 min cycle
    for (auto& d : devices_) {
        if (!d.cfg.enabled || d.cfg.channels.empty()) continue;
        std::vector<unsigned int> w(static_cast<size_t>(d.cfg.count), 0u);
        for (const auto& ch : d.cfg.channels) {
            double eng = 0.0;
            if (ch.name.rfind("pt", 0) == 0) eng = 25.0 + 3.0 * std::sin(sec / 7.0 + ch.index * 0.8);
            else if (ch.name == "pressure") eng = 120.0 + 40.0 * std::sin(sec / 5.0);
            else if (ch.name == "flow") eng = 3000.0 + 1200.0 * std::sin(sec / 9.0);
            w[static_cast<size_t>(ch.index)] = RawFromEng(ch, eng);
        }
        mock_->SetUnitWords(d.cfg.unit, w);
    }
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
    util::Logger::Instance().Info(std::string("modbus source mode = ") +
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
            util::Logger::Instance().Info("acq override " + key + ": " + d.cfg.ip + ":" + std::to_string(d.cfg.port) +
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
                util::Logger::Instance().Info("acq calib " + kv.first +
                                              ": raw " + std::to_string(ch.rawLow) + ".." + std::to_string(ch.rawHigh) +
                                              " -> " + std::to_string(ch.engLow) + ".." + std::to_string(ch.engHigh) +
                                              (ch.divideMode ? " (未标定: fallback /100)"
                                                             : (hasSpan ? " (两点标定, acq_params)" : " (两点标定, service.json)")));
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

void ModbusHub::Loop() {
    while (running_.load()) {
        PollOnce();
        std::this_thread::sleep_for(std::chrono::milliseconds(pollMs_));
    }
}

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
// MergeModbus 就继续把这些旧值往界面、趋势曲线和 CSV 里灌，界面看上去"线拔了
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

void ModbusHub::PollOnce() {
    if (mockMode_) RefreshMockWords();

    // 主源优先：从站 APP 的汇总口（24 字）在线时，备用模块（.11/.12 直连）完全不轮询，
    // 既省一次 TCP 连接，也不会和从站 APP 抢 MT3A 的两个客户端名额。
    bool primaryUp = false;
    for (const auto& d : devices_) {
        if (d.cfg.enabled && !d.cfg.fallback && d.online) { primaryUp = true; break; }
    }
    const long long now = NowMs();

    for (auto& d : devices_) {
        if (!d.cfg.enabled) continue;

        if (d.cfg.fallback && primaryUp) {
            if (d.online) {
                DropDevice(d);
                d.online = false;
                d.error = "standby (primary online)";
                util::Logger::Instance().Info("modbus " + d.cfg.key + " -> standby (primary source online)");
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
                if (!d.cfg.fallback) d.retryAfterMs = NowMs() + 5000;
                DropDevice(d);
                if (wasOnline) util::Logger::Instance().Warn("modbus " + d.cfg.key + " offline: " + cerr);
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
            if (!d.cfg.fallback) d.retryAfterMs = NowMs() + 5000;
            DropDevice(d);
            if (wasOnline) util::Logger::Instance().Warn("modbus " + d.cfg.key + " read failed: " + rerr);
            continue;
        }
        d.online = true;
        d.error.clear();
        d.retryAfterMs = 0;
        d.updatedMs = NowMs();
        ++d.okCount;

        std::map<std::string, double> add;
        std::set<std::string> bad;
        for (const auto& ch : d.cfg.channels) {
            const unsigned int w = words[static_cast<size_t>(ch.index)];
            // 现场口径（2026-12-04）：从站 APP 发什么就显示什么，不再替对方判断通道
            // 是否开路。0x8000 原来是"探头开路"的过滤条件，会把通道从 values 里删掉、
            // 界面显示"-- 通道未接"；现在改成原样换算，读数异常由数值本身暴露，
            // 现场要看原始字就去采集参数页的 raw 数组。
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
            // Refresh invalidity for this device only; keep other devices' entries.
            for (const auto& ch : d.cfg.channels) {
                invalid_.erase(ch.name);
                if (!ch.alias.empty()) invalid_.erase(ch.alias);
            }
            // 无效通道连值一起删掉：快照的 values 里没有这个键，界面才能显示 "--"
            // 而不是拿 -327.68 去画曲线。
            for (const auto& n : bad) {
                values_.erase(n);
                valueTs_.erase(n);
                invalid_.insert(n);
            }
        }
        if (!wasOnline) {
            std::string msg = "modbus " + d.cfg.key + " online (" + d.cfg.ip + ":" + std::to_string(d.cfg.port) +
                              ", " + std::to_string(words.size()) + " regs)";
            util::Logger::Instance().Info(msg);
        }
    }
}

std::map<std::string, double> ModbusHub::Values() const {
    std::lock_guard<std::mutex> lk(mu_);
    return values_;
}

bool ModbusHub::Get(const std::string& name, double& out) const {
    std::lock_guard<std::mutex> lk(mu_);
    const auto it = values_.find(name);
    if (it == values_.end()) return false;
    out = it->second;
    return true;
}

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
    root.set("poll_ms", pollMs_);
    root.set("mock", mockMode_);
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

} // namespace device


