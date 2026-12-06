#include "config/ini_store.h"

#include <cctype>
#include <cstdlib>

#include "util/inifile.h"

namespace config {
namespace {

bool LooksNumeric(const std::string& s) {
    if (s.empty()) return false;
    for (char c : s) {
        if (!(std::isdigit(static_cast<unsigned char>(c)) || c == '-' || c == '+' || c == '.')) return false;
    }
    return true;
}

} // namespace

bool IniStore::Load(const std::string& path, std::string& err) {
    path_ = path;
    values_.clear();
    std::string loadErr;
    if (!util::LoadIni(path, values_, &loadErr)) {
        err = loadErr;
        return false;
    }
    return true;
}

int IniStore::Int(const std::string& key, int def) const { return util::IniInt(values_, key, def); }
double IniStore::Double(const std::string& key, double def) const { return util::IniDouble(values_, key, def); }
std::string IniStore::String(const std::string& key, const std::string& def) const {
    return util::IniString(values_, key, def);
}

bool IniStore::Save(const std::vector<std::pair<std::string, std::string>>& kvs, std::string& err) {
    if (path_.empty()) {
        err = "IniSetting.ini path unknown (engine not started)";
        return false;
    }
    // 2026-12-06：不再回滚。程序开着的时候内存就是最新的：操作员刚敲的值一旦
    // 被内存丢掉，界面显示新值、程序却按旧值跑，比"没存上"更难查。
    // 写盘失败只报错（界面红字 + 日志里一条 Error），内存保留新值；
    // 下次启动读文件，读到的就是上一次成功写下的那一份 —— 这就是"回滚"发生的时刻。
    for (const auto& kv : kvs) values_[kv.first] = kv.second;
    std::string saveErr;
    if (!util::SaveIniValues(path_, kvs, &saveErr)) {
        err = saveErr;
        return false;
    }
    return true;
}

jsonx::Value IniStore::View() const {
    jsonx::Value data = jsonx::Value::MakeObject();
    data.set("count", static_cast<int>(values_.size()));

    jsonx::Value values = jsonx::Value::MakeObject();
    for (const auto& kv : values_) {
        if (LooksNumeric(kv.second)) values.set(kv.first, std::atof(kv.second.c_str()));
        else values.set(kv.first, kv.second);
    }
    data.set("values", values);

    // Named values for the WPF pages, so the forms do not re-implement the key
    // names: basic = Form1B, position = Form1C, test = Form1D.
    jsonx::Value basic = jsonx::Value::MakeObject();
    basic.set("sample_id", String("SCANSHUC1"));
    basic.set("hose_model", String("SCANSHUC2", ""));
    basic.set("temp_c", Double("SCANSHUC4", 0.0));
    basic.set("humidity_pct", Double("SCANSHUC5", 0.0));
    basic.set("date", String("SCANSHUC9", ""));
    basic.set("test_minutes", Int("SCANSHUC10", 5));

    jsonx::Value position = jsonx::Value::MakeObject();
    const char* posKeys[8] = {"SCANSHUC11", "SCANSHUC12", "SCANSHUC13", "SCANSHUC14",
                              "SCANSHUC15", "SCANSHUC16", "SCANSHUC17", "SCANSHUC18"};
    const char* posNames[8] = {"temp_cal_h", "temp_cal_d", "heat_cal_h", "heat_cal_d",
                               "sample_h", "sample_d", "safe_move", "heat_capacity"};
    for (int i = 0; i < 8; ++i) position.set(posNames[i], Int(posKeys[i], 0));

    jsonx::Value test = jsonx::Value::MakeObject();
    test.set("air_velocity", Double("SCANSHUC21", 0.0));
    test.set("hose_diameter", Double("SCANSHUC22", 0.0));
    test.set("vibration", Double("SCANSHUC23", 0.0));
    test.set("vibration2", Double("SCANSHUC24", 0.0));
    test.set("vibration3", Double("SCANSHUC25", 0.0));
    test.set("pressure_mpa", Double("SCANSHUC26", 0.0));
    test.set("flow_lmin", Double("SCANSHUC27", 0.0));
    test.set("water_in_c", Double("SCANSHUC28", 0.0));
    test.set("water_rate", Double("SCANSHUC29", 0.0));

    data.set("basic", basic);
    data.set("position", position);
    data.set("test", test);
    return data;
}

} // namespace config
