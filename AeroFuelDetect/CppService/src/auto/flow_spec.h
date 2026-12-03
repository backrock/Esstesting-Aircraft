#pragma once
// 自动化流程的数据定义。这里只有数据，没有线程、没有设备调用。
//
// 一条流程 = 一串步骤。每个步骤可以：
//   waitMs         纯等待（可被停止打断，50 ms 粒度）
//   act            发一个命名动作（action_map 里的名字）
//   hasExpect      等一个通道值落进 [minV, maxV]，最多 expectTimeoutMs
// 三者可同时出现，顺序固定：先等 → 再发动作 → 再等条件。
#include <functional>
#include <string>
#include <vector>

namespace autoflow {

struct FlowStep {
    std::string name;

    int waitMs = 0;
    // 旧工程的时长常写在 IniSetting.ini（SCANSHUC10 = 分钟、CANSHUA14/15 = 秒）。
    // waitIni 非空时，宿主在加载流程后用 ini 值 × waitScale 覆盖 waitMs。
    std::string waitIni;
    double waitScale = 1.0;
    std::string act;                    // 空 = 不发动动作
    bool batch = false;                 // true 用 words 批量写
    bool valueSet = false;              // JSON 里显式给了 value 才覆盖动作表的默认值
    unsigned int value = 1;             // Word 写用
    std::vector<unsigned int> words;    // Batch 写用

    bool hasExpect = false;
    std::string channel;                // 快照通道名
    double minV = 0.0;
    double maxV = 0.0;
    int expectTimeoutMs = 0;            // 0 = 不限（但还是受停止约束）
};

struct FlowDef {
    std::string id;
    std::string title;
    bool enabled = false;
    std::vector<FlowStep> steps;

    // 停止时允许发的收尾动作（白名单）。默认只发 STOP_TEST(001F)。
    std::vector<std::string> onStop{ "STOP_TEST" };
    int stopBudgetMs = 3000;            // 收尾总预算，超了进 FatalStop
};

struct ActResult {
    bool ok = false;
    std::string why;
};

// 宿主（CoreEngine）注入的能力。auto 模块不认识设备、不认识 PLC，只调这几个钩子。
struct FlowHooks {
    // 发一个动作。safety=true 表示收尾动作，必须插到队首。
    std::function<ActResult(const FlowStep& step, bool safety)> act;
    // 读最近一次采集快照里的通道值
    std::function<bool(const std::string& channel, double& out)> channel;
    // 清掉队列里还没执行的普通动作（停止流程的第一步）
    std::function<void()> cancelPending;
    std::function<void(const std::string&)> log;
    // 流程线程退出前回调一次：phase 见 FlowRunner::Phase（3=Done 4=Stopped 5=FatalStop）。
    // 宿主在这里收数据文件、出报告。必须短、不能阻塞（报告生成走子进程）。
    std::function<void(int phase, const std::string& reason)> onFinish;
};

} // namespace autoflow
