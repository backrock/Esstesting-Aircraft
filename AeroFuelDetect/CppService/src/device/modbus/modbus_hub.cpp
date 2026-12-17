// =============================================================================
// 以太网 I/O 采集实现。整体流程：
//   Init（解析 Modbus\config\modbus.json）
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
#include <algorithm>
#include <chrono>
#include <cmath>
#include <vector>
#include "util/logger.h"
#include "util/time.h"

namespace modbus {

ModbusHub::~ModbusHub() { Stop(); }

// 解析 modbus 配置并校验：通道 index 必须落在本次读取的字块内，
// 否则直接判定配置错误（返回 false），避免越界读到别的通道数据。
// 每个通道的换算方式二选一：divide（纯除法）或两点量程；两者都没填时退回除法并标"未标定"。
bool ModbusHub::Init(const jsonx::Value& cfg, std::string& err) {
    devices_.clear();
    values_.clear();
    valueTs_.clear();
    // 2026-12-17：删掉“总开关 + 手动切换源”，采集常开，数据源自动判定：
    //   从站 APP 汇总口（127.0.0.1:502）优先；它没开/掉线时自动连主站模块 .11/.12。
    enabled_ = true;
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
        // 2026-12-17：删掉配置里的 enabled / fallback 开关，优先级由 role 决定——
        //   从站 APP 汇总口（role=aggregator，127.0.0.1:502，给的是算好的工程量，÷100）优先；
        //   主站模块 .11/.12（role=analog / pt100，给 4~20 mA 原始码，按厂家公式两点法）作为备用：
        //   从站在线时不轮询主站模块，从站掉线后主站模块自动接手，从站恢复后自动让位。
        st.cfg.enabled = true;
        st.cfg.fallback = (st.cfg.role != "aggregator");

        const jsonx::Value& chs = d.get("channels");
        for (size_t c = 0; c < chs.size(); ++c) {
            const jsonx::Value& cv = chs.at(c);
            MbChannelConfig ch;
            ch.name = cv.get("name").asString("");
            ch.alias = cv.get("alias").asString("");
            ch.index = static_cast<int>(cv.get("index").asInt(0));
            // 2026-12-16：口径按 role 写死在代码里，配置只留 name/index（analog 另留四个量程数）。
            //   aggregator(.20 汇总口) / pt100(AR0893)：有符号码值 / 100
            //   analog(AE16 4~20mA)：无符号 0~20000，两点法 (raw-4000)/16000*量程
            // 配置里显式写了 signed/divide/raw_* 仍然优先（采集参数页要改量程）。
            const bool roleDiv = (st.cfg.role == "aggregator" || st.cfg.role == "pt100");
            const bool roleAna = (st.cfg.role == "analog");
            bool fromRole = false;
            ch.isSigned = cv.get("signed").asBool(roleDiv);
            if (cv.has("divide")) {
                ch.divideMode = true;
                ch.div = cv.get("divide").asDouble(100.0);
            } else if (roleDiv) {
                ch.divideMode = true;
                ch.div = 100.0;
                fromRole = true;
            } else {
                // Two-point calibration: (raw - 原值1) / (原值2 - 原值1) * (max - min) + min.
                // Until the operator fills 原值1/原值2 on the parameter page the span is
                // zero; fall back to the plain divisor instead of reporting engLow=0.
                ch.rawLow = cv.get("raw_low").asDouble(roleAna ? 4000.0 : 0.0);
                ch.rawHigh = cv.get("raw_high").asDouble(roleAna ? 20000.0 : 0.0);
                ch.engLow = cv.get("eng_low").asDouble(0.0);
                ch.engHigh = cv.get("eng_high").asDouble(100.0);
                ch.div = cv.get("fallback_divide").asDouble(100.0);
                ch.divideMode = (ch.rawHigh == ch.rawLow);
            }
            // 单位/小数位只给显示用，按通道名派生，不再写进配置。
            ch.unit.clear();
            ch.decimals = (ch.name.rfind("pt", 0) == 0) ? 1 : 2;
            // role 给的除数算已标定；两点法但原值未填才算未标定。
            ch.calibrated = !(ch.divideMode && !cv.has("divide") && !fromRole);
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
    // 数据源不再由配置开关决定：从站 APP 汇总口优先，主站模块 .11/.12 自动备用（见 role 判定）。
    if (!devices_.empty()) {
        std::string pri, bak;
        for (const auto& d : devices_) {
            if (!d.cfg.fallback) pri += (pri.empty() ? "" : ",") + d.cfg.key;
            else bak += (bak.empty() ? "" : ",") + d.cfg.key;
        }
        util::Logger::ModbusLog().Info("modbus source: 从站汇总口优先(" + pri + ")，主站模块备用(" + bak + ")");
    }

    if (enabled_ && devices_.empty()) {
        err = "modbus_tcp 没有配置任何设备";
        return false;
    }
    util::Logger::ModbusLog().Info("modbus tcp: devices=" + std::to_string(devices_.size()) +
                                  " poll=" + std::to_string(pollMs_) + "ms");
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
    }
    // 从站 APP 汇总口优先：它在线时主站模块 .11/.12 不轮询（也省下 MT3A 的两个客户端名额）；
    // 从站掉线后主站模块自动接手，从站恢复后主站模块自动让位。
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
                d.error = "standby (从站汇总口在线)";
                util::Logger::ModbusLog().Info("modbus " + d.cfg.key + " -> standby（从站汇总口在线）");
            }
            continue;
        }
        // 掉线按退避重试，别让每个采集周期都卡满一次连接超时：
        // 从站汇总口 5 s；备用主站模块 2 s（从站一时半会儿回不来时能更快接手）。
        if (!d.online && now < d.retryAfterMs) continue;
        const int backoffMs = d.cfg.fallback ? 2000 : 5000;

        const bool wasOnline = d.online;
        if (!d.client.Connected()) {
            std::string cerr;
            if (!d.client.Connect(d.cfg.ip, d.cfg.port, d.cfg.connectTimeoutMs, &cerr)) {
                ++d.errCount;
                d.online = false;
                d.error = cerr;
                d.retryAfterMs = util::NowMs() + backoffMs;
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
            d.retryAfterMs = util::NowMs() + backoffMs;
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
        std::vector<std::string> bad;   // 本拍无信号（开路/低于 4 mA）的通道：不发布，标 invalid
        for (const auto& ch : d.cfg.channels) {
            const unsigned int w = words[static_cast<size_t>(ch.index)];
            // 2026-12-14：开路哨兵与量程外一律当"没有信号"，不再按原值发布。
            // 以前 0x8000 按 int16 发布 → -327.68 ℃、raw 0000 被两点标定外推成 -100 bar，
            // 界面上就是一片负值。现在这些通道既不进 values_ 也不进 invalid 的旧值，
            // 界面/表格/Excel 统一显示 "--"（空），由现场先接线再看数。
            const bool noSignal =
                (w == 0x8000u || w == 0xFFFFu) ||
                (!ch.divideMode && (static_cast<double>(w) < ch.rawLow || static_cast<double>(w) > ch.rawHigh));
            if (noSignal) {
                bad.push_back(ch.name);
                if (!ch.alias.empty()) bad.push_back(ch.alias);
                continue;
            }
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
            // 无信号通道：删值 + 打无效标记（界面据此显示 "--"，不拿上一拍的数冒充在线）。
            for (const auto& n : bad) {
                values_.erase(n);
                valueTs_.erase(n);
                invalid_.insert(n);
            }
            // 这一轮读成功：清掉本模块之前（掉线时由 DropDevice 打的）无效标记，
            // 恢复后界面要能重新显示数值；无信号通道上面刚重新打过标记，这里跳过。
            for (const auto& ch : d.cfg.channels) {
                if (std::find(bad.begin(), bad.end(), ch.name) != bad.end()) continue;
                invalid_.erase(ch.name);
                if (!ch.alias.empty() && std::find(bad.begin(), bad.end(), ch.alias) == bad.end())
                    invalid_.erase(ch.alias);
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
            // 和 PollOnce 同一套判据：开路哨兵、量程外的字不算数，直接标 invalid 不给值。
            // 不判的话 raw=0 会被两点法外推成 (0-4000)/16000*量程 = -100 bar，界面上就是个负值。
            const bool noSignal =
                (w == 0x8000u || w == 0xFFFFu) ||
                (!ch.divideMode && (static_cast<double>(w) < ch.rawLow || static_cast<double>(w) > ch.rawHigh));
            if (noSignal) {
                bad.push(jsonx::Value(ch.name));
                if (!ch.alias.empty()) bad.push(jsonx::Value(ch.alias));
                continue;
            }
            const double v = Scale(ch, w);
            eng.set(ch.name, v);
            if (!ch.alias.empty()) eng.set(ch.alias, v);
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


