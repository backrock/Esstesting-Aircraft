#include "auto/auto_session.h"

#include <utility>

#include "auto/builtin_flows.h"
#include "util/inifile.h"
#include "util/logger.h"

namespace autoflow {

bool AutoSession::LoadInto(FlowCatalog& out, std::string& err) const {
    // LoadCatalog 先铺内置 5 条，再按文件覆盖等待；文件缺失/坏掉也返回 true。
    if (!LoadCatalog(path_, out, err)) return false;
    // 取 ini 的等待步骤（waitIni）在这里换算成毫秒：流程模块自己认识这些键，
    // CoreEngine 不用再碰 waitIni / waitScale。
    for (FlowDef& flow : out.flows) {
        for (FlowStep& step : flow.steps) {
            if (step.waitIni.empty()) continue;
            const int raw = util::IniInt(ini_, step.waitIni, -1);
            if (raw <= 0) continue;
            step.waitMs = static_cast<int>(raw * step.waitScale * 1000.0);
        }
    }
    return true;
}

bool AutoSession::Load(const std::string& path, const std::map<std::string, std::string>& ini,
                       std::string& err) {
    std::lock_guard<std::mutex> lk(mu_);
    path_ = path;
    ini_ = ini;
    FlowCatalog next;
    std::string detail;
    const bool ok = LoadInto(next, detail);
    cat_ = std::move(next);
    err = detail;
    return ok;
}

bool AutoSession::Reload(const std::string& path, const std::map<std::string, std::string>& ini,
                         std::string& err) {
    if (runner_.Busy()) {
        err = "设备忙：自动化运行期间不能重载流程";
        return false;
    }
    std::lock_guard<std::mutex> lk(mu_);
    path_ = path;
    ini_ = ini;
    FlowCatalog next;
    std::string detail;
    if (!LoadInto(next, detail)) {
        err = detail;
        return false;
    }
    cat_ = std::move(next);
    util::Logger::Instance().Info("auto flows reloaded ids=[" + ListFlowIds(cat_) + "]");
    return true;
}

bool AutoSession::Start(const std::string& flowId, std::string& err) {
    std::lock_guard<std::mutex> lk(mu_);
    const FlowDef* def = FindFlow(cat_, flowId);
    if (!def) {
        err = "flow not found: " + flowId;
        return false;
    }
    if (!def->enabled) {
        err = "flow disabled: " + flowId;
        return false;
    }
    if (runner_.Busy()) {
        const jsonx::Value st = runner_.State();
        std::string who = st.get("title").asString(st.get("flowId").asString(flowId));
        err = "设备被流程占用：" + who;
        const std::string phase = st.get("phase").asString();
        if (phase == "Stopping") {
            err += "，正在收尾";
        } else {
            err += " 第 " + std::to_string(st.get("step").asInt(0)) + "/" +
                   std::to_string(st.get("stepCount").asInt(0)) + " 步";
            const std::string stepName = st.get("stepName").asString();
            if (!stepName.empty()) err += "《" + stepName + "》";
            const long long ms = static_cast<long long>(st.get("elapsedMs").asInt(0));
            if (ms > 0) err += "，已 " + std::to_string(ms / 1000) + " s";
        }
        return false;
    }
    // 每次开始清掉上一次的流程记录，CSV 按"本次"回填界面。
    flowId_ = flowId;
    return runner_.Start(*def, err);
}

void AutoSession::RequestStop() {
    if (!runner_.Busy()) return;
    runner_.RequestStop();
}

void AutoSession::StopAndJoin() { runner_.StopAndJoin(); }

std::string AutoSession::CurrentFlowId() const {
    std::lock_guard<std::mutex> lk(mu_);
    return flowId_;
}


void AutoSession::NoteRunCsv(const std::string& csv) {
    std::lock_guard<std::mutex> lk(mu_);
    if (!csv.empty()) dataCsv_ = csv;
}

jsonx::Value AutoSession::State() const {
    std::lock_guard<std::mutex> lk(mu_);
    jsonx::Value v = jsonx::Value::MakeObject();
    v.set("busy", runner_.Busy());
    v.set("run", runner_.State());
    v.set("flowId", flowId_);
    v.set("dataCsv", dataCsv_);

    jsonx::Value arr = jsonx::Value::MakeArray();
    for (const FlowDef& f : cat_.flows) {
        jsonx::Value o = jsonx::Value::MakeObject();
        o.set("id", f.id);
        o.set("title", f.title);
        o.set("enabled", f.enabled);
        o.set("steps", static_cast<int>(f.steps.size()));
        jsonx::Value stepDetails = jsonx::Value::MakeArray();
        for (const FlowStep& step : f.steps) {
            jsonx::Value detail = jsonx::Value::MakeObject();
            detail.set("name", step.name);
            detail.set("description", step.description);
            detail.set("waitMs", step.waitMs);
            detail.set("waitIni", step.waitIni);
            detail.set("waitScale", step.waitScale);
            detail.set("act", step.act);
            detail.set("batch", step.batch);
            if (step.valueSet) detail.set("value", static_cast<int>(step.value));
            if (!step.words.empty()) {
                jsonx::Value words = jsonx::Value::MakeArray();
                for (unsigned int word : step.words) words.push(jsonx::Value(static_cast<int>(word)));
                detail.set("words", words);
            }
            if (step.hasExpect) {
                jsonx::Value expect = jsonx::Value::MakeObject();
                expect.set("channel", step.channel);
                expect.set("min", step.minV);
                expect.set("max", step.maxV);
                expect.set("timeoutMs", step.expectTimeoutMs);
                detail.set("expect", expect);
            }
            stepDetails.push(detail);
        }
        o.set("stepDetails", stepDetails);
        arr.push(o);
    }
    v.set("flows", arr);
    return v;
}

std::string AutoSession::FlowIds() const {
    std::lock_guard<std::mutex> lk(mu_);
    return ListFlowIds(cat_);
}

} // namespace autoflow
