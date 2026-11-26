#pragma once
#include <functional>
#include <string>

struct DetectData {
    long long timestamp = 0; // Unix epoch milliseconds
    double pressure = 0.0;
    double temperature = 0.0;
    bool isAlarm = false;
    std::string alarmInfo;
    std::string ToJson() const;
};

class DetectFlow {
public:
    std::function<void(const DetectData&)> OnDataUpdate;
    void Start();
    void Stop();
    void Reset();
private:
    bool running_ = false;
};
