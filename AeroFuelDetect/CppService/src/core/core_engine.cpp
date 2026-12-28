#include "config/config_bundle.h"
#include "core_engine.h"
#include "business/result_table.h"
// 设备门面在这里落地：头文件里只做前置声明，设备实现只在 .cpp 里出现。
#include "device/plc/device_bus.h"
#include "device/modbus/modbus_hub.h"
#include <windows.h>
#include <vector>
#include "serial/serial_port.h"
#include "util/fileio.h"
#include "util/logger.h"
#include "util/paths.h"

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

// 试验参数文件（IniSetting.ini）归 WPF：<bin>\Ui\config。C++ 不再读它。

} // namespace


CoreEngine& CoreEngine::Instance() {
    static CoreEngine engine;   // lives as long as the DLL stays loaded
    return engine;
}

// 设备模块注册表：新加一个 COM 口/总线，只在这里多注册一行。
// 顺序 = Load/Open/Start 顺序；Stop 时非 plc 模块先停，plc（串口）最后关。
// 两个设备都是"门面自己管实现"：Engine 拿到的只是 DeviceModule*，看不到
// fuel_device / modbus_tcp 的实现头（那些只在各自的 .cpp 里出现）。
CoreEngine::CoreEngine() {
    std::string buildError;
    bus_.reset(new plc::DevBus());
    if (bus_->Build(buildError)) {
        modules_.push_back(bus_->Module());   // COM2 / PLC
    }
    modbus_.reset(new modbus::ModbusHub());
    modules_.push_back(modbus_.get());        // 以太网模块（Modbus TCP）
}

CoreEngine::~CoreEngine() { Stop(); }

bool CoreEngine::Start(const std::string& cfgPathHint, std::string& err) {
    std::lock_guard<std::mutex> lk(apiMu_);
    if (running_.load()) return true;
    // 门面没建好就直接失败：绝不"少一个模块还能降级跑"，那样现场会以为 PLC 只是没响应。
    if (!bus_ || !bus_->Module()) { err = "device bus: 设备实例未建立（DevBus::Build 失败）"; return false; }
    if (!modbus_) { err = "modbus hub: 未建立"; return false; }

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
    // 2026-12-08：模块日志分目录。串口/总线写自己的 logs，同时 mirror 到引擎日志，
    // 所以 Engine\logs\core_*.log 仍是全量，UI 面板看到的行一条不少。
    util::Logger::SerialLog().Init(util::SerialLogDir(), "serial", false);
    util::Logger::SerialLog().SetMirror(&util::Logger::Instance());
    util::Logger::ModbusLog().Init(util::ModbusLogDir(), "modbus", false);
    util::Logger::ModbusLog().SetMirror(&util::Logger::Instance());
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
    Logger::Instance().Info("COM ports visible: " + platform::EnumeratePorts());

    // 动作名必须全局唯一：重名说明两个模块都想接同一个按钮，直接启动失败，
    // 免得现场"点一下两个设备都动"。
    {
        std::map<std::string, std::string> owner;
        for (auto* m : modules_) {
            for (const std::string& a : m->ActionNames()) {
                const std::string key = a;
                auto it = owner.find(key);
                if (it != owner.end()) {
                    err = "动作名重复：\"" + a + "\" 同时登记在 " + it->second +
                          " 与 " + m->Name() + "，启动中止";
                    Logger::Instance().Error(err);
                    return false;
                }
                owner[key] = m->Name();
            }
        }
        Logger::Instance().Info("action names: " + std::to_string(owner.size()) +
                                " registered from " + std::to_string(modules_.size()) + " module(s)");
    }

    // 各模块只读自己那段配置、自己开端口；Engine 不解释任何模块配置。
    for (auto* m : modules_) {
        if (!m->LoadConfig(cfg, err)) {
            Logger::Instance().Error(std::string(m->Name()) + " config failed: " + err);
            return false;
        }
    }
    for (auto* m : modules_) {
        if (!m->Open())
            Logger::Instance().Warn(std::string(m->Name()) +
                                    " open failed - continuing degraded (simulate=true runs without hardware)");
    }
    if (!flow_.Init(cfg, err)) {
        Logger::Instance().Error("flow init failed: " + err);
        return false;
    }

    // 试验参数（原 IniSetting.ini）完全归 WPF：C++ 不读文件、也不再接收推送。
    // 报告与 Excel 全部由 WPF 生成，C++ 不再写任何 CSV。

    router_.Init(&flow_);

    // ---------------- 自动化模块接线 ----------------
    // 设备线程：串口句柄从此只归它。auto / 采集 / 手动一律投请求，不再直连设备。
    // 设备实例在 DevBus::Build 时就建好了，这里只上线它的线程。
    {
        std::string busErr;
        if (!bus_->Start(busErr)) {
            Logger::Instance().Error("device bus start failed: " + busErr);
            return false;
        }
    }
    // 手动动作与采集轮询也改投队列：从这一刻起只有设备线程碰串口。
    router_.SetBus(bus_.get());
    flow_.SetBus(bus_.get());

    // Ethernet I/O modules (Modbus TCP): 配置已由 ModbusHub::Init 读自己的 Modbus\config\modbus.json，
    // 这里只做接线 + 启动。引擎不再读界面写的任何文件（唯一来源就是 modbus.json，
    // 界面要改就改这一份，改完重启生效）。
    if (cfg.get("modbus_tcp").isObject()) {
        flow_.SetModbus(modbus_.get());
    }

    // 各模块起自己的线程（PLC 的线程是 DevBus，已在上面上线）。
    for (auto* m : modules_) {
        std::string startErr;
        if (!m->Start(startErr)) {
            Logger::Instance().Error(std::string(m->Name()) + " start failed: " + startErr);
            return false;
        }
    }

    // 快照附带各模块的一行状态（UI 只做展示，协议字段保持扁平结构不变）。
    router_.SetModules(&modules_);

    // 提交路径上线：一条分发线程 + 结果槽表复位。此后界面动作走 Core_Submit，
    // 入队即返回；读接口不经过这里，也不经过 apiMu_。
    ResultTable::Instance().Reset();
    router_.StartDispatch();

    // 2026-12-01: 自动时序（及其实时步骤回填）已删；这里只留日志回调。
    flow_.SetLogCallback([this](const std::string& t) { router_.Log(t); });

    flow_.AcquireStart();
    running_ = true;
    Logger::Instance().Info("acquisition started (simulate=" + std::string(bus_->Simulate() ? "true" : "false") +
                            ", write_enabled=" + std::string(bus_->WriteEnabled() ? "true" : "false") + ")");
    return true;
}

