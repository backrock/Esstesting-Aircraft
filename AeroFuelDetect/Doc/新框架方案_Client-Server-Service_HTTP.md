# 新框架方案：Client / Server / Service（HTTP）

状态：**方案确定，未实施**。实施时另起分支，本文档随分支一起提交。
日期：2026-12-06

---

## 0. 一句话

客户端只连一个 Server；Server 只做调度、管理和数据出口；采集数据由各自的微服务保存并对外提供。三者之间全部走 HTTP/JSON，只绑本机回环。

---

## 1. 架构

```
Client (WPF, 可多个)
        │  HTTP 127.0.0.1:8710
        ▼
Server（调度 / 管理 / 数据出口）
        │  HTTP 127.0.0.1:8711
        ├──────────────────────────► serial-svc（COM2 / PLC）
        │  HTTP 127.0.0.1:8712
        └──────────────────────────► modbus-svc（以太网采集）
```

- **客户端只认识 Server 一个地址**，不直连、也不知道任何微服务的存在。
- 微服务只绑回环地址，端口不对外；客户端只认 Server 的地址（不做鉴权，本期不引入 Token/账号）。
- Server 是唯一对外门面，也是唯一负责"拉起谁、重启谁、退出顺序"的角色。

### 进程表

| 进程 | 端口 | 职责 | 自己的配置 | 自己的日志 |
|---|---|---|---|---|
| `WpfAppUI.exe`（Client） | 无监听 | 界面、曲线、报告 | UI 设置（布局、模板路径） | `logs\client\` |
| `ServerSvc.exe` | 8710（对外） | 调度、请求转发、自动化编排、下游管理、实时值缓存 | `config\core.json`、`config\IniSetting.ini`（试验参数） | `logs\server\` |
| `SerialSvc.exe` | 8711（仅回环） | COM2/PLC 通信、动作执行、坐标、串口那一路数据 + CSV | `config\serial.json`、`config\serial.ini`（坐标 8 键） | `logs\serial\` |
| `ModbusSvc.exe` | 8712（仅回环） | 三台模块轮询、标定、量程、那一路数据 + CSV | `config\modbus.json` | `logs\modbus\` |

---

## 2. 职责边界（硬约束）

**Client**
- 只做界面：显示实时值、画曲线、改参数、点按钮、生成报告。
- 报告由客户端自己出：向 Server 要两路区间数据，自己对齐、自己套模板出 Excel。
- 不写采集 CSV、不读别人的配置文件、不加载任何设备 DLL。

**Server**
- 接客户端请求，按目标转发给微服务；超时、断线、错误码统一翻译。
- 自动化流程编排：等待、发动作、等期望通道、判定超时。
- 管理下游：拉起、健康检查、崩溃重启、退出顺序、单实例互斥。
- 缓存最近一帧实时值，供多个客户端共享（避免每个客户端各打一遍设备）。
- 不做：协议帧、寄存器映射、标定换算、CSV 解析、报告生成。

**Service**
- 是数据的唯一所有者：谁采谁存，CSV 就是当前的"临时库"。
- 对外提供实时帧、区间查询、动作执行、自己的配置读写。
- 不感知别的服务，也不感知客户端。

**协议层**
- `hostlink` / `modbus` 的帧格式、动作→寄存器映射、时序，**保持现状不动**，整块编进对应微服务。

---

## 3. 通信选型：HTTP/1.1 + JSON

选定 HTTP，不用 gRPC、不用裸 socket，理由：

1. **可诊断**：现场没有调试器时，`curl http://127.0.0.1:8710/v1/health` 就能看清谁在线、谁超时，这是工控机上最值钱的能力。
2. **依赖轻**：C++ 侧一个 header-only 库即可，不需要 CMake/OpenSSL/代码生成；C# 侧 `HttpClient` 内置。
3. **数据实现可替换**：CSV 换成 SQLite 或时序库时，对外接口不变。
4. **多客户端天然**：HTTP 无状态，Server 侧只需一个实时值缓存。
5. **切换成本可控**：若将来数据面变成 >20 帧/秒 × 100 通道，或需要跨机器，再在旁边加 gRPC 流式端口，REST 接口保留。

