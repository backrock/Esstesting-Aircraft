#include "auto/flow_loader.h"

#include <cctype>
#include <cmath>
#include <cstdio>
#include <utility>

#include "auto/builtin_flows.h"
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

} // namespace

bool LoadCatalog(const std::string& path, FlowCatalog& out, std::string& err) {
    err.clear();
    // 2026-12-06：5 条流程写死在 builtin_flows.cpp，配置文件只许覆盖固定等待时间。
    // 文件不存在 / JSON 坏 / 结构被改，都退回内置版本，不报错、不影响运行。
    out = BuildBuiltinFlows();
    if (!util::FileExistsUtf8(path)) return true;
    std::string text;
    if (!ReadAll(path, text)) {
        err = "auto_flows.json unreadable, builtin waits kept";
        return true;
    }
    jsonx::Value root;
    std::string perr;
    if (!jsonx::parse(text, root, &perr) || !root.isObject()) {
        err = "auto_flows.json ignored (bad json): " + perr;
        return true;
    }
    std::string applied;
    const int n = ApplyWaitOverrides(root, out, applied);
    if (n > 0) err = "waits applied (" + std::to_string(n) + "): " + applied;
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

