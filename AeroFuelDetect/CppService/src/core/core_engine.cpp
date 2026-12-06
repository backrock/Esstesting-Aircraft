#include "config/config_bundle.h"
#include "core_engine.h"
#include <windows.h>
#include <cstdio>
#include <cstdlib>
#include <algorithm>
#include <cmath>
#include <filesystem>
#include <vector>
#include "platform/serial_port.h"
#include <cctype>
#include <cstring>
#include "util/fileio.h"
#include "util/inifile.h"
#include "util/logger.h"
#include "util/paths.h"
#include "report/report_build.h"
#include "trend/trend_store.h"

namespace {


// 2026-12-06：运行期配置按"谁的东西谁管"分成三份，各有各的目录：
//   Engine\config\core.json      调度自己的（日志/数据目录/报告/节拍/自动化）
//   Serial\config\serial.json    COM2 串口、PLC、模拟量、动作表
//   Modbus\config\modbus.json    Modbus TCP 三台模块
// 现在还在一个进程里跑，所以启动时把三份读进来合成一个运行视图；
// 以后拆进程，各自只读自己那一份，这段合并直接删掉即可。
std::string ResolveConfigPath(const std::string& hint) {
    if (!hint.empty()) {
        bool ok = false;
        util::ReadTextUtf8(hint, ok);
        if (ok) return hint;
    }
    const std::string dir = util::ModuleDir();
    const std::string candidates[] = {
        util::JoinPath(dir, "Engine\\config\\core.json"),
        util::JoinPath(dir, "core.json"),
        "Engine\\config\\core.json",
    };
    for (const std::string& c : candidates) {
        bool ok = false;
        util::ReadTextUtf8(c, ok);
        if (ok) return c;
    }
    return util::JoinPath(dir, "Engine\\config\\core.json");
}

// 把一份子配置的顶层键合并进运行视图（逻辑在 config/config_bundle）。

// IniSetting.ini 属于调度（试验参数）；位置写死在 util::IniSettingPath()。
std::string ResolveIniPath() {
    return util::IniSettingPath();
}

} // namespace


CoreEngine& CoreEngine::Instance() {
    static CoreEngine engine;   // lives as long as the DLL stays loaded
    return engine;
}

CoreEngine::~CoreEngine() { Stop(); }