约束：
- 只绑 `127.0.0.1`，不监听 `0.0.0.0`，现场不需要开防火墙端口。
- **本期不做鉴权**：没有 Token、没有账号、没有权限分级。客户端默认有全部权限，靠"只绑回环"这一条兜住。权限体系以后单独一轮再议。
- 接口路径带版本 `/v1/`；新增字段向后兼容，删改字段升 `/v2/`。

---

## 4. 接口契约

### 4.1 Client → Server

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/v1/health` | Server、各微服务在线状态、版本、启动时间 |
| GET | `/v1/live` | 合并后的最近一帧（Server 缓存） |
| GET | `/v1/series?src=&ch=&from=&to=&step=` | 区间数据，Server 转发给对应服务 |
| POST | `/v1/actions` | `{seq, action, params, timeoutMs}` 下发动作 |
| GET | `/v1/actions/{seq}` | 动作结果（可轮询到完成或超时） |
| GET | `/v1/auto/state` | 自动化：当前流程、步骤、进度、剩余等待 |
| POST | `/v1/auto/start` | `{flowId, waits}` |
| POST | `/v1/auto/stop` | 停止并等待当前步收尾 |
| GET/PUT | `/v1/config/ini` | 试验参数（Server 自己那份） |
| GET/PUT | `/v1/config/serial` | 坐标等串口配置（Server 转发给 serial-svc） |
| GET/PUT | `/v1/config/modbus` | 采集参数（Server 转发给 modbus-svc） |
| GET | `/v1/logs?src=&tail=` | 各服务日志尾（排障用，只读） |

### 4.2 Server → Service（两个服务同一套）

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/v1/health` | `{ok, name, uptime, device:{online, error}}` |
| GET | `/v1/live` | 最近一帧：`{t, channels{}, raw{}, online, err}` |
| GET | `/v1/series?ch=&from=&to=&step=` | 内存环形缓冲 + 自己的 CSV |
| POST | `/v1/execute` | `{seq, action, params, timeoutMs}` |
| GET | `/v1/execute/{seq}` | `{ok, why, tx, rx, executedAt, executionStarted}` |
| GET/PUT | `/v1/config` | 只读写自己那份配置 |
| POST | `/v1/shutdown` | 收尾：刷 CSV、关设备、退出 |

### 4.3 错误模型

```json
{ "ok": false, "code": "DEVICE_BUSY", "message": "serial port occupied by seq=1024" }
```

| HTTP | code | 含义 |
|---|---|---|
| 400 | `BAD_REQUEST` | 参数不合法 |
| 404 | `NOT_FOUND` | seq / 通道不存在 |
| 409 | `DEVICE_BUSY` | 设备被占用，未排队（沿用现行"忙就不排队"） |
| 422 | `REJECTED` | 安全门禁拒绝（未使能写、非法参数） |
| 504 | `TIMEOUT` | 下游超时 |
| 502 | `SERVICE_DOWN` | 微服务离线 |

### 4.4 动作幂等（安全红线）

- 客户端每次动作生成唯一 `seq`；重试必须复用同一 `seq`。
- 微服务保存最近 1024 条 `seq → 结果`；同 `seq` 重复到达只返回上次结果，**绝不重复执行**。
- 动作执行前记审计：`t, client, seq, action, params, tx, rx, result`。
- `executionStarted=true` 的命令在超时后不得自动重发，只能人工确认 —— 点火/定位属于这一类。

---

## 5. 数据模型与 CSV

### 5.1 一帧实时数据（`/v1/live`）

```json
{
  "t": "2026-12-06T10:31:02.480+08:00",
  "online": true,
  "err": "",
  "channels": { "pressure_in": 0.175, "pressure_out": -10.0, "flow": 0.09, "t_pt100_0": 25.31 },
  "raw":      { "pressure_in": 4012, "pressure_out": 0, "flow": 4090 }
}
```

- 时间戳由**数据的主人**打（谁采谁打），不接受下游改写。
- 通道名全局唯一，前缀区分来源：`modbus.pressure_in` / `serial.t1`（对外可省略前缀，`/v1/live` 里按 `sources` 分组）。

