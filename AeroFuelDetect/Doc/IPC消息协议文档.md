# IPC 消息协议（初始约定）

## 传输与封包
使用 Windows 本机命名管道 `\\.\pipe\AeroFuelPipe`，字节流模式。每条消息为 UTF-8 JSON 对象，末尾以一个 LF (`\n`) 分隔；接收端必须支持一次读取到半帧或多帧。服务端和客户端需要采用相同的帧格式。

```json
{"msgType":101,"payload":{"timestamp":1763965432123,"pressure":12.34,"temperature":25.6,"isAlarm":false,"alarmInfo":""}}
```

`payload` 始终为 JSON 值；命令尚无参数时使用 `{}`。JSON 字段名大小写不敏感。协议实现应限制最大帧长、校验 JSON 与消息类型，并妥善处理断连；具体上限在生产实现中配置。

## 消息编号
| 方向 | 编号 | 名称 | 用途 |
| --- | ---: | --- | --- |
| UI → 服务 | 1 | `Cmd_StartDetect` | 开始检测 |
| UI → 服务 | 2 | `Cmd_StopDetect` | 停止检测 |
| UI → 服务 | 3 | `Cmd_Reset` | 复位 |
| 服务 → UI | 101 | `Data_RealTime` | 实时压力、温度和时间戳 |
| 服务 → UI | 102 | `Data_Status` | 设备状态与报警 |
| 服务 → UI | 103 | `Data_Result` | 检测结果 |

## 实时数据字段
- `timestamp`: Unix epoch 毫秒，整数。
- `pressure`, `temperature`: 数值。
- `isAlarm`: 布尔值。
- `alarmInfo`: 报警描述字符串。

## 实现状态
WPF 客户端按上述 JSON 行协议发送和接收。C++ 命名管道服务端目前仅包含生命周期骨架，尚未实现帧解析/序列化和并发写保护；实现这部分后再进行客户端联调。
