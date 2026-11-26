#include "ipc_pipe_server.h"
#include <windows.h>
#include <iostream>
#include <thread>

PipeServer::PipeServer(std::wstring pipeName) : pipeName_(std::move(pipeName)) {}
PipeServer::~PipeServer() { Stop(); }

bool PipeServer::Start() {
    if (running_) return true;
    running_ = true;
    std::thread(&PipeServer::ThreadLoop, this).detach();
    return true;
}

void PipeServer::Stop() {
    running_ = false;
    if (pipeHandle_) {
        CancelIoEx(static_cast<HANDLE>(pipeHandle_), nullptr);
        CloseHandle(static_cast<HANDLE>(pipeHandle_));
        pipeHandle_ = nullptr;
    }
}

void PipeServer::SetRecvCallback(MsgRecvCallback callback) {
    recvCallback_ = std::move(callback);
}

bool PipeServer::SendMsg(const IpcMsg& msg) {
    // TODO: Serialize a framed message according to Doc/IPC消息协议文档.md.
    // Synchronize writes once multiple clients or concurrent producers are supported.
    (void)msg;
    return false;
}

void PipeServer::ThreadLoop() {
    while (running_) {
        HANDLE pipe = CreateNamedPipeW(
            pipeName_.c_str(), PIPE_ACCESS_DUPLEX,
            PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT,
            PIPE_UNLIMITED_INSTANCES, 4096, 4096, 0, nullptr);
        if (pipe == INVALID_HANDLE_VALUE) {
            std::cerr << "CreateNamedPipeW failed: " << GetLastError() << '\n';
            Sleep(1000);
            continue;
        }
        pipeHandle_ = pipe;
        const BOOL connected = ConnectNamedPipe(pipe, nullptr) ? TRUE : (GetLastError() == ERROR_PIPE_CONNECTED);
        if (connected && running_) {
            // TODO: Read complete frames, validate them, and invoke recvCallback_.
            std::cout << "WPF client connected; IPC frame reader is not implemented yet.\n";
            while (running_) {
                DWORD available = 0;
                if (!PeekNamedPipe(pipe, nullptr, 0, nullptr, &available, nullptr)) break;
                Sleep(10);
            }
        }
        DisconnectNamedPipe(pipe);
        CloseHandle(pipe);
        pipeHandle_ = nullptr;
    }
}