### 5.2 CSV 归属（当前当数据库用）

| 文件 | 写入者 | 内容 |
|---|---|---|
| `data\modbus\acq_YYYYMMDD.csv` | modbus-svc | 时间戳、压力、流量、PT100 各通道、raw、online |
| `data\serial\acq_YYYYMMDD.csv` | serial-svc | 时间戳、t1~t10、位置、动作 tag、结果、tx/rx 摘要 |

- 攒批落盘策略沿用现行口径（按行数攒批、退出前写完、强杀不丢已提交行）。
- 每份 CSV 只由自己的进程写，别人只读接口不读文件。
- 未来把 CSV 换成 SQLite：只改微服务内部，`/v1/series` 契约不变。

### 5.3 报告

- 客户端出：`GET /v1/series` 拉两路区间数据 → 按时间最近邻对齐，缺一侧标空 → 套现有 Excel 模板出报告。
- Server 不合并、不落盘、不生成报告，只把请求转给数据的主人。

---

## 6. 配置归属

| 文件 | 所有者 | 内容 |
|---|---|---|
| `config\core.json` | Server | 自动化流程、超时、下游地址/端口、日志上限 |
| `config\IniSetting.ini` | Server | 样品编号、软管型号、温湿度、日期、试验时长、边界条件 |
| `config\serial.json` | serial-svc | COM2、波特率、PLC 型号、动作表、重试与超时 |
| `config\serial.ini` | serial-svc | `SCANSHUC11`~`SCANSHUC18` 八个坐标 |
| `config\modbus.json` | modbus-svc | 三台设备、功能码、寄存器块、标定、量程、`poll_ms` |
| UI 设置 | Client | 窗口布局、显示偏好、报告模板路径 |

规则：
- 客户端改坐标 → `PUT /v1/config/serial` → Server 转给 serial-svc 落盘；客户端从不直接写文件。
- 每个进程启动读一次、常驻内存；保存先改内存再落盘；写盘失败不回滚内存，只报错并记日志，下次启动以文件为准。
- 公共字段（日志上限等）各份配置里各写一遍，不共享、不读取别人的。

---

## 7. 进程生命周期（Server 管理）

**启动**
1. 客户端或开机项启动 `ServerSvc.exe`；
2. Server 读 `core.json`，按顺序拉起 `ModbusSvc.exe` → `SerialSvc.exe`，参数 `--config <path> --port <n>`；
3. 每个服务就绪后 `GET /v1/health` 返回 `ok`；Server 最多等 10 s，超时记 Error 并继续（降级）；
4. 客户端连 8710，`/v1/health` 里能看到各服务状态；未就绪时界面显示"设备服务启动中"，不显示旧值。

**运行**
- Server 每 2 s 探活一次；连续 3 次失败 → 重启该服务（60 s 内最多 3 次），仍失败则标记离线并在界面出提示。
- 串口服务重启后必须重新握手并确认 PLC 状态，期间所有动作请求返回 `SERVICE_DOWN`。

**停止**
1. 客户端发 `POST /v1/auto/stop`，等当前动作收尾；
2. Server 依次 `POST /v1/shutdown` 给两个服务，等它们刷完 CSV、关设备；
3. 5 s 内未退出则强制结束，并在日志里记"未正常退出"；
4. Server 最后退出。

**单实例**
- 三个进程各自用命名互斥量保证单实例；串口被别的程序占用时，serial-svc 启动即报错退出，Server 在界面显示"COM2 被占用"。

---

## 8. 多客户端

- Server 允许 N 个客户端连接（HTTP 天然支持），会话无状态。
- 实时值由 Server 每 200 ms 向两个服务各取一帧并缓存；客户端 `GET /v1/live` 拿缓存，客户端数量不影响设备侧压力。
- 动作请求直接透传，不合并；自动化流程同一时刻只允许一个实例运行，第二个请求返回 `409`。

---

## 9. 时间与一致性

