#pragma once
#include <functional>
#include <string>
#include "message_def.h"

class PipeServer {
public:
    explicit PipeServer(std::wstring pipeName);
    ~PipeServer();
    PipeServer(const PipeServer&) = delete;
    PipeServer& operator=(const PipeServer&) = delete;

    bool Start();
    void Stop();
    bool SendMsg(const IpcMsg& msg);
    void SetRecvCallback(MsgRecvCallback callback);

private:
    void ThreadLoop();
    std::wstring pipeName_;
    MsgRecvCallback recvCallback_;
    void* pipeHandle_ = nullptr;
    bool running_ = false;
};