bool CoreEngine::Start(const std::string& cfgPathHint, std::string& err) {
    std::lock_guard<std::mutex> lk(apiMu_);
    if (running_.load()) return true;

    const std::string cfgPath = ResolveConfigPath(cfgPathHint);
    jsonx::Value cfg;
    std::string cfgErr;
    if (!config::LoadBundle(cfgPath, cfg, cfgErr)) {
        err = cfgErr;
        return false;
    }

    // 日志/数据目录是调度自己的落盘位置，四目录布局写死在 util::paths，
    // 不再从 core.json 读，也不受当前工作目录影响。
    const std::string logAbs = util::EngineLogDir();
    const std::string dataAbs = util::EngineDataDir();
    util::EnsureDirUtf8(logAbs);
    util::EnsureDirUtf8(dataAbs);
    util::Logger::Instance().Init(logAbs, "core", true);
    util::Logger::Instance().SetTraceFrames(cfg.get("trace_frames").asBool(true));
    {
        // Roll the log by size as well as by day: an 8 h bench run produces a few
        // hundred MB of lines and a single growing file is unusable on site.
        const jsonx::Value& lc = cfg.get("log");
        if (lc.has("max_mb")) {
            const double mb = lc.get("max_mb").asDouble(20.0);
            util::Logger::Instance().SetMaxBytes(mb <= 0.0 ? 0 : static_cast<long long>(mb * 1024.0 * 1024.0));
        }
    }
    cfg.set("data_dir", dataAbs);

    using util::Logger;
    Logger::Instance().Info("================ core start (in-process) ================");
    Logger::Instance().Info("config: " + cfgPath);
    Logger::Instance().Info("module dir: " + util::ModuleDir());
    Logger::Instance().Info("log dir   : " + logAbs);
    Logger::Instance().Info("data dir  : " + dataAbs);
    Logger::Instance().Info("ini file  : " + ResolveIniPath());
    Logger::Instance().Info("COM ports visible: " + platform::EnumeratePorts());

    if (!dev_.LoadConfig(cfg, err)) {
        Logger::Instance().Error("device config failed: " + err);
        return false;
    }
    if (!dev_.Open()) {
        Logger::Instance().Warn("device open failed - continuing degraded "
                                "(simulate=true runs without hardware)");
    }
    if (!flow_.Init(&dev_, cfg, err)) {
        Logger::Instance().Error("flow init failed: " + err);
        return false;
    }

    // IniSetting.ini: sample id, date, 5 minute run length, positioning
    // coordinates, heat capacity coefficient 227 - all of it read, not guessed.
    // 常驻内存，只在启动时读一次；保存走 IniStore::Save（内存先改、再落盘）。
    const std::string iniPath = ResolveIniPath();
    std::string iniErr;
    if (ini_.Load(iniPath, iniErr)) {
        Logger::Instance().Info("IniSetting loaded: " + iniPath + " keys=" + std::to_string(ini_.Values().size()));
        // SCANSHUC10 is the planned run length the operator typed on Form1B (5 min).
        const int testMin = ini_.Int("SCANSHUC10", 5);
        flow_.SetTestMinutes(testMin > 0 ? testMin : 5);
        Logger::Instance().Info("test length from IniSetting SCANSHUC10: " + std::to_string(testMin) + " min");
    } else {
        Logger::Instance().Warn("IniSetting not loaded: " + iniErr);
    }
    router_.SetIni(&ini_.Values());
    // Report CSV (what the 开始试验 / 停止 buttons record) reads the same ini and
    // the water delta threshold from config report.min_delta_c.
    flow_.SetIni(&ini_.Values());
    flow_.SetReportMinDelta(static_cast<double>(cfg.get("report").get("min_delta_c").asInt(0)));

    router_.Init(&dev_, &flow_);
    router_.Configure(cfg);

    // ---------------- 自动化模块接线 ----------------
    // 设备线程：串口句柄从此只归它。auto / 采集 / 手动一律投请求，不再直连 dev_。
    bus_.Attach(&dev_);
    {
        std::string busErr;
        if (!bus_.Start(busErr)) {
            Logger::Instance().Error("device bus start failed: " + busErr);
            return false;
        }
    }
    // 手动动作与采集轮询也改投队列：从这一刻起只有设备线程碰串口。
    router_.SetBus(&bus_);
    flow_.SetBus(&bus_);
    // 动作表复用 CommandRouter 那一份定义（只读），寄存器地址不重复维护。
    autoActions_.LoadDefaults();
    if (cfg.get("actions").isObject()) autoActions_.Override(cfg.get("actions"));
    // 流程表：config\auto_flows.json，与 service.json 同目录。
    // 内置 5 条流程 + 等待覆盖的组装、ini 换算都在 autoflow::AutoSession。
    {
        const std::string autoPath = util::JoinPath(util::ParentDirOf(cfgPath), "auto_flows.json");
        std::string catErr;
        if (auto_.Load(autoPath, ini_.Values(), catErr)) {
            Logger::Instance().Info("auto flows loaded ids=[" + auto_.FlowIds() + "]" +
                                    (catErr.empty() ? "" : " (" + catErr + ")"));
        } else {
            Logger::Instance().Warn("auto_flows.json ignored: " + catErr);
        }
    }
    WireAutoHooks();

    // Ethernet I/O modules (Modbus TCP): the pressure / mass flow / PT100 path
    // the original .NET software never had (LabVIEW did it in a separate block).
    const jsonx::Value& mb = cfg.get("modbus_tcp");
    if (mb.isObject()) {
        if (!modbus_.Init(mb, err)) {
            Logger::Instance().Error("modbus_tcp config failed: " + err);
            return false;
        }
        // config\acq_params.json is written by the WPF 采集参数 page; it overrides
        // the module addresses and the pressure / flow / PT100 calibration.
        {
            bool okOv = false;
            const std::string ovText = util::ReadTextUtf8(util::JoinPath(util::ModuleDir(), "Modbus\\config\\acq_params.json"), okOv);
            jsonx::Value ov;
            std::string perr;
            if (okOv && !ovText.empty() && jsonx::parse(ovText, ov, &perr) && ov.isObject()) {
                modbus_.ApplyOverrides(ov);
                Logger::Instance().Info("acq_params.json applied on top of modbus.json");
            }
        }
        flow_.SetModbus(&modbus_);
        modbus_.Start();
    }

    // 2026-12-01: 自动时序（及其实时步骤回填）已删；这里只留日志回调。
    flow_.SetLogCallback([this](const std::string& t) { router_.Log(t); });

    flow_.AcquireStart();
    // 手动阶段也要能落报告：引擎一起来就开一份 rpt CSV（data\rpt_<时间戳>.csv），
    // 界面的「保存记录并出报告」随时把它收起再换新的。只写文件，不发任何 PLC 指令；
    // 打不开也只记日志，不影响采集。
    if (!flow_.StartReportCsv().empty()) {
        Logger::Instance().Info("report CSV armed for the manual phase");
    }
    running_ = true;
    Logger::Instance().Info("acquisition started (simulate=" + std::string(dev_.Simulate() ? "true" : "false") +
                            ", write_enabled=" + std::string(dev_.WriteEnabled() ? "true" : "false") + ")");
    return true;
}

