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
#include "report/report_build.h"

namespace {

std::string ToUtf8W(const std::wstring& w) {
    if (w.empty()) return std::string();
    const int n = WideCharToMultiByte(CP_UTF8, 0, w.c_str(), static_cast<int>(w.size()),
                                      nullptr, 0, nullptr, nullptr);
    std::string s(static_cast<size_t>(n > 0 ? n : 0), '\0');
    if (n > 0) WideCharToMultiByte(CP_UTF8, 0, w.c_str(), static_cast<int>(w.size()),
                                   &s[0], n, nullptr, nullptr);
    return s;
}

std::wstring ToWide(const std::string& s) {
    if (s.empty()) return std::wstring();
    const int n = MultiByteToWideChar(CP_UTF8, 0, s.c_str(), static_cast<int>(s.size()), nullptr, 0);
    std::wstring w(static_cast<size_t>(n > 0 ? n : 0), L'\0');
    if (n > 0) MultiByteToWideChar(CP_UTF8, 0, s.c_str(), static_cast<int>(s.size()), &w[0], n);
    return w;
}

// Directory of the loaded DLL (not the host exe), so config/logs/data always sit
// next to CommonLib.dll inside the WPF output folder.
std::string ModuleDir() {
    wchar_t buf[MAX_PATH] = {0};
    HMODULE mod = GetModuleHandleW(L"CommonLib.dll");
    if (!mod) mod = GetModuleHandleW(nullptr);
    GetModuleFileNameW(mod, buf, MAX_PATH);
    const std::string path = ToUtf8W(buf);
    const size_t slash = path.find_last_of("\\/");
    return slash == std::string::npos ? std::string(".") : path.substr(0, slash);
}

bool IsRelative(const std::string& p) {
    if (p.empty()) return true;
    if (p.size() > 1 && (p[1] == ':')) return false;      // "D:\..."
    if (p.rfind("\\\\", 0) == 0) return false;            // UNC
    return p[0] != '\\' && p[0] != '/';
}

std::string Join(const std::string& a, const std::string& b) {
    if (a.empty()) return b;
    if (b.empty()) return a;
    const char last = a.back();
    if (last == '\\' || last == '/') return a + b;
    return a + "\\" + b;
}

std::string ParentDir(const std::string& path) {
    const size_t slash = path.find_last_of("\\/");
    return slash == std::string::npos ? std::string(".") : path.substr(0, slash);
}

std::string ReadText(const std::string& path, bool& ok) {
    ok = false;
    FILE* fp = util::FopenUtf8(path, "rb");
    if (!fp) return std::string();
    std::string text;
    char buf[4096];
    size_t n = 0;
    while ((n = std::fread(buf, 1, sizeof(buf), fp)) > 0) text.append(buf, n);
    std::fclose(fp);
    ok = true;
    return text;
}

std::string ResolveConfigPath(const std::string& hint) {
    if (!hint.empty()) {
        bool ok = false;
        ReadText(hint, ok);
        if (ok) return hint;
    }
    const std::string dir = ModuleDir();
    const std::string candidates[] = {
        Join(dir, "config\\service.json"),
        Join(dir, "service.json"),
        "config\\service.json",
    };
    for (const std::string& c : candidates) {
        bool ok = false;
        ReadText(c, ok);
        if (ok) return c;
    }
    return Join(dir, "config\\service.json");
}

// IniSetting.ini lives next to the DLL (copied into config\ by both build.ps1
// and the WPF csproj), the same way the old bench kept it beside the exe.
std::string ResolveIniPath(const jsonx::Value& cfg) {
    std::string p = cfg.get("ini_file").asString("config\\IniSetting.ini");
    if (IsRelative(p)) p = Join(ModuleDir(), p);
    return p;
}

bool LooksNumeric(const std::string& s) {
    if (s.empty()) return false;
    for (char c : s) {
        if (!(std::isdigit(static_cast<unsigned char>(c)) || c == '-' || c == '+' || c == '.')) return false;
    }
    return true;
}

// ---------------- trend helpers (legacy CSV + synthetic curve) ----------------
struct HistRow { double t = 0, p = 0, ti = 0, f = 0; };

void CollectCsvW(const std::wstring& dir, int depth, std::vector<std::string>& out) {
    if (depth > 3) return;
    WIN32_FIND_DATAW fd;
    HANDLE h = FindFirstFileW((dir + L"\\*").c_str(), &fd);
    if (h == INVALID_HANDLE_VALUE) return;
    do {
        const std::wstring name = fd.cFileName;
        if (name == L"." || name == L"..") continue;
        const std::wstring full = dir + L"\\" + name;
        if (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) {
            CollectCsvW(full, depth + 1, out);
        } else if (full.size() > 4 && _wcsicmp(full.c_str() + full.size() - 4, L".csv") == 0) {
            out.push_back(ToUtf8W(full));
        }
    } while (FindNextFileW(h, &fd));
    FindClose(h);
}

std::vector<std::string> TrimSplit(const std::string& line) {
    std::vector<std::string> out;
    std::string cur;
    for (char c : line) {
        if (c == ',') { out.push_back(cur); cur.clear(); }
        else if (c != '\r' && c != '\n' && c != '"') cur.push_back(c);
    }
    out.push_back(cur);
    for (auto& f : out) {
        while (!f.empty() && (f.front() == ' ' || f.front() == '\t')) f.erase(f.begin());
        while (!f.empty() && (f.back() == ' ' || f.back() == '\t')) f.pop_back();
    }
    return out;
}

// Legacy RYdata CSV: TDATE, Time, T1..T7, T进口水温, T出口水温, 水L/min, W,
// KW/M2, KPA, T液体温度, 液体流量L/min  -> pressure kPa, thermocouple average,
// liquid flow. Only rows that actually carry a signal are kept.
bool ParseLegacyCsv(const std::string& path, std::vector<HistRow>& rows) {
    bool ok = false;
    const std::string text = ReadText(path, ok);
    if (!ok || text.empty()) return false;

    std::vector<HistRow> all;
    size_t pos = 0;
    int lineNo = 0;
    while (pos < text.size()) {
        size_t eol = text.find('\n', pos);
        if (eol == std::string::npos) eol = text.size();
        const std::string line = text.substr(pos, eol - pos);
        pos = eol + 1;
        if (++lineNo == 1) continue;                     // header
        const auto f = TrimSplit(line);
        if (f.size() < 17) continue;
        HistRow r;
        r.t = std::atof(f[1].c_str());
        double sum = 0, cnt = 0;
        for (int i = 2; i <= 8; ++i) {
            const double v = std::atof(f[i].c_str());
            if (std::fabs(v) > 1e-6) { sum += v; cnt += 1; }
        }
        r.ti = cnt > 0 ? sum / cnt : std::atof(f[15].c_str());
        r.p = std::atof(f[14].c_str());                  // kPa
        r.f = std::atof(f[16].c_str());                  // L/min
        all.push_back(r);
    }

    int live = 0;
    for (const auto& r : all) {
        if (std::fabs(r.p) + std::fabs(r.ti) + std::fabs(r.f) > 1e-6) ++live;
    }
    if (live < 30) return false;                          // placeholder recording
    rows.swap(all);
    return !rows.empty();
}

// Session CSV written by the acquisition loop during a real run:
// idx,timestamp_ms,local_time,elapsed_ms,run,t1_c,t2_c,pressure,flow,alarm,...
// Pressure is already bar, so no kPa conversion applies.
bool ParseSessionCsv(const std::string& path, std::vector<HistRow>& rows, int minLive, bool onlyRun) {
    bool ok = false;
    const std::string text = ReadText(path, ok);
    if (!ok || text.empty()) return false;

    int iTs = -1, iT1 = -1, iP = -1, iF = -1, iOk = -1, iRun = -1;
    std::vector<HistRow> all;
    std::vector<long long> stamped;                 // wall clock per kept row
    size_t pos = 0;
    while (pos < text.size()) {
        size_t eol = text.find('\n', pos);
        if (eol == std::string::npos) eol = text.size();
        const std::string line = text.substr(pos, eol - pos);
        pos = eol + 1;
        const auto f = TrimSplit(line);

        // The header line starts with "idx". Older files repeat it after every
        // restart, so every occurrence only refreshes the column map.
        if (!f.empty() && f[0] == "idx") {
            iTs = iT1 = iP = iF = iOk = iRun = -1;
            for (size_t i = 0; i < f.size(); ++i) {
                if (f[i] == "timestamp_ms") iTs = static_cast<int>(i);
                else if (f[i] == "t1_c") iT1 = static_cast<int>(i);
                else if (f[i] == "pressure") iP = static_cast<int>(i);
                else if (f[i] == "flow") iF = static_cast<int>(i);
                else if (f[i] == "plc_ok") iOk = static_cast<int>(i);
                else if (f[i] == "run") iRun = static_cast<int>(i);
            }
            if (iTs < 0 || iT1 < 0 || iP < 0 || iF < 0) return false;  // not ours
            continue;
        }
        if (iTs < 0) continue;                                        // preamble junk
        const int maxIdx = std::max(std::max(iTs, iT1), std::max(iP, iF));
        if (static_cast<int>(f.size()) <= maxIdx) continue;
        HistRow r;
        r.ti = std::atof(f[iT1].c_str());
        r.p = std::atof(f[iP].c_str());
        r.f = std::atof(f[iF].c_str());
        // Rows written outside a test carry zeroed channels; they would draw a
        // flat 0 line at the start/end of the run, so skip them. A lost PLC also
        // leaves t1_c at 0 while stale pressure/flow values stay behind, so the
        // thermocouple reading is the validity gate.
        if (std::fabs(r.p) + std::fabs(r.ti) + std::fabs(r.f) <= 1e-6) continue;
        if (!(r.ti > 1.0)) continue;
        // Stale channels survive a lost PLC link; the plc_ok flag marks those rows.
        if (iOk >= 0 && static_cast<int>(f.size()) > iOk && f[iOk] != "1") continue;
        // In a continuous file, only the rows taken while a test was running belong
        // to "the last test"; idle rows would flatten the curve with unrelated data.
        if (onlyRun && iRun >= 0 && static_cast<int>(f.size()) > iRun && f[iRun] != "1") continue;
        all.push_back(r);
        stamped.push_back(static_cast<long long>(std::atof(f[iTs].c_str())));
    }
    if (static_cast<int>(all.size()) < minLive) return false;

    // The x axis is derived from the wall clock: elapsed_ms stays 0 outside a
    // test, so it cannot be used for the continuous acquisition file.
    const long long t0 = stamped.front();
    for (size_t i = 0; i < all.size(); ++i) {
        all[i].t = static_cast<double>(stamped[i] - t0) / 1000.0;
    }
    rows.swap(all);
    return !rows.empty();
}

std::string BaseNameOf(const std::string& path) {
    const size_t p = path.find_last_of("\\/");
    return p == std::string::npos ? path : path.substr(p + 1);
}

bool StartsWithNoCase(const std::string& s, const char* prefix) {
    const size_t n = std::strlen(prefix);
    return s.size() >= n && _strnicmp(s.c_str(), prefix, n) == 0;
}

std::string ToLowerAscii(std::string s) {
    for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return s;
}

unsigned long long FileWriteTime(const std::string& path) {
    WIN32_FILE_ATTRIBUTE_DATA fa{};
    if (!GetFileAttributesExW(ToWide(path).c_str(), GetFileExInfoStandard, &fa)) return 0;
    return (static_cast<unsigned long long>(fa.ftLastWriteTime.dwHighDateTime) << 32) |
           fa.ftLastWriteTime.dwLowDateTime;
}

void SessionDirCandidates(std::vector<std::string>& dirs) {
    const std::string base = ModuleDir();
    dirs.push_back(Join(base, "data"));
    dirs.push_back(Join(ParentDir(base), "bin\\data"));
    dirs.push_back(Join(ParentDir(base), "data"));
}

// Newest test_*.csv first, then newest acq_*.csv: a finished run beats raw
// continuous acquisition, which beats a benchmark recording.
bool CollectSessionRows(std::vector<HistRow>& rows, std::string& usedFile) {
    std::vector<std::string> dirs;
    SessionDirCandidates(dirs);
    std::vector<std::string> files;
    for (const auto& d : dirs) {
        const std::wstring w = ToWide(d);
        if (!w.empty()) CollectCsvW(w, 0, files);
    }
    std::sort(files.begin(), files.end(), [](const std::string& a, const std::string& b) {
        return FileWriteTime(a) > FileWriteTime(b);
    });

    for (const char* prefix : {"test_", "acq_"}) {
        // An aborted test leaves a handful of rows; raw acquisition needs a bit
        // more before it is worth showing as a curve, otherwise the synthetic
        // six-minute curve is the better placeholder.
        const int minLive = StartsWithNoCase(prefix, "test_") ? 10 : 30;
        const bool onlyRun = !StartsWithNoCase(prefix, "test_");
        for (const auto& f : files) {
            if (!StartsWithNoCase(BaseNameOf(f), prefix)) continue;
            std::vector<HistRow> parsed;
            if (ParseSessionCsv(f, parsed, minLive, onlyRun)) {
                rows.swap(parsed);
                usedFile = f;
                return true;
            }
        }
    }
    return false;
}

std::vector<HistRow> SimulateTrend() {
    std::vector<HistRow> rows;
    const double pi = 3.14159265358979;
    for (int i = 0; i <= 360; ++i) {
        const double t = static_cast<double>(i);
        auto noise = [&](double amp) {
            const double x = std::sin(i * 12.9898) * 43758.5453;
            return (x - std::floor(x) - 0.5) * 2.0 * amp;
        };
        HistRow r;
        r.t = t;
        // chamber temperature: ambient -> ramp -> hold around 980 C
        if (t < 5) r.ti = 25;
        else if (t < 150) r.ti = 25 + 955 * std::pow((t - 5) / 145.0, 0.8);
        else if (t < 300) r.ti = 980 + 18 * std::sin(t / 9.0) + noise(6);
        else r.ti = 980 - (t - 300) * 9 + noise(10);
        // fuel pressure 0 -> 1.0 bar
        r.p = t < 20 ? 0.05 * t : std::min(1.0, 1.0 + 0.02 * std::sin(t / 14.0)) + noise(0.02);
        // liquid flow 0 -> 7.75 L/min
        r.f = t < 60 ? 7.75 * (t / 60.0) : 7.75 + noise(0.12);
        (void)pi;
        rows.push_back(r);
    }
    return rows;
}

void TrendDirCandidates(std::vector<std::string>& dirs) {
    const std::string base = ModuleDir();
    dirs.push_back(Join(base, "Assets\\Legacy\\Samples"));
    dirs.push_back(Join(ParentDir(base), "Assets\\Legacy\\Samples"));
    dirs.push_back(Join(base, "..\\Assets\\Legacy\\Samples"));
    dirs.push_back(Join(base, "Assets\\Samples"));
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
    bool cfgOk = false;
    const std::string text = ReadText(cfgPath, cfgOk);
    if (!cfgOk) {
        err = "config not found: " + cfgPath;
        return false;
    }
    jsonx::Value cfg;
    std::string parseErr;
    if (!jsonx::parse(text, cfg, &parseErr)) {
        err = "config JSON error: " + parseErr;
        return false;
    }

    // Relative log/data directories are resolved against the DLL folder (i.e. the
    // WPF output folder) so a changed working directory cannot scatter the files.
    const std::string baseDir = ModuleDir();
    const std::string logDir = cfg.get("log_dir").asString("logs");
    const std::string dataDir = cfg.get("data_dir").asString("data");
    const std::string logAbs = IsRelative(logDir) ? Join(baseDir, logDir) : logDir;
    const std::string dataAbs = IsRelative(dataDir) ? Join(baseDir, dataDir) : dataDir;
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
    Logger::Instance().Info("module dir: " + ModuleDir());
    Logger::Instance().Info("log dir   : " + logAbs);
    Logger::Instance().Info("data dir  : " + dataAbs);
    Logger::Instance().Info("ini file  : " + Join(baseDir, "config\\IniSetting.ini"));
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
    const std::string iniPath = ResolveIniPath(cfg);
    iniPath_ = iniPath;
    ini_.clear();
    std::string iniErr;
    if (util::LoadIni(iniPath, ini_, &iniErr)) {
        Logger::Instance().Info("IniSetting loaded: " + iniPath + " keys=" + std::to_string(ini_.size()));
        // SCANSHUC10 is the planned run length the operator typed on Form1B (5 min).
        const int testMin = util::IniInt(ini_, "SCANSHUC10", 5);
        flow_.SetTestMinutes(testMin > 0 ? testMin : 5);
        Logger::Instance().Info("test length from IniSetting SCANSHUC10: " + std::to_string(testMin) + " min");
    } else {
        Logger::Instance().Warn("IniSetting not loaded: " + iniErr);
    }
    router_.SetIni(&ini_);
    // Report CSV (what the 开始试验 / 停止 buttons record) reads the same ini and
    // the water delta threshold from config report.min_delta_c.
    flow_.SetIni(&ini_);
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
    {
        const std::string catPath = Join(ParentDir(cfgPath), "auto_flows.json");
        if (util::FileExistsUtf8(catPath)) {
            std::string catErr;
            if (autoflow::LoadCatalog(catPath, autoCat_, catErr)) {
                // 旧工程把时长写在 IniSetting.ini（SCANSHUC10 = 分钟，CANSHUA14/15 = 秒），
                // 这里统一折算成毫秒；ini 缺键就保留 JSON 里的 waitMs，不猜。
                for (autoflow::FlowDef& f : autoCat_.flows) {
                    for (autoflow::FlowStep& s : f.steps) {
                        if (s.waitIni.empty()) continue;
                        const int raw = util::IniInt(ini_, s.waitIni, -1);
                        if (raw <= 0) continue;
                        s.waitMs = static_cast<int>(raw * s.waitScale * 1000.0);
                    }
                }
                Logger::Instance().Info("auto flows enabled=" +
                                        std::string(autoCat_.enabled ? "true" : "false") + " ids=[" +
                                        autoflow::ListFlowIds(autoCat_) + "]");
            } else {
                Logger::Instance().Warn("auto_flows.json ignored: " + catErr);
            }
        } else {
            Logger::Instance().Info("no auto_flows.json - automation disabled");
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
            const std::string ovText = ReadText(Join(ModuleDir(), "config\\acq_params.json"), okOv);
            jsonx::Value ov;
            std::string perr;
            if (okOv && !ovText.empty() && jsonx::parse(ovText, ov, &perr) && ov.isObject()) {
                modbus_.ApplyOverrides(ov);
                Logger::Instance().Info("acq_params.json applied on top of service.json");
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
    autoRun_.StopAndJoin();
    bus_.Stop();
    modbus_.Stop();
    flow_.AcquireStop();
    flow_.StopTest();
    dev_.Close();
    util::Logger::Instance().Info("================ core stop ================");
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
    if (iniPath_.empty()) {
        err = "IniSetting.ini path unknown (engine not started)";
        return false;
    }
    std::string e;
    if (!util::SaveIniValues(iniPath_, kvs, &e)) {
        err = e;
        Logger::Instance().Error("IniSetting save failed: " + e);
        return false;
    }
    std::map<std::string, std::string> reload;
    std::string loadErr;
    if (util::LoadIni(iniPath_, reload, &loadErr)) ini_ = reload;
    Logger::Instance().Info("IniSetting saved: " + std::to_string(kvs.size()) + " key(s) -> " + iniPath_);
    return true;
}

std::string CoreEngine::IniJson() {
    std::lock_guard<std::mutex> lk(apiMu_);
    jsonx::Value root = jsonx::Value::MakeObject();
    jsonx::Value values = jsonx::Value::MakeObject();
    for (const auto& kv : ini_) {
        if (LooksNumeric(kv.second)) {
            values.set(kv.first, std::atof(kv.second.c_str()));
        } else {
            values.set(kv.first, kv.second);
        }
    }
    root.set("ok", true);
    jsonx::Value data = jsonx::Value::MakeObject();
    data.set("count", static_cast<int>(ini_.size()));
    data.set("values", values);

    // Named values for the WPF pages, so the forms do not re-implement the key
    // names: basic = Form1B, position = Form1C, test = Form1D.
    jsonx::Value basic = jsonx::Value::MakeObject();
    basic.set("sample_id", util::IniString(ini_, "SCANSHUC1"));
    basic.set("hose_model", util::IniString(ini_, "SCANSHUC2", ""));
    basic.set("temp_c", util::IniDouble(ini_, "SCANSHUC4", 0.0));
    basic.set("humidity_pct", util::IniDouble(ini_, "SCANSHUC5", 0.0));
    basic.set("date", util::IniString(ini_, "SCANSHUC9", ""));
    basic.set("test_minutes", static_cast<int>(util::IniInt(ini_, "SCANSHUC10", 5)));

    jsonx::Value position = jsonx::Value::MakeObject();
    const char* posKeys[8] = {"SCANSHUC11", "SCANSHUC12", "SCANSHUC13", "SCANSHUC14",
                              "SCANSHUC15", "SCANSHUC16", "SCANSHUC17", "SCANSHUC18"};
    const char* posNames[8] = {"temp_cal_h", "temp_cal_d", "heat_cal_h", "heat_cal_d",
                               "sample_h", "sample_d", "safe_move", "heat_capacity"};
    for (int i = 0; i < 8; ++i)
        position.set(posNames[i], static_cast<int>(util::IniInt(ini_, posKeys[i], 0)));

    jsonx::Value test = jsonx::Value::MakeObject();
    test.set("air_velocity", util::IniDouble(ini_, "SCANSHUC21", 0.0));
    test.set("hose_diameter", util::IniDouble(ini_, "SCANSHUC22", 0.0));
    test.set("vibration", util::IniDouble(ini_, "SCANSHUC23", 0.0));
    test.set("vibration2", util::IniDouble(ini_, "SCANSHUC24", 0.0));
    test.set("vibration3", util::IniDouble(ini_, "SCANSHUC25", 0.0));
    test.set("pressure_mpa", util::IniDouble(ini_, "SCANSHUC26", 0.0));
    test.set("flow_lmin", util::IniDouble(ini_, "SCANSHUC27", 0.0));
    test.set("water_in_c", util::IniDouble(ini_, "SCANSHUC28", 0.0));
    test.set("water_rate", util::IniDouble(ini_, "SCANSHUC29", 0.0));

    data.set("basic", basic);
    data.set("position", position);
    data.set("test", test);
    root.set("data", data);
    return root.dump(false, true);
}

std::string CoreEngine::TrendJson(const std::string& source) {
    std::lock_guard<std::mutex> lk(apiMu_);

    std::vector<HistRow> rows;
    std::string usedFile;
    bool sessionOk = false;
    bool legacyOk = false;

    if (source != "sim") {
        // 1) session CSV of a real run (<bin>\data\test_*.csv, else acq_*.csv)
        sessionOk = CollectSessionRows(rows, usedFile);

        // 2) legacy bench recording (RYdata*.csv), used only as a fallback
        if (!sessionOk) {
            std::vector<std::string> dirs;
            TrendDirCandidates(dirs);
            std::vector<std::string> files;
            for (const auto& d : dirs) {
                const std::wstring w = ToWide(d);
                if (!w.empty()) CollectCsvW(w, 0, files);
            }
            // Smallest files in the legacy bench are empty shells; try the biggest first.
            std::sort(files.begin(), files.end(), [](const std::string& a, const std::string& b) {
                WIN32_FILE_ATTRIBUTE_DATA fa{}, fb{};
                GetFileAttributesExW(ToWide(a).c_str(), GetFileExInfoStandard, &fa);
                GetFileAttributesExW(ToWide(b).c_str(), GetFileExInfoStandard, &fb);
                return fa.nFileSizeLow > fb.nFileSizeLow;
            });
            for (size_t i = 0; i < files.size() && i < 8 && !legacyOk; ++i) {
                std::vector<HistRow> parsed;
                if (ParseLegacyCsv(files[i], parsed)) {
                    rows.swap(parsed);
                    usedFile = files[i];
                    legacyOk = true;
                }
            }
        }
    }

    const bool simulated = !(sessionOk || legacyOk);
    if (simulated) {
        rows = SimulateTrend();
        usedFile.clear();
    }

    // Continuous acquisition runs for a whole shift; the chart only needs its tail,
    // otherwise a 6 hour file turns the time axis into unreadable numbers.
    if (sessionOk && StartsWithNoCase(BaseNameOf(usedFile), "acq_") && rows.size() > 2) {
        const double tmax = rows.back().t;
        size_t start = 0;
        while (start < rows.size() && rows[start].t < tmax - 600.0) ++start;
        if (start > 0 && start + 1 < rows.size()) rows.erase(rows.begin(), rows.begin() + static_cast<long>(start));
    }

    // Uniformly thin very long recordings so the JSON stays small.
    if (rows.size() > 2000) {
        std::vector<HistRow> thin;
        thin.reserve(2000);
        const double step = static_cast<double>(rows.size() - 1) / 1999.0;
        for (int i = 0; i < 2000; ++i) thin.push_back(rows[static_cast<size_t>(i * step)]);
        rows.swap(thin);
    }

    jsonx::Value root = jsonx::Value::MakeObject();
    root.set("ok", true);
    jsonx::Value data = jsonx::Value::MakeObject();
    data.set("source", simulated ? "sim" : (sessionOk ? "session" : "legacy"));
    data.set("file", usedFile);
    data.set("count", static_cast<int>(rows.size()));
    jsonx::Value unit = jsonx::Value::MakeObject();
    unit.set("pressure", "bar");
    unit.set("temperature", "C");
    unit.set("flow", "L/min");
    data.set("unit", unit);

    jsonx::Value points = jsonx::Value::MakeArray();
    for (const auto& r : rows) {
        jsonx::Value p = jsonx::Value::MakeObject();
        p.set("t", std::round(r.t * 100.0) / 100.0);
        // legacy CSV pressure is kPa; the session CSV, live path and chart all use bar
        const double bar = sessionOk ? r.p : r.p / 100.0;
        p.set("p", std::round(bar * 1000.0) / 1000.0);
        p.set("ti", std::round(r.ti * 100.0) / 100.0);
        p.set("f", std::round(r.f * 100.0) / 100.0);
        points.push(p);
    }
    data.set("points", points);
    root.set("data", data);
    return root.dump(false, true);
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
    // 流程线程收尾前回调：收数据 CSV、出本次流程的报告。
    h.onFinish = [this](int phase, const std::string& why) { BuildAutoReport(phase, why); };
    autoRun_.Init(h);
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
            flow_.StartTest(autoFlowId_);
            autoSessionOpened_ = !autoFlowId_.empty();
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
    if (!autoCat_.enabled) { err = "automation disabled (config\\auto_flows.json)"; return false; }
    const autoflow::FlowDef* def = autoflow::FindFlow(autoCat_, flowId);
    if (!def) { err = "flow not found: " + flowId; return false; }
    if (!def->enabled) { err = "flow disabled: " + flowId; return false; }
    if (autoRun_.Busy()) { err = "设备忙"; return false; }
    // 每次开始清掉上一次的产物记录，报告/CSV 都按"本次"回填界面。
    {
        std::lock_guard<std::mutex> lk(autoMu_);
        autoFlowId_ = flowId;
        autoDataCsv_.clear();
        autoReportPath_.clear();
        autoReportErr_.clear();
        autoSessionOpened_ = false;
    }
    return autoRun_.Start(*def, err);
}

void CoreEngine::StopAutoFlow() {
    if (!autoRun_.Busy()) return;
    AutoLog("AUTO stop requested by user");
    autoRun_.RequestStop();
}

// 流程线程的最后一步：把本次流程的数据收成一份 CSV，再按流程出一份 xlsx。
// 三种收尾都出报告：正常结束（3）、手动停止（4）、异常（5，文件名带 _ABORT）。
// 报告失败只记日志、把原因回填界面，不影响流程结论，也不阻塞线程池。
void CoreEngine::BuildAutoReport(int phase, const std::string& reason) {
    std::string flowId;
    bool opened = false;
    {
        std::lock_guard<std::mutex> lk(autoMu_);
        flowId = autoFlowId_;
        opened = autoSessionOpened_;
    }
    // 兜底：手动停止 / 异常时流程没走到收尾寄存器，这里把会话和报告 CSV 一起收掉。
    flow_.StopTest();
    const std::string csv = flow_.ReportCsvPath();
    const bool aborted = (phase == 4 || phase == 5);   // Stopped / FatalStop

    if (!opened || flowId.empty()) {
        AutoLog("AUTO report skipped: flow never opened a test session (" + flowId + ")");
        std::lock_guard<std::mutex> lk(autoMu_);
        autoReportErr_ = "no test session";
        return;
    }
    if (csv.empty()) {
        AutoLog("AUTO report skipped: no report CSV (" + flowId + ")");
        std::lock_guard<std::mutex> lk(autoMu_);
        autoReportErr_ = "no report csv";
        return;
    }

    // 8E 旧工程把测试秒数写到 Sheets(1) D4，值取 ini CANSHUA15（默认 180）。
    int seconds = 0;
    if (flowId == "SAMPLE_TEST") {
        seconds = util::IniInt(ini_, "CANSHUA15", 0);
        if (seconds <= 0) seconds = util::IniInt(ini_, "SCANSHUA15", 180);
    }

    AutoLog("AUTO report building: flow=" + flowId + " phase=" + std::to_string(phase) +
            " csv=" + csv + (aborted ? " (aborted)" : ""));
    std::string out, err;
    const int rc = report::BuildAutoReport(ModuleDir(), flowId, csv, std::string(), seconds, aborted, out, err);
    {
        std::lock_guard<std::mutex> lk(autoMu_);
        // 报告生成期间已经开了下一条流程：只留日志，不覆盖新流程的界面字段。
        if (autoFlowId_ != flowId) return;
        autoDataCsv_ = csv;
        if (rc == 0) {
            autoReportPath_ = out;
            autoReportErr_.clear();
        } else {
            autoReportErr_ = err;
        }
    }
    if (rc == 0)
        AutoLog("AUTO report ready: " + out);
    else
        AutoLog("AUTO report failed: " + err);
}

jsonx::Value CoreEngine::AutoState() const {
    jsonx::Value v = jsonx::Value::MakeObject();
    v.set("ok", true);
    v.set("enabled", autoCat_.enabled);
    v.set("busy", autoRun_.Busy());
    v.set("run", autoRun_.State());
    {
        std::lock_guard<std::mutex> lk(autoMu_);
        v.set("flowId", autoFlowId_);
        v.set("dataCsv", autoDataCsv_);
        v.set("reportPath", autoReportPath_);
        v.set("reportError", autoReportErr_);
    }
    jsonx::Value arr = jsonx::Value::MakeArray();
    for (const autoflow::FlowDef& f : autoCat_.flows) {
        jsonx::Value o = jsonx::Value::MakeObject();
        o.set("id", f.id);
        o.set("title", f.title);
        o.set("enabled", f.enabled);
        o.set("steps", static_cast<int>(f.steps.size()));
        arr.push(o);
    }
    v.set("flows", arr);
    return v;
}



