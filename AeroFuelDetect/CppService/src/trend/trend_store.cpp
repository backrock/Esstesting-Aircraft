#include "trend/trend_store.h"

#include <windows.h>
#include <algorithm>
#include <cmath>
#include <cstdlib>
#include <cstring>
#include <vector>

#include "util/json_min.h"
#include "util/paths.h"

// 2026-12-06：以下代码从 core_engine.cpp 原样搬入（行为不变）。
// 只做两件事：从 data\ 或 Assets\Legacy\Samples\ 找 CSV，把行解析成曲线点。
namespace trend {
namespace {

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
            out.push_back(util::ToUtf8(full));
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
bool ParseLegacyCsv(const std::string& path, std::vector<HistRow>& rows, int minLive = 30) {
    bool ok = false;
    const std::string text = util::ReadTextUtf8(path, ok);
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
    if (live < minLive) return false;                     // placeholder recording
    rows.swap(all);
    return !rows.empty();
}

bool IsSessionCsv(const std::string& path) {
    bool ok = false;
    const std::string text = util::ReadTextUtf8(path, ok);
    if (!ok || text.empty()) return false;
    const size_t eol = text.find('\n');
    const auto fields = TrimSplit(text.substr(0, eol));
    return !fields.empty() && fields[0] == "idx";
}

// Session CSV written by the acquisition loop during a real run:
// idx,timestamp_ms,local_time,elapsed_ms,run,t1_c,t2_c,pressure,flow,plc_ok,...
// Pressure is already bar, so no kPa conversion applies.
bool ParseSessionCsv(const std::string& path, std::vector<HistRow>& rows, int minLive, bool onlyRun) {
    bool ok = false;
    const std::string text = util::ReadTextUtf8(path, ok);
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

unsigned long long FileWriteTime(const std::string& path) {
    WIN32_FILE_ATTRIBUTE_DATA fa{};
    if (!GetFileAttributesExW(util::ToWide(path).c_str(), GetFileExInfoStandard, &fa)) return 0;
    return (static_cast<unsigned long long>(fa.ftLastWriteTime.dwHighDateTime) << 32) |
           fa.ftLastWriteTime.dwLowDateTime;
}

void SessionDirCandidates(std::vector<std::string>& dirs) {
    // 2026-12-06：曲线只认引擎自己产的数据（Engine\data）。
    // 旧的 bin\data / 上级 data 是搬迁前的位置，服务端不再回读；旧报告整体归到 Ui\legacy。
    dirs.push_back(util::EngineDataDir());
}

void CollectDataCsvFiles(std::vector<std::string>& files) {
    std::vector<std::string> dirs;
    SessionDirCandidates(dirs);
    for (const auto& d : dirs) {
        const std::wstring w = util::ToWide(d);
        if (!w.empty()) CollectCsvW(w, 0, files);
    }
    std::sort(files.begin(), files.end(), [](const std::string& a, const std::string& b) {
        return FileWriteTime(a) > FileWriteTime(b);
    });
}

// A finalized report contains the complete test timeline; prefer it over a short
// calibration/aborted test_*.csv when showing the historical curve.
bool CollectReportRows(std::vector<HistRow>& rows, std::string& usedFile) {
    std::vector<std::string> files;
    CollectDataCsvFiles(files);
    for (const auto& f : files) {
        if (!StartsWithNoCase(BaseNameOf(f), "rpt_")) continue;
        std::vector<HistRow> parsed;
        if (ParseLegacyCsv(f, parsed)) {
            rows.swap(parsed);
            usedFile = f;
            return true;
        }
    }
    return false;
}

// Newest test_*.csv first, then newest acq_*.csv: a finished run beats raw
// continuous acquisition, which beats a benchmark recording.
bool CollectSessionRows(std::vector<HistRow>& rows, std::string& usedFile) {
    std::vector<std::string> files;
    CollectDataCsvFiles(files);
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
    const std::string base = util::ModuleDir();
    dirs.push_back(util::JoinPath(base, "Assets\\Legacy\\Samples"));
    dirs.push_back(util::JoinPath(util::ParentDirOf(base), "Assets\\Legacy\\Samples"));
    dirs.push_back(util::JoinPath(base, "..\\Assets\\Legacy\\Samples"));
    dirs.push_back(util::JoinPath(base, "Assets\\Samples"));
}

std::string TrendDataJson(std::vector<HistRow>& rows, const std::string& source,
                          const std::string& file, bool pressureIsBar) {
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
    data.set("source", source);
    data.set("file", file);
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
        const double bar = pressureIsBar ? r.p : r.p / 100.0;
        p.set("p", std::round(bar * 1000.0) / 1000.0);
        p.set("ti", std::round(r.ti * 100.0) / 100.0);
        p.set("f", std::round(r.f * 100.0) / 100.0);
        points.push(p);
    }
    data.set("points", points);
    root.set("data", data);
    return root.dump(false, true);
}

} // namespace

std::string LoadLatest(const std::string& source) {
    std::vector<HistRow> rows;
    std::string usedFile;
    bool reportOk = false;
    bool sessionOk = false;
    bool legacyOk = false;

    if (source != "sim") {
        // 1) finalized report (<bin>\data\rpt_*.csv), then raw session CSVs.
        reportOk = CollectReportRows(rows, usedFile);
        if (!reportOk) sessionOk = CollectSessionRows(rows, usedFile);

        // 2) legacy bench recording (RYdata*.csv), used only as a fallback
        if (!reportOk && !sessionOk) {
            std::vector<std::string> dirs;
            TrendDirCandidates(dirs);
            std::vector<std::string> files;
            for (const auto& d : dirs) {
                const std::wstring w = util::ToWide(d);
                if (!w.empty()) CollectCsvW(w, 0, files);
            }
            // Smallest files in the legacy bench are empty shells; try the biggest first.
            std::sort(files.begin(), files.end(), [](const std::string& a, const std::string& b) {
                WIN32_FILE_ATTRIBUTE_DATA fa{}, fb{};
                GetFileAttributesExW(util::ToWide(a).c_str(), GetFileExInfoStandard, &fa);
                GetFileAttributesExW(util::ToWide(b).c_str(), GetFileExInfoStandard, &fb);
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

    const bool simulated = !(reportOk || sessionOk || legacyOk);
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

    const std::string trendSource = simulated ? "sim" : (reportOk ? "report" : (sessionOk ? "session" : "legacy"));
    return TrendDataJson(rows, trendSource, usedFile, sessionOk);
}

std::string LoadFile(const std::wstring& path) {
    if (path.empty()) return std::string();

    const std::string p = util::ToUtf8(path);
    std::vector<HistRow> rows;
    if (IsSessionCsv(p)) {
        const bool onlyRun = StartsWithNoCase(BaseNameOf(p), "acq_");
        if (!ParseSessionCsv(p, rows, 2, onlyRun)) return std::string();
        return TrendDataJson(rows, "session", p, true);
    }

    if (!ParseLegacyCsv(p, rows, 2)) return std::string();
    const std::string source = StartsWithNoCase(BaseNameOf(p), "rpt_") ? "report" : "legacy";
    return TrendDataJson(rows, source, p, false);
}

} // namespace trend
