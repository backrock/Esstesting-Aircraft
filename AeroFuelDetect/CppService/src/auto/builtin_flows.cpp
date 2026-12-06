#include "auto/builtin_flows.h"

#include <cctype>

namespace autoflow {
namespace {

bool SameId(const std::string& a, const std::string& b) {
    if (a.size() != b.size()) return false;
    for (size_t i = 0; i < a.size(); ++i) {
        if (std::tolower(static_cast<unsigned char>(a[i])) !=
            std::tolower(static_cast<unsigned char>(b[i])))
            return false;
    }
    return true;
}

FlowStep Wait(const std::string& name, int ms) {
    FlowStep s;
    s.name = name;
    s.waitMs = ms;
    return s;
}

FlowStep WaitIni(const std::string& name, const std::string& key, double scale) {
    FlowStep s;
    s.name = name;
    s.waitIni = key;
    s.waitScale = scale;
    return s;
}

FlowStep Act(const std::string& name, const std::string& act) {
    FlowStep s;
    s.name = name;
    s.act = act;
    return s;
}

FlowDef Base(const std::string& id, const std::string& title) {
    FlowDef d;
    d.id = id;
    d.title = title;
    d.enabled = true;
    d.stopBudgetMs = 3000;
    d.onStop = {"STOP_TEST"};
    return d;
}

} // namespace

// 逐字对照旧工程：Form1D 主流程（12 阶段）、Form8B/C/D/E 四条子流程。
// 到位判据旧工程用 DM0024/DM0012 的十进制字符位，现场实测永远判不到位，
// 这里按最初版口径用固定等待落地，不引入 expect 门控。
FlowCatalog BuildBuiltinFlows() {
    FlowCatalog cat;

    {
        FlowDef d = Base("MAIN", "主流程（旧 Form1D，12 阶段 ≈30 分钟）");
        d.steps = {
            Act("开始试验（建会话 + 开报告 CSV，不发帧）", "START_TEST"),
            Wait("预热 300 s", 300000),
            Act("温度校准模式 0096", "MODE_TEMP_CAL"),
            Wait("等 DM0024 十位（判据待现场确认，先不阻塞）", 0),
            Wait("温度段 300 s", 300000),
            Act("热流校准模式 0097", "MODE_HEAT_CAL"),
            Wait("等 DM0024 百位（同待确认）", 0),
            Wait("热流段 300 s", 300000),
            Act("样品测试模式 0098", "MODE_SAMPLE_TEST"),
            Wait("等 DM0024 千位（同待确认）", 0),
            WaitIni("样品段 = IniSetting.SCANSHUC10 分钟", "SCANSHUC10", 60),
            Act("回热流校准 0097", "MODE_HEAT_CAL"),
            Wait("等百位（同待确认）", 0),
            Wait("热流段 300 s", 300000),
            Act("回温度校准 0096", "MODE_TEMP_CAL"),
            Wait("等十位（同待确认）", 0),
            Wait("温度段 300 s", 300000),
            Act("停止 / 灭火 / 回原点 001F", "STOP_TEST"),
        };
        cat.flows.push_back(std::move(d));
    }
    {
        FlowDef d = Base("TEMP_CAL", "温度校准（旧 Form8B，120 s + 90 s）");
        d.steps = {
            Act("开始试验", "START_TEST"),
            Wait("预热 120 s", 120000),
            Act("触发子流程 B（0023）", "SUB_B"),
            Wait("等 DM0012 第 3 位（判据待现场确认，先不阻塞）", 0),
            Wait("采样 90 s", 90000),
            Act("收尾（旧工程末尾写 001E，现场确认写 1 还是 0）", "STOP_TEST"),
        };
        cat.flows.push_back(std::move(d));
    }
    {
        FlowDef d = Base("HEATFLUX_CAL", "热流校准（旧 Form8C，90 s）");
        d.steps = {
            Act("开始试验", "START_TEST"),
            Act("触发子流程 D（0025）", "SUB_D"),
            Wait("等 DM0012 第 3 位（同待确认）", 0),
            Wait("采样 90 s", 90000),
            Act("收尾（001E，值待现场确认）", "STOP_TEST"),
        };
        cat.flows.push_back(std::move(d));
    }
    {
        FlowDef d = Base("HEAT_CAL", "热量校准（旧 Form8D，180 s + 180 s）");
        d.steps = {
            Act("开始试验", "START_TEST"),
            Wait("预热 180 s", 180000),
            Act("触发子流程 C（0024）", "SUB_C"),
            Wait("等 DM0012 第 3 位（同待确认）", 0),
            Wait("采样 180 s（每 30 s 一行）", 180000),
            Act("收尾（001E，值待现场确认）", "STOP_TEST"),
        };
        cat.flows.push_back(std::move(d));
    }
    {
        FlowDef d = Base("SAMPLE_TEST", "样品测试（旧 Form8E）");
        d.steps = {
            Act("开始试验", "START_TEST"),
            WaitIni("预热 = CANSHUA14 秒", "CANSHUA14", 1),
            Act("触发子流程 A（0022）", "SUB_A"),
            Wait("等 DM0012 第 2 位（同待确认）", 0),
            WaitIni("测试 = CANSHUA15 秒（每拍写一行）", "CANSHUA15", 1),
            Act("收尾（001E，值待现场确认）", "STOP_TEST"),
        };
        cat.flows.push_back(std::move(d));
    }
    return cat;
}

int ApplyWaitOverrides(const jsonx::Value& root, FlowCatalog& cat, std::string& applied) {
    applied.clear();
    if (!root.isObject() || !root.has("flows") || !root.get("flows").isArray()) return 0;
    int total = 0;
    const jsonx::Value& flows = root.get("flows");
    for (size_t i = 0; i < flows.size(); ++i) {
        const jsonx::Value& f = flows.at(i);
        if (!f.isObject()) continue;
        const std::string id = f.get("id").asString();
        if (id.empty()) continue;
        FlowDef* def = nullptr;
        for (FlowDef& d : cat.flows) {
            if (SameId(d.id, id)) { def = &d; break; }
        }
        if (!def) continue;                       // 不认识的流程：忽略，不新增
        if (!f.has("steps") || !f.get("steps").isArray()) continue;
        const jsonx::Value& steps = f.get("steps");
        const size_t n = steps.size() < def->steps.size() ? steps.size() : def->steps.size();
        for (size_t k = 0; k < n; ++k) {
            const jsonx::Value& s = steps.at(k);
            if (!s.isObject() || !s.has("waitMs")) continue;
            FlowStep& target = def->steps[k];
            if (!target.act.empty()) continue;       // 动作步骤的 waitMs 不许改
            if (!target.waitIni.empty()) continue;   // 取 ini 的等待不许被覆盖
            const int ms = static_cast<int>(s.get("waitMs").asInt(target.waitMs));
            if (ms < 0 || ms > 24 * 3600 * 1000) continue;
            if (ms == target.waitMs) continue;
            target.waitMs = ms;
            ++total;
            if (!applied.empty()) applied += ", ";
            applied += def->id + "[" + std::to_string(k) + "]=" + std::to_string(ms);
        }
    }
    return total;
}

} // namespace autoflow