void CoreEngine::Stop() {
    std::lock_guard<std::mutex> lk(apiMu_);
    if (!running_.load()) return;
    running_ = false;
    util::Logger::Instance().Info("core stop requested");
    // 停机顺序不能换：先停分发线程（把未处理的任务判失效）→ 清空设备请求 →
    // 停各模块线程 → 停采集 → 关串口（plc 模块最后）。
    router_.StopDispatch();
    bus_->Stop();
    for (auto* m : modules_) {
        if (std::string(m->Name()) != "plc") m->Stop();
    }
    flow_.AcquireStop();
    flow_.StopTest();
    for (auto* m : modules_) {
        if (std::string(m->Name()) == "plc") m->Stop();
    }
    util::Logger::Instance().Info("================ core stop ================");
    // 日志是后台线程攒批写的：最后这条之后必须排空，否则退出时丢最后几行。
    util::Logger::ModbusLog().Shutdown();
    util::Logger::SerialLog().Shutdown();
    util::Logger::Instance().Shutdown();
}

std::string CoreEngine::Call(const std::string& requestJson) {
    std::lock_guard<std::mutex> lk(apiMu_);
    if (!running_.load()) {
        return "{\"ok\":false,\"error\":\"core not started\"}";
    }
    return router_.HandleRequest(requestJson);
}

// 提交路径：只分配槽 + 入队，立刻返回 token（0 = 被拒）。不持 apiMu_，
// 也不等设备——等待由调用方自己的线程按 token 轮询结果。
unsigned int CoreEngine::Submit(const std::string& requestJson) {
    if (!running_.load()) return 0;
    return router_.Submit(requestJson);
}

// 读接口：纯内存，直读，不与写调用争 apiMu_。动作执行期间读到的只是"上一帧"。
std::string CoreEngine::SnapshotJson() {
    if (!running_.load()) return "{\"ok\":false,\"error\":\"core not started\"}";
    return router_.HandleRequest("{\"cmd\":\"snapshot\"}");
}

std::string CoreEngine::StateJson() {
    if (!running_.load()) return "{\"ok\":false,\"error\":\"core not started\"}";
    return router_.HandleRequest("{\"cmd\":\"state\"}");
}

std::string CoreEngine::LogsJson(long long since) {
    if (!running_.load()) return "{\"ok\":false,\"error\":\"core not started\"}";
    return router_.HandleRequest("{\"cmd\":\"logs\",\"since\":" + std::to_string(since) + "}");
}
