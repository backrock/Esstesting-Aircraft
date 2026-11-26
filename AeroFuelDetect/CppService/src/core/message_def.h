#pragma once
#include <functional>
#include <string>

enum class MsgType : int {
    Cmd_StartDetect = 1,
    Cmd_StopDetect = 2,
    Cmd_Reset = 3,
    Data_RealTime = 101,
    Data_Status = 102,
    Data_Result = 103
};

// payload contains UTF-8 JSON. Wire framing is specified in Doc/IPC消息协议文档.md.
struct IpcMsg {
    int msgType = 0;
    std::string payload = "{}";
};
using MsgRecvCallback = std::function<void(const IpcMsg&)>;
