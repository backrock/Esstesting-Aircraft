#pragma once
#include <functional>
#include <string>
#include <vector>

namespace autoflow {
struct FlowStep {
    std::string name;
    std::string description;
    int waitMs = 0;
    std::string waitIni;
    double waitScale = 1.0;
    std::string act;
    bool batch = false;
    bool valueSet = false;
    unsigned int value = 1;
    std::vector<unsigned int> words;
    bool hasExpect = false;
    std::string channel;
    double minV = 0.0;
    double maxV = 0.0;
    int expectTimeoutMs = 0;
};
struct FlowDef {
    std::string id;
    std::string title;
    bool enabled = false;
    std::vector<FlowStep> steps;
    std::vector<std::string> onStop{"STOP_TEST"};
    int stopBudgetMs = 3000;
};
struct ActResult { bool ok = false; std::string why; };
struct FlowHooks {
    std::function<ActResult(const FlowStep&, bool safety)> act;
    std::function<bool(const std::string& channel, double& out)> channel;
    std::function<void()> cancelPending;
    std::function<void(const std::string&)> log;
    std::function<void(int phase, const std::string& reason)> onFinish;
};
}