void CoreEngine::Stop() {
    std::lock_guard<std::mutex> lk(apiMu_);
    if (!running_.load()) return;
    running_ = false;
    util::Logger::Instance().Info("core stop requested");
    // 停机顺序不能换：停自动化并 join → 清空设备请求 → 关串口。
    auto_.StopAndJoin();
    bus_.Stop();
    modbus_.Stop();
    flow_.AcquireStop();
    flow_.StopTest();
    // 2026-12-06：CSV 改为攒批落盘，停机时先把内存里的行写完再收尾。
    flow_.FlushCsv();
    dev_.Close();
    util::Logger::Instance().Info("================ core stop ================");
    // 日志是后台线程攒批写的：最后这条之后必须排空，否则退出时丢最后几行。
    util::Logger::Instance().Shutdown();
}

std::string CoreEngine::Call(const std::string& requestJson) {
    std::lock_guard<std::mutex> lk(apiMu_);
    if (!running_.load()) {
        return "{\"ok\":false,\"error\":\"core not started\"}";
    }
    return router_.HandleRequest(requestJson);
}

std::string CoreEngine::SnapshotJson() { return Call("{\"cmd\":\"snapshot\"}"); }
std::string CoreEngine::StateJson() { return Call("{\"cmd\":\"state\"}"); }
std::string CoreEngine::ConfigJson() { return Call("{\"cmd\":\"config\"}"); }
std::string CoreEngine::LogsJson(long long since) {
    return Call("{\"cmd\":\"logs\",\"since\":" + std::to_string(since) + "}");
}

bool CoreEngine::SaveIniValues(const std::vector<std::pair<std::string, std::string>>& kvs,
                               std::string& err) {
    using util::Logger;
    std::lock_guard<std::mutex> lk(apiMu_);
    // 内存先改、再落盘；写盘失败不回滚内存，只报错并记日志（下次启动以文件为准）。
    if (!ini_.Save(kvs, err)) {
        Logger::Instance().Error("IniSetting save failed: " + err);
        return false;
    }
    Logger::Instance().Info("IniSetting saved: " + std::to_string(kvs.size()) + " key(s) -> " + ini_.Path());
    return true;
}

std::string CoreEngine::IniJson() {
    std::lock_guard<std::mutex> lk(apiMu_);
    // count / values / basic / position / test 的组装在 config::IniStore::View。
    jsonx::Value root = jsonx::Value::MakeObject();
    root.set("ok", true);
    root.set("data", ini_.View());
    return root.dump(false, true);
}

std::string CoreEngine::TrendJson(const std::string& source) {
    // 只做转调：找文件、认表头、拼点集都在 src/trend/trend_store.cpp。
    std::lock_guard<std::mutex> lk(apiMu_);
    return trend::LoadLatest(source);
}

