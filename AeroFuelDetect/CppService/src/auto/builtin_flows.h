#pragma once
// 旧工程 5 条自动化流程的唯一定义（2026-12-06）。
//
// 口径：结构、步骤、动作、判据全部写死在代码里，与旧工程（Form1D / Form8B~8E）一致，
// 不允许被配置文件删改。config\auto_flows.json 只允许覆盖"固定等待时间"（waitMs），
// 用于现场先试验时长；文件丢了、坏了、被手改成别的结构，都只当没有覆盖，照内置版本跑。
#include <string>

#include "auto/flow_loader.h"
#include "util/json_min.h"

namespace autoflow {

// 内置的 5 条流程，顺序固定：MAIN / TEMP_CAL / HEATFLUX_CAL / HEAT_CAL / SAMPLE_TEST。
FlowCatalog BuildBuiltinFlows();

// 把 auto_flows.json 里各流程 steps[i].waitMs 覆盖到内置流程上。
// 只认 id + steps[i].waitMs；其它字段（名称、动作、enabled、onStop…）一律忽略。
// 返回被覆盖的条数；applied 里写人话摘要（给日志）。
int ApplyWaitOverrides(const jsonx::Value& root, FlowCatalog& cat, std::string& applied);

} // namespace autoflow
