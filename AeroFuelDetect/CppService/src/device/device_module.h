#pragma once
// ============================================================================
// 设备模块的统一接口（Engine 只按注册表遍历，不再逐个写 if）
// ----------------------------------------------------------------------------
// 每个设备模块（COM2/plc、Modbus TCP、以后的 COM1/COM3...）都实现这一套：
//   Name()        模块名（日志与快照里的标识）
//   LoadConfig()  只读自己的那段配置，别人的配置不碰
//   Open()        打开端口/连接（失败怎么处理由模块自己决定，可降级运行）
//   Start()       起自己的采集线程
//   Stop()        停线程、关端口
//   Info()        一行状态，进快照的 modules 段
//   ActionNames() 自己声明能接受的动作名，Engine 汇总时查重，重名直接启动失败
//
// 约定：动作名全局唯一。以后新增模块只要在这张表里加一条，Router 不认识任何
// 具体动作名，只按名字转发给对应模块。
// ============================================================================
#include <string>
#include <vector>

#include "util/json_min.h"

namespace module {

class DeviceModule {
public:
    virtual ~DeviceModule() = default;

    virtual const char* Name() const = 0;
    virtual bool LoadConfig(const jsonx::Value& cfg, std::string& err) = 0;
    virtual bool Open() = 0;
    virtual bool Start(std::string& err) = 0;
    virtual void Stop() = 0;
    virtual std::string Info() const = 0;
    virtual std::vector<std::string> ActionNames() const { return {}; }
};

} // namespace module
