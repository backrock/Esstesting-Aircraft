#include "business/detect_flow.h"
#include "core/ipc_pipe_server.h"
#include <windows.h>
#include <iostream>

int main() {
    PipeServer server(L"\\\\.\\pipe\\AeroFuelPipe");
    DetectFlow flow;

    server.SetRecvCallback([&flow](const IpcMsg& msg) {
        switch (static_cast<MsgType>(msg.msgType)) {
        case MsgType::Cmd_StartDetect: flow.Start(); break;
        case MsgType::Cmd_StopDetect: flow.Stop(); break;
        case MsgType::Cmd_Reset: flow.Reset(); break;
        default: break;
        }
    });
    flow.OnDataUpdate = [&server](const DetectData& data) {
        server.SendMsg({static_cast<int>(MsgType::Data_RealTime), data.ToJson()});
    };

    if (!server.Start()) {
        std::cerr << "Unable to start named pipe server.\n";
        return 1;
    }
    std::cout << "CppService started. Press Ctrl+C to exit.\n";
    while (true) Sleep(1000);
}