std::string CoreEngine::TrendFileJson(const std::wstring& filePath) {
    std::lock_guard<std::mutex> lk(apiMu_);
    return trend::LoadFile(filePath);
}

// ======================= 自动化流程（src/auto/ 接线）=======================
// 这一层是 auto 模块与设备的唯一接缝：
//   - auto 模块只给"动作名"，不认 D 寄存器；
//   - 所有写都进 DevBus 队列，由设备线程串行执行；
//   - 停止收尾用的 SAFETY 档插队首，普通动作（OPS）排在后面。
namespace {

bool ParseAutoAddr(const std::string& text, bool hexMode, unsigned int& out) {
    out = 0;
    if (text.empty()) return false;
    const int base = hexMode ? 16 : 10;
    char* end = nullptr;
    const unsigned long v = std::strtoul(text.c_str(), &end, base);
    if (end == text.c_str() || (end && *end != '\0')) return false;
    out = static_cast<unsigned int>(v & 0xFFFF);
    return true;
}

std::string UpperAscii(std::string s) {
    for (char& c : s) c = static_cast<char>(std::toupper(static_cast<unsigned char>(c)));
    return s;
}

} // namespace

void CoreEngine::WireAutoHooks() {
    autoflow::FlowHooks h;
    h.act = [this](const autoflow::FlowStep& s, bool safety) { return RunAutoAction(s, safety); };
    h.channel = [this](const std::string& name, double& v) { return AutoChannel(name, v); };
    // 停止的第一步：把排队里的 OPS / POLL 全作废，避免"停了还在发老动作"。
    h.cancelPending = [this] { bus_.CancelPending(); };
    h.log = [this](const std::string& t) { AutoLog(t); };
    // 流程线程收尾：只把这一场的试验会话和 CSV 收干净，不再自动出 xlsx。
    // 2026-12-06：报告统一由界面按钮触发（Core_GenerateReport → report::BuildExcel）。
    h.onFinish = [this](int phase, const std::string& why) {
        flow_.StopTest();
        flow_.FlushCsv();
        // 本次流程的数据 CSV 名记在 AutoSession 里，界面按它显示"本次流程数据"。
        auto_.NoteRunCsv(flow_.ReportCsvPath());
        AutoLog("AUTO flow finished (phase " + std::to_string(phase) +
                (why.empty() ? "" : ", " + why) + "), data csv closed; report stays manual");
    };
    auto_.Init(h);
}

autoflow::ActResult CoreEngine::RunAutoAction(const autoflow::FlowStep& step, bool safety) {
    autoflow::ActResult r;
    if (step.act.empty()) { r.why = "empty action name"; return r; }
    const business::ActionSpec* sp = autoActions_.Find(step.act);
    if (!sp) { r.why = "unknown action: " + step.act; return r; }

    const std::string upper = UpperAscii(sp->name);
    const device::ReqPrio prio = safety ? device::ReqPrio::Safety : device::ReqPrio::Ops;

    // 本地动作：不发帧，只改引擎自己的状态。
    if (sp->kind == business::ActionKind::Local) {
        if (upper == "START_TEST") {
            // 带流程名开会话：data\test_<FLOW>_<时间>.csv + data\rpt_<FLOW>_<时间>.csv
            flow_.StartTest(auto_.CurrentFlowId());
        } else if (upper == "RESET") {
            flow_.Reset();
        } else if (upper == "STOP_TEST") {
            flow_.StopTest();
        } else {
            r.why = "unsupported local action: " + sp->name;
            return r;
        }
        r.ok = true;
        return r;
    }

    const bool hexMode = dev_.PlcAddressEncoding() != "bcd";
    unsigned int addr = 0;
    if (!ParseAutoAddr(sp->reg, hexMode, addr)) { r.why = "bad register: " + sp->reg; return r; }

    if (sp->kind == business::ActionKind::Word) {
        const unsigned int value = step.valueSet ? step.value : sp->value;
        const device::DevResult res = bus_.Write("auto:" + sp->name, addr, value, prio);
        r.ok = res.ok;
        r.why = res.ok ? std::string() : res.why;
        // 收尾寄存器同时要收掉本进程的试验会话：
        //   001F（回原点，旧 Form1D 结尾）与 001E（测试结束，旧 Form8B..8E 结尾）都会结束本次会话。
        if (r.ok && (upper == "STOP_TEST" || upper == "TEST_END")) flow_.StopTest();
        return r;
    }

    // Batch：words 由流程定义给（定位坐标等），空着就是配置漏了，直接失败而不是猜。
    if (step.words.empty()) { r.why = "batch action needs words: " + step.act; return r; }
    const device::DevResult res = bus_.WriteBatch("auto:" + sp->name, addr, step.words, prio);
    r.ok = res.ok;
    r.why = res.ok ? std::string() : res.why;
    return r;
}

