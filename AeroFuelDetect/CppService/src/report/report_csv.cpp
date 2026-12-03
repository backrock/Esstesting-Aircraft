#include "report_csv.h"

#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <ctime>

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
        // Old program fallback (Form1D.cs:1440/1441/1446/1447): the "进口水温"
        // is thermocouple DM7 at x0.00001, the "出口水温" is DM8 at x0.1 plus a
        // hard-coded 11 degC bias, and the heat rate is the coefficient on that.
        const unsigned int rawT8 = Word(snap.plcWords, 7);
        const unsigned int rawT9 = Word(snap.plcWords, 8);
        const double t8 = (rawT8 == 0x7FFFu || rawT8 == 0x8000u) ? 0.0 : rawT8 * 0.00001;
        const double t9 = (rawT9 == 0x7FFFu || rawT9 == 0x8000u) ? 0.0 : rawT9 * 0.1;
        r.realWater = false;
        r.waterIn = t8;
        r.waterOut = t9 + 11.0;
        r.heatW = coef * (r.waterOut - r.waterIn);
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

bool Append(const std::string& path, const RptRow& row, std::string& err) {
    FILE* fp = util::FopenUtf8(path, "ab");
    if (!fp) { err = "cannot open for append: " + path; return false; }

    long size = 0;
    std::fseek(fp, 0, SEEK_END);
    size = std::ftell(fp);

    bool ok = true;
    if (size <= 0) {
        ok = std::fprintf(fp, "%s\r\n", CsvHeader()) > 0;
    }
    if (ok) ok = std::fprintf(fp, "%s\r\n", ToCsvLine(row).c_str()) > 0;
    std::fclose(fp);
    if (!ok) err = "write failed: " + path;
    return ok;
}

} // namespace report
