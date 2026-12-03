#include "auto/flow_loader.h"

#include <cstdio>

#include "util/fileio.h"

namespace autoflow {
namespace {

std::string Lower(std::string s) {
    for (auto& c : s) {
        if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
    }
    return s;
}

bool ReadAll(const std::string& path, std::string& out) {
    FILE* f = util::FopenUtf8(path, "rb");
    if (!f) return false;
    char buf[4096];
    size_t n = 0;
    while ((n = std::fread(buf, 1, sizeof(buf), f)) > 0) out.append(buf, n);
    std::fclose(f);
    // 去掉 UTF-8 BOM，否则解析器第一字符就是垃圾
    if (out.size() >= 3 && static_cast<unsigned char>(out[0]) == 0xEF &&
        static_cast<unsigned char>(out[1]) == 0xBB && static_cast<unsigned char>(out[2]) == 0xBF) {
        out.erase(0, 3);
    }
    return true;
}

FlowStep ParseStep(const jsonx::Value& v) {
    FlowStep s;
    s.name = v.get("name").asString();
    s.waitMs = static_cast<int>(v.get("waitMs").asInt(0));
    s.waitIni = v.get("waitIni").asString();
    s.waitScale = v.get("waitScale").asDouble(1.0);
    s.act = v.get("act").asString();
    s.batch = v.get("batch").asBool(false);
    if (v.has("value")) {
        s.valueSet = true;
        s.value = static_cast<unsigned int>(v.get("value").asInt(1));
    }

    if (v.has("words") && v.get("words").isArray()) {
        const auto& w = v.get("words");
        for (size_t i = 0; i < w.size(); ++i) {
            s.words.push_back(static_cast<unsigned int>(w.at(i).asInt(0)));
        }
        if (!s.words.empty()) s.batch = true;
    }

    if (v.has("expect") && v.get("expect").isObject()) {
        const auto& e = v.get("expect");
        s.hasExpect = true;
        s.channel = e.get("channel").asString();
        s.minV = e.get("min").asDouble(0.0);
        s.maxV = e.get("max").asDouble(0.0);
        s.expectTimeoutMs = static_cast<int>(e.get("timeoutMs").asInt(0));
        if (e.has("timeoutMs") == false && v.has("expectTimeoutMs")) {
            s.expectTimeoutMs = static_cast<int>(v.get("expectTimeoutMs").asInt(0));
        }
    }
    return s;
}

} // namespace

bool LoadCatalog(const std::string& path, FlowCatalog& out, std::string& err) {
    out = FlowCatalog{};
    if (!util::FileExistsUtf8(path)) {
        err = "auto_flows.json not found: " + path;
        return false;
    }
    std::string text;
    if (!ReadAll(path, text)) {
        err = "cannot read: " + path;
        return false;
    }
    jsonx::Value root;
    std::string perr;
    if (!jsonx::parse(text, root, &perr) || !root.isObject()) {
        err = "bad json: " + perr;
        return false;
    }
    out.enabled = root.get("enabled").asBool(false);
    if (!root.has("flows") || !root.get("flows").isArray()) {
        err = "no \"flows\" array";
        return false;
    }
    const auto& arr = root.get("flows");
    for (size_t i = 0; i < arr.size(); ++i) {
        const auto& f = arr.at(i);
        if (!f.isObject()) continue;
        FlowDef d;
        d.id = f.get("id").asString();
        d.title = f.get("title").asString();
        d.enabled = f.get("enabled").asBool(true);
        d.stopBudgetMs = static_cast<int>(f.get("stopBudgetMs").asInt(3000));
        if (f.has("onStop") && f.get("onStop").isArray()) {
            d.onStop.clear();
            const auto& a = f.get("onStop");
            for (size_t k = 0; k < a.size(); ++k) d.onStop.push_back(a.at(k).asString());
        }
        if (f.has("steps") && f.get("steps").isArray()) {
            const auto& a = f.get("steps");
            for (size_t k = 0; k < a.size(); ++k) d.steps.push_back(ParseStep(a.at(k)));
        }
        if (!d.id.empty()) out.flows.push_back(std::move(d));
    }
    return true;
}

const FlowDef* FindFlow(const FlowCatalog& cat, const std::string& id) {
    const std::string want = Lower(id);
    for (const auto& f : cat.flows) {
        if (Lower(f.id) == want) return &f;
    }
    return nullptr;
}

std::string ListFlowIds(const FlowCatalog& cat) {
    std::string s;
    for (const auto& f : cat.flows) {
        if (!f.enabled) continue;
        if (!s.empty()) s += ", ";
        s += f.id;
    }
    return s;
}

} // namespace autoflow