bool CoreEngine::AutoChannel(const std::string& name, double& out) const {
    if (name.empty()) return false;
    const DetectData d = flow_.LastData();
    const auto it = d.channels.find(name);
    if (it != d.channels.end()) { out = it->second; return true; }
    // 状态位别名：旧 Form1D 的两组字符位判据
    if (name == "ackTemp") { out = d.ackTemp ? 1.0 : 0.0; return true; }
    if (name == "ackHeat") { out = d.ackHeat ? 1.0 : 0.0; return true; }
    if (name == "ackSample") { out = d.ackSample ? 1.0 : 0.0; return true; }
    if (name == "out1") { out = d.out1 ? 1.0 : 0.0; return true; }
    if (name == "out2") { out = d.out2 ? 1.0 : 0.0; return true; }
    if (name == "out3") { out = d.out3 ? 1.0 : 0.0; return true; }
    if (name == "statusLimitRaw") { out = static_cast<double>(d.statusLimitRaw); return true; }
    if (name == "statusOutRaw") { out = static_cast<double>(d.statusOutRaw); return true; }
    if (name == "pressure") { out = d.pressure; return true; }
    if (name == "flow") { out = d.flow; return true; }
    if (name == "temperature") { out = d.temperature; return true; }
    return false;
}

void CoreEngine::AutoLog(const std::string& text) {
    // CommandRouter::Log 本身已经写日志文件 + 界面日志环，这里不要再写一遍。
    router_.Log(text);
}

bool CoreEngine::StartAutoFlow(const std::string& flowId, std::string& err) {
    if (!running_.load()) { err = "core not started"; return false; }
    // 自动化流程是操作员手动点"开始"才跑的一条流程，本身不含点火/喷油这类动作，
    // 所以不再要求 simulate=true，也不再挂一个总开关：谁需要就跑，设备忙就拒。
    // 设备忙不忙只由设备线程说了算：它在执行读写/批量写时置位，别处只读这个值。
    if (bus_.Busy()) { err = "设备忙：" + bus_.BusyInfo(); return false; }
    // 流程表有没有这条、启用没启用、是不是已有一条在跑，都由 AutoSession 判断。
    return auto_.Start(flowId, err);
}

bool CoreEngine::ReloadAutoCatalog(std::string& err) {
    if (!running_.load()) { err = "core not started"; return false; }
    return auto_.Reload(auto_.Path(), ini_.Values(), err);
}

void CoreEngine::StopAutoFlow() {
    if (!auto_.Busy()) return;
    AutoLog("AUTO stop requested by user");
    auto_.RequestStop();
}

// 2026-12-06：BuildAutoReport / ReapReportThreads / JoinReportThreads 已整体删除。
// 流程结束只关会话与 CSV（见 WireAutoHooks 的 onFinish），报告只由界面按钮生成。

jsonx::Value CoreEngine::AutoState() const {
    // 自动化自己的状态（busy / run / flowId / dataCsv / flows）由 AutoSession 拼；
    // 核心只补它自己知道的两件事：这是不是仿真、设备线程忙不忙。
    jsonx::Value v = jsonx::Value::MakeObject();
    v.set("ok", true);
    v.set("simulation", dev_.Simulate());
    const jsonx::Value autoState = auto_.State();
    for (const auto& kv : autoState.members()) v.set(kv.first, kv.second);
    v.set("deviceBusy", bus_.Busy());
    v.set("deviceBusyInfo", bus_.BusyInfo());
    return v;
}
