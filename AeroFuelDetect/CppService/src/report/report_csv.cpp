#include "report_csv.h"

#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <ctime>
#include <mutex>

#include "../util/fileio.h"

namespace report {
namespace {

unsigned int Word(const std::vector<unsigned int>& words, size_t index) {
    return index < words.size() ? (words[index] & 0xFFFFu) : 0u;
}

double IniVal(const std::map<std::string, std::string>& ini, const char* key, double dflt) {
    const auto it = ini.find(key);
    if (it == ini.end() || it->second.empty()) return dflt;
    return std::atof(it->second.c_str());
}

// The bench ini carries a few values that are not measurements at all
// (SCANSHUC28 is 3276.7 on this machine - the open-PT100 sentinel scaled by 100,
// and it used to be printed into the report verbatim). Anything outside the
// physical window is treated as "no value" and reported as 0.
double IniValInRange(const std::map<std::string, std::string>& ini, const char* key,
                     double dflt, double lo, double hi) {
    const double v = IniVal(ini, key, dflt);
    return (v >= lo && v <= hi) ? v : 0.0;
}

std::string Fmt1(double v) {
    char buf[48];
    std::snprintf(buf, sizeof(buf), "%.1f", v);
    return buf;
}

std::string Fmt2(double v) {
    char buf[48];
    std::snprintf(buf, sizeof(buf), "%.2f", v);
    return buf;
}

std::string Today() {
    std::time_t t = std::time(nullptr);
    std::tm lt{};
    localtime_s(&lt, &t);
    char buf[16];
    std::snprintf(buf, sizeof(buf), "%04d-%02d-%02d", lt.tm_year + 1900, lt.tm_mon + 1, lt.tm_mday);
    return buf;
}

} // namespace

const char* CsvHeader() {
    return "TDATE,Time,T1,T2,T3,T4,T5,T6,T7,T进口水温,T出口水温,水L/min,W,KW/M2,KPA,T液体温度,液体流量L/min,阶段";
}

bool IsPlausibleTemp(unsigned int raw) {
    if (raw == 0u || raw == 0x7FFFu || raw == 0x8000u) return false;
    return raw >= 500u && raw <= 12000u;      // 5.00 .. 120.00 degC at x0.01
}

RptRow FromSnapshot(const device::DeviceSnapshot& snap,
                    const std::map<std::string, std::string>& ini,
                    int seconds, double minDeltaC) {
    RptRow r;
    r.date = Today();
    r.seconds = seconds;

    for (size_t i = 0; i < 7; ++i) {
        unsigned int raw = Word(snap.plcWords, i);
        r.tc[i] = (raw == 0x7FFFu || raw == 0x8000u) ? 0.0 : raw * 0.1;
    }

    const double coef = IniVal(ini, "SCANSHUC18", 227.0);
    r.waterFlowLpm = IniValInRange(ini, "SCANSHUC29", 0.0, 0.0, 100.0);
    // 流体压力 kPa：以太网模块（192.168.1.11/.12）在线时用它实测的压力
    // （config 里该通道单位是 bar，×100 换 kPa），否则退回 ini 的人工值。
    if (snap.modbusOk && !std::isnan(snap.modbusPressureBar) && snap.modbusPressureBar >= 0.0)
        r.pressureKpa = snap.modbusPressureBar * 100.0;
    else
        r.pressureKpa = IniValInRange(ini, "SCANSHUC26", 0.0, 0.0, 1000.0);
    // 液体温度：以太网模块的测温通道优先（通道名见 config report.temp_channel）；
    // 其次 PLC 的 DM16（x0.01，与 t_liquid 同一路）；都没有才退回 ini。
    // ini 的 SCANSHUC28 现在是 3276.7（PT100 开路哨兵 x100），旧做法原样印进报告，
    // 等于报告里带一个假数，所以 ini 值也必须过物理窗口。
    const unsigned int rawLiquid = Word(snap.plcWords, 16);
    const double liquidFromPlc = static_cast<double>(rawLiquid) * 0.01;
    if (snap.modbusOk && !std::isnan(snap.modbusTempC) &&
        snap.modbusTempC >= -20.0 && snap.modbusTempC <= 200.0)
        r.liquidTemp = snap.modbusTempC;
    else if (rawLiquid != 0u && rawLiquid != 0x7FFFu && rawLiquid != 0x8000u &&
        liquidFromPlc >= -20.0 && liquidFromPlc <= 200.0)
        r.liquidTemp = liquidFromPlc;
    else
        r.liquidTemp = IniValInRange(ini, "SCANSHUC28", 0.0, -20.0, 200.0);

    // 流体流量 L/min：以太网模块的流量通道优先，其次 PLC 的 DM9（旧 TextBox8）。
    const unsigned int raw9 = Word(snap.plcWords, 9);
    if (snap.modbusOk && !std::isnan(snap.modbusFlowLpm) && snap.modbusFlowLpm >= 0.0)
        r.liquidFlowLpm = snap.modbusFlowLpm;
    else
        r.liquidFlowLpm = (raw9 == 0x7FFFu || raw9 == 0x8000u) ? 0.0 : raw9 * 0.1;

    const unsigned int rawIn = Word(snap.plcWords, 12);
    const unsigned int rawOut = Word(snap.plcWords, 14);

    double realIn = 0.0, realOut = 0.0;
    const bool channelOk = IsPlausibleTemp(rawIn) && IsPlausibleTemp(rawOut);
    if (channelOk) {
        realIn = rawIn * 0.01;
        realOut = rawOut * 0.01;
    }
    if (channelOk && std::fabs(realOut - realIn) >= minDeltaC) {
        r.realWater = true;
        r.waterIn = realIn;
        r.waterOut = realOut;
        r.heatW = coef * (realOut - realIn);
    } else {
        // 2026-12-03 定案：水温不成立（开路 / 温差小于 min_delta_c）时不再编数。
        // 旧程序（Form1D.cs:1440-1447）用 DM7×1e-5 + DM8×0.1+11 兜底，报告里会出现
        // "出口 34.60 degC、热量非零"这种看起来像实测的假值，验收时说不清。
        // 现在统一写 0/0，realWater=false，Excel 那边一眼能看出这两列无效。
        r.realWater = false;
        r.waterIn = 0.0;
        r.waterOut = 0.0;
        r.heatW = 0.0;
    }

    r.heatFluxKwM2 = 0.0;    // old report printed a constant 0 (Form1D.cs:1614/1939/1949)
    return r;
}

std::string ToCsvLine(const RptRow& row) {
    std::string line;
    line += row.date;
    line += ",";
    line += std::to_string(row.seconds);
    for (size_t i = 0; i < 7; ++i) {
        line += ",";
        line += Fmt1(row.tc[i]);
    }
    line += "," + Fmt2(row.waterIn);
    line += "," + Fmt2(row.waterOut);
    line += "," + Fmt1(row.waterFlowLpm);
    line += "," + Fmt1(row.heatW);
    line += "," + Fmt2(row.heatFluxKwM2);
    line += "," + Fmt1(row.pressureKpa);
    line += "," + Fmt2(row.liquidTemp);
    line += "," + Fmt1(row.liquidFlowLpm);
    line += "," + std::to_string(row.stage);
    return line;
}

// 2026-12-06：报告 CSV 不再一行一次 fopen/fclose。
// 句柄常开，行先攒在内存，攒够 100 行落一次盘；换路径（下一场试验）时
// 自动把上一份写完再开新文件。FlushCsv()/CloseCsv() 见头文件。
namespace {

struct RptSink {
    std::mutex mu;
    std::string path;
    FILE* fp = nullptr;
    std::string pending;
    size_t pendingRows = 0;
};

RptSink g_sink;

// 调用方必须持 g_sink.mu。
bool FlushLocked(std::string& err) {
    if (!g_sink.fp || g_sink.pending.empty()) return true;
    const bool ok = std::fwrite(g_sink.pending.data(), 1, g_sink.pending.size(), g_sink.fp) ==
                        g_sink.pending.size() &&
                    std::fflush(g_sink.fp) == 0;
    g_sink.pending.clear();
    g_sink.pendingRows = 0;
    if (!ok) { err = "write failed: " + g_sink.path; return false; }
    return true;
}

// 调用方必须持 g_sink.mu。
void CloseLocked() {
    std::string ignored;
    FlushLocked(ignored);
    if (g_sink.fp) { std::fclose(g_sink.fp); g_sink.fp = nullptr; }
    g_sink.path.clear();
}

} // namespace

bool Append(const std::string& path, const RptRow& row, std::string& err) {
    std::lock_guard<std::mutex> lk(g_sink.mu);
    if (!g_sink.fp || g_sink.path != path) {
        CloseLocked();
        const size_t slash = path.find_last_of("\\/");
        if (slash != std::string::npos) util::EnsureDirUtf8(path.substr(0, slash));
        FILE* fp = util::FopenUtf8(path, "ab");
        if (!fp) { err = "cannot open for append: " + path; return false; }
        std::fseek(fp, 0, SEEK_END);
        const long size = std::ftell(fp);
        bool okHead = true;
        if (size <= 0) {
            okHead = std::fprintf(fp, "%s\r\n", CsvHeader()) > 0;
            std::fflush(fp);
        }
        if (!okHead) {
            std::fclose(fp);
            err = "cannot write report CSV header: " + path;
            return false;
        }
        g_sink.fp = fp;
        g_sink.path = path;
        g_sink.pending.clear();
        g_sink.pendingRows = 0;
    }
    g_sink.pending += ToCsvLine(row);
    g_sink.pending += "\r\n";
    ++g_sink.pendingRows;
    if (g_sink.pendingRows >= 100) return FlushLocked(err);
    return true;
}

void FlushCsv() {
    std::string ignored;
    std::lock_guard<std::mutex> lk(g_sink.mu);
    FlushLocked(ignored);
}

void CloseCsv() {
    std::lock_guard<std::mutex> lk(g_sink.mu);
    CloseLocked();
}

} // namespace report

