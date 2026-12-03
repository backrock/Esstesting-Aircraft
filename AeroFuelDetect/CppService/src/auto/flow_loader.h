#pragma once
// 读 config\auto_flows.json。文件不存在或 enabled=false 都视为"没有自动化"，不影响任何现有功能。
#include <string>
#include <vector>

#include "auto/flow_spec.h"
#include "util/json_min.h"

namespace autoflow {

// 文件级开关：root.enabled（默认 false）
struct FlowCatalog {
    bool enabled = false;
    std::vector<FlowDef> flows;
};

bool LoadCatalog(const std::string& path, FlowCatalog& out, std::string& err);

// 按 id 找流程（大小写不敏感）；返回 nullptr 表示没有。
const FlowDef* FindFlow(const FlowCatalog& cat, const std::string& id);

// 只保留 enabled 的流程 id，用于命令行/界面列清单。
std::string ListFlowIds(const FlowCatalog& cat);

} // namespace autoflow
