#include "detect_flow.h"
#include <chrono>
#include <sstream>

std::string DetectData::ToJson() const {
    std::ostringstream out;
    out << "{\"timestamp\":" << timestamp
        << ",\"pressure\":" << pressure
        << ",\"temperature\":" << temperature
        << ",\"isAlarm\":" << (isAlarm ? "true" : "false")
        << ",\"alarmInfo\":\"\"}";
    return out.str();
}
void DetectFlow::Start() { running_ = true; /* TODO: Start acquisition on a worker thread. */ }
void DetectFlow::Stop() { running_ = false; }
void DetectFlow::Reset() { /* TODO: Reset process state and counters. */ }
