#pragma once
// tools/tools.h — CppService.exe 的"模块测试入口"。
//
// 2026-12-06：main.cpp 不再堆所有分支。每个模块（串口 / Modbus / 引擎 /
// 设备动作 / 探针套件）各有一个 test main：
//     int TestMainXxx(const ToolCtx& c);
// 真正的 wmain 只做参数转码，然后依次问每个模块"这条命令是不是你的"。
// 模块认领返回 0/非 0 的退出码，不认领返回 kNotMine，wmain 接着问下一个。
// 这样每个模块的 main 与真正的 main 参数/返回值同形，只是名字不同。

#include "config/config_bundle.h"
#include "core/core_api.h"
#include "core/core_engine.h"
#include "device/modbus/modbus_hub.h"
#include "device/modbus/modbus_tcp.h"
#include "serial/serial_port.h"
#include "device/plc/hostlink.h"
// 命令行工具是"内部诊断"，允许直接看设备实现（PreviewFrame / CoordToPulse / FuelDevice）；
// 业务层（Router / DetectFlow / Engine）不允许 include 这个头。
#include "device/plc/fuel_device.h"
#include "device/analog/modbus_rtu.h"
#include "selftest.h"
#include "util/fileio.h"
#include "util/json_min.h"
#include "util/logger.h"
#include "util/paths.h"

#include <windows.h>
#include <cctype>
#include <cstdio>
#include <cstdlib>
#include <ctime>
#include <iostream>
#include <map>
#include <string>
#include <vector>

namespace afd {

// 模块 test main 不认领这条命令时的返回值。
constexpr int kNotMine = 1000;

struct ToolCtx {
    std::vector<std::string> args;   // 不含 argv[0]
    std::string arg1;                // args[0]
    std::string cfgPath;             // 参数里出现的 *.json（可为空 => 默认配置）
};

extern HANDLE g_stopEvent;
BOOL WINAPI ConsoleCtrlHandler(DWORD type);

// ---- 公共小工具（tool_common.cpp）----
std::string ExeDir();
bool LoadBundleRoot(const std::string& cfgHint, jsonx::Value& root, std::string& cfgPath, std::ostream& os);
bool LoadConfigRoot(const std::string& cfgHint, jsonx::Value& root, std::string& cfgPath);
std::string ReadAll(const std::string& path, bool& ok);
std::string TimeTag();
std::string LogStamp();
bool OptValue(const std::vector<std::string>& args, const std::string& key, std::string& out);
int ParseIntOr(const std::string& s, int dflt);
unsigned ParseHexOrDec(const std::string& s, unsigned dflt);
std::string DmWordHint(unsigned dm);
void PlcSerialFromConfig(const jsonx::Value& plc, platform::SerialConfig& sc);
bool HasFlag(const std::vector<std::string>& args, const std::string& key);
std::string SafeText(const std::string& s);
omron::HostLinkConfig PlcHostCfg(const jsonx::Value& root, int timeoutMs);
std::string BytesFromHex(const std::string& text);
void PrintHelp();

// 探针日志：统一落 <bin>\Engine\logs\probe_*.log（诊断归引擎侧）。
struct ProbeLog {
    FILE* fp = nullptr;
    std::string path;
    void Open(const std::string& name) {
        util::EnsureDirUtf8(ExeDir() + "\\Engine\\logs");
        path = ExeDir() + "\\Engine\\logs\\" + name + "_" + TimeTag() + ".log";
        fp = util::FopenUtf8(path, "wb");
    }
    void Emit(const std::string& line) const {
        std::cout << line << "\n";
        if (fp) std::fprintf(fp, "%s%s\r\n", LogStamp().c_str(), line.c_str());
    }
    ~ProbeLog() { if (fp) std::fclose(fp); }
};

// ---- 串口模块（tool_serial.cpp）----
// main.cpp 只有在命令行带 --allow-raw-write 时才置 true；原始地址写入全部看这个。
extern bool g_allowRawWrite;
int ProbePlcDm(const std::string& cfgHint, unsigned addr, unsigned count, int timeoutMs);
// A/B/D/E/G 五块一次读完 → 12 路温度、加权字拆位、内置 AI200~203（按 D0600 量程换算）、
// 执行标志/执行步、位置标志/点击、坐标字、脉冲参数与运动学估算；落 log + csv。
int DmMapProbe(const std::string& cfgHint, int timeoutMs);
int ProbeRtu(const std::string& cfgHint, const std::string& portOv, int baudOv,
             int slaveFrom, int slaveTo, int timeoutMs);
std::string PairedStopAct(const std::string& act);
int PlcWriteOnce(const std::string& cfgHint, unsigned addr, unsigned value, int timeoutMs);
int ProbeAdamAscii(const std::string& cfgHint, const std::string& portOv, int baudOv,
                   int from, int to, int timeoutMs);
int ProbeRtuSweep(const std::string& cfgHint, const std::string& portOv, int from, int to,
                  int timeoutMs, bool fastOnly);

struct ReplayFrame {
    std::string bytes;
    std::string why;
    int kind = 0;    // 0 = modbus rtu（带 CRC 校验）, 1 = hostlink ascii, 2 = adam ascii
    int unit = 0;
};
ReplayFrame MakeRtuFrame(int unit, int fc, unsigned addr, unsigned count, const std::string& why);
bool BuildReplaySet(const std::string& name, std::vector<ReplayFrame>& out, std::string& err);

struct ReplayOpts {
    std::string set = "legacy";
    std::string port;
    std::string base = "analog";
    int baud = 0;
    int dataBits = 0;
    int stopBits = 0;
    char parity = 0;
    int timeoutMs = 500;
    int gapMs = 30;
    std::string extraHex;
};
int ProbeReplay(const std::string& cfgHint, const ReplayOpts& o);

int TestMainSerial(const ToolCtx& c);

// ---- Modbus 模块（tool_modbus.cpp）----
int ProbeModbus(const std::string& cfgHint);
int ProbePlcScan(const std::string& cfgHint, unsigned from, unsigned to, int timeoutMs);
int ProbePlcIo(const std::string& cfgHint, unsigned from, unsigned to, int timeoutMs);
int ProbePlcAi(const std::string& cfgHint, int timeoutMs);
int ProbeInterlock(const std::string& cfgHint, int timeoutMs);

int TestMainModbus(const ToolCtx& c);

// ---- 引擎/诊断（tool_engine.cpp）----
int RunDiag(const std::string& cfgHint);
int TestMainEngine(const ToolCtx& c);

// ---- 设备动作（tool_device.cpp）----
int TestMainDevice(const ToolCtx& c);

// ---- 探针套件（tool_probe.cpp）----
struct ProbeEntry {
    const char* key;
    const char* title;
    int (*run)(const std::string&);
    bool manual;   // true = 不进批量巡检，只能 --probe <key> 手动跑
};
struct ProbeStateRow {
    std::string status;   // confirmed / failed
    std::string when;
    std::string note;
};
std::string ProbeStatePath();
std::map<std::string, ProbeStateRow> LoadProbeState();
const ProbeEntry* FindProbe(const std::string& key);
int PrintProbeState();
void SetProbeState(const std::string& key, const std::string& status, const std::string& note);
int RunProbeAll(const std::string& cfgPath, bool force);
int TestMainProbe(const ToolCtx& c);

} // namespace afd
