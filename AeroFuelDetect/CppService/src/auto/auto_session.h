#pragma once
// 自动化的"会话"：流程表 + 执行器 + 本次运行的身份（流程 id / 数据 CSV）。
//
// 2026-12-06：从 CoreEngine 搬出来。CoreEngine 只保留"发令 + 动作/通道/日志三个 hook"，
// 流程表、ini 等待换算、运行状态 JSON 都在这里，以后加自动化功能只改这个类。
#include <map>
#include <mutex>
#include <string>

#include "auto/flow_loader.h"
#include "auto/flow_runner.h"
#include "util/json_min.h"

namespace autoflow {

class AutoSession {
public:
    void Init(const FlowHooks& hooks) { runner_.Init(hooks); }

    // 内置 5 条流程 + auto_flows.json 的等待覆盖（ini 等待键在这里换算）。
    // err 只是提示文本，加载失败也照样用内置流程。
    bool Load(const std::string& path, const std::map<std::string, std::string>& ini, std::string& err);
    // 运行期间拒绝重载（避免跑一半换表）。
    bool Reload(const std::string& path, const std::map<std::string, std::string>& ini, std::string& err);

    // 设备忙由调用方先判断；这里只管"流程在不在 / 启用没启用 / 是否已有一条在跑"。
    bool Start(const std::string& flowId, std::string& err);
    void RequestStop();
    void StopAndJoin();
    bool Busy() const { return runner_.Busy(); }

    // 本次流程身份：START_TEST 时记下 flowId，收尾时记下数据 CSV 名。
    std::string CurrentFlowId() const;
    void NoteRunCsv(const std::string& csv);

    // busy / run / flowId / dataCsv / flows(含 stepDetails)，给 AutoState 用。
    jsonx::Value State() const;

    // 日志用：enabled 的流程 id 列表。
    std::string FlowIds() const;

    const std::string& Path() const { return path_; }

private:
    bool LoadInto(FlowCatalog& out, std::string& err) const;

    mutable std::mutex mu_;          // 护 cat_ / flowId_ / dataCsv_
    FlowCatalog cat_;
    std::map<std::string, std::string> ini_;
    std::string path_;
    std::string flowId_;
    std::string dataCsv_;
    FlowRunner runner_;
};

} // namespace autoflow
