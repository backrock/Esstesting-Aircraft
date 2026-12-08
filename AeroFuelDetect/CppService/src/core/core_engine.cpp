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

    // 试验参数（原 IniSetting.ini）完全归 WPF：C++ 不读文件、也不再接收推送。
    // 报告与 Excel 全部由 WPF 生成，C++ 不再写任何 CSV。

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
    // 停机顺序不能换：清空设备请求 → 关串口。
    bus_.Stop();
    modbus_.Stop();
    flow_.AcquireStop();
    flow_.StopTest();
    dev_.Close();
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

std::string CoreEngine::SnapshotJson() { return Call("{\"cmd\":\"snapshot\"}"); }
std::string CoreEngine::StateJson() { return Call("{\"cmd\":\"state\"}"); }
std::string CoreEngine::ConfigJson() { return Call("{\"cmd\":\"config\"}"); }
std::string CoreEngine::LogsJson(long long since) {
    return Call("{\"cmd\":\"logs\",\"since\":" + std::to_string(since) + "}");
}