- 采样时间戳由采集方打，用同一台机器时钟。
- 曲线合并：按时间最近邻对齐，容差 1 个采样周期；超出容差标"缺值"，不插值。
- 报告与曲线使用同一份 `/v1/series` 语义，保证"看到的和报告里的"一致。

---

## 10. 目录与产物（建议）

```
AeroFuelDetect\
  CppService\
    src\
      server\        ServerSvc 宿主 + 调度 + 转发 + 下游管理
      svc_serial\    串口微服务（link 层 + motion 层 + 自己的配置/CSV）
      svc_modbus\    以太网微服务（轮询 + 标定 + 自己的配置/CSV）
      http\          共用 HTTP 封装（服务端/客户端、JSON、错误模型）
      protocol\      帧格式（不动）
      util\          logger / paths / inifile
    src_client\      （C# 侧，随 WPF）
  WpfUiClient\       客户端（只做 UI、曲线、报告）
  bin\               交付目录：WpfAppUI.exe、ServerSvc.exe、SerialSvc.exe、ModbusSvc.exe、config、logs、data
```

---

## 11. 非目标（这一轮明确不做）

- 不引入数据库（CSV 继续当库）。
- **不做鉴权**：不设 Token、账号、权限分级；只靠"仅绑回环"隔离。
- 不做 gRPC、不做跨机器访问、不做公网。
- 不做多语言客户端、不做负载均衡/网关。
- 不把串口微服务再拆成"硬件通信 + 动作业务"两个进程（代码内先分两层模块，进程边界留到后续）。
- 不改动任何协议帧、寄存器映射与动作时序。

---

## 12. 旧模块 → 新归属（实施对照）

| 旧位置 | 新归属 | 说明 |
|---|---|---|
| `device/fuel_device.*`、`protocol/hostlink.*`、`platform/serial_port.*` | serial-svc | 整块搬，帧与时序不动 |
| `device/modbus_hub.*`、`protocol/modbus_rtu.*` | modbus-svc | 整块搬，标定/量程跟着走 |
| `device/device_bus.*` | serial-svc | 串口独占线程归它自己 |
| `business/command_router.*` 的动作表与寄存器映射 | serial-svc | 动作名→寄存器只在服务内部 |
| `business/detect_flow.*` 的采集/判定 | Server（编排）+ 各自服务（数据） | 判定依赖两路数据，留编排层 |
| `trend/trend_store.*` | 拆开：实时/历史查询进各自服务，展示逻辑进 Client | 谁的数据谁答 |
| `report/report_csv.*`、`report/report_build.*`、`storage/csv_writer.*` | modbus-svc / serial-svc / Client | 采集 CSV 归服务，报告归客户端 |
| `config/ini_store.*` | Server（试验参数）+ serial-svc（坐标） | 一份物理文件拆两份 |
| `core/core_engine.*` | Server | 只留调度、转发、编排、下游管理 |
| `core/core_api.*`（26 个导出） | Server 的 HTTP 路由 | 客户端从 P/Invoke 改为 HTTP |

---

## 13. 验收口径（给实施分支用）

1. `GET /v1/health`：三个服务全在线，错误信息可读。
2. 拔掉 Modbus 网线：2 个采样周期内 `/v1/live` 的 `online=false`，界面不显示旧值；恢复后自动重连。
3. 同一动作 `seq` 连发 3 次：串口只收到一次帧（日志 tx 计数为 1）。
4. 动作执行中强杀客户端：采集与 CSV 不中断，重连后曲线连续。
5. 强杀 serial-svc：Server 3 次探活内重启它；期间动作请求返回 `502`，不排队、不重发。
6. 正常退出：两份 CSV 行数与内存计数一致，无 `.tmp` 残留。
7. 报告数据与曲线同区间同通道数值一致（容差同采样分辨率）。
8. 双开 `SerialSvc.exe`：第二个实例立即退出并给出"COM2 已占用"。

---

## 14. 待定项

- 客户端是否需要"多窗口/多实例"同时连一个 Server（当前按支持、但现场只跑一个设计）。
- 曲线长区间（>1 天）查询是否需要服务端降采样（`step` 参数已预留）。
- 报告模板路径是放 Client 配置还是由 Server 下发（当前按 Client 本地配置）。
