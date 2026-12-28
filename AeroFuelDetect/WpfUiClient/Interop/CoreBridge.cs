// =============================================================================
// CoreBridge：WPF 与 CommonLib.dll 之间唯一的"取数桥"
//
// 职责：
//   1) 启动 DLL 引擎（CoreApi 实例启动），把初始 state/config/ini 灌进八个窄模型；
//   2) 每 3 秒拉一次快照 + 日志（轮询模式，没有订阅、没有推送）；
//   3) 维护"全局唯一一份 LatestSnapshot"，所有页面/流程/状态灯都读它；
//   4) 试验数据落表（ApplySnapshot）：判断当前步是否处于试验段，
//      按秒聚合成 SampleRow，并插入"温度段/热流段/样品段"分隔行。
//
// 试验数据口径（返工多次后定型，改之前务必理解）：
//   只有三个位置燃烧过程中的数据才算试验数据——温度段（第 5/17 步）、
//   热流段（第 8/14 步）、样品段（第 11 步）。校准段不算。
//   判据是 flow.Phase==Running && inTestSegment && running && !_captureClosed。
//   关火/回原点后 _captureClosed 锁住，直到下一次 START_TEST 才解锁。
//
// 界面是纯消费者：不订阅、不算寄存器、不拼报文。
// =============================================================================
using System;
using System.Globalization;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using static WpfAppUI.Interop.SnapshotMapper;
using WpfAppUI.Services;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Interop
{
    /// <summary>
    /// Pulls live data out of CommonLib.dll into the shared view model.
    /// The UI is a pure consumer: it polls the DLL every three seconds, it does not
    /// subscribe to anything and it never computes a register or a frame.
    /// </summary>
    public sealed class CoreBridge
    {
        private long _logCursor;
        private bool _started;
        
        private bool _pulling;
        private bool _wasRunning;
        /// <summary>本轮试验是否已由“流程收尾”结算过（2026-12-17）。
        /// “停止”按钮不发 001F，PLC 的 RUN1 一直是 1，只靠 run 位触发导出会一条数据都不落；
        /// 所以导出改由流程收尾主动触发，run 位只作兜底，靠这个标记去重。</summary>
        private bool _runSettled;
        /// <summary>本轮收尾是否“只存数据、不出报告”（样品测试中途停止）。run 位/关火这些余波
        /// 也要沿用同一口径，否则停止之后还会补出一份报告。</summary>
        private bool _runOnlyData;
        private readonly FrameRing _frameRing = new();
        internal FrameRing Frames => _frameRing;
        internal int TakeFrames(out SampleFrame[] frames, out long dropped)
            => _frameRing.Take(out frames, out dropped);

        // 流程线程 → UI 线程：结算结果只以纯数据包过界，界面只负责插行 / 赋值。
        // 每个元素都带流程号（"MAIN" / "TEMP" / "HEAT"）：三条流程的数据各自独立，
        // UI 线程按号把包送给那条流程自己的表、平均值、顶部五格，绝不串台。
        private readonly System.Collections.Concurrent.ConcurrentQueue<(string Flow, FlowRowPacket P)> _rowQ = new();
        private readonly System.Collections.Concurrent.ConcurrentQueue<(string Flow, FlowAvgPacket P)> _avgQ = new();
        private readonly System.Collections.Concurrent.ConcurrentQueue<(string Flow, FlowNotePacket P)> _noteQ = new();
        /// <summary>本秒是否在“采集/记录”状态（点火燃烧中）。UI 线程每 300 ms 读它来切 CaptureActive。</summary>
        private volatile bool _captureFlag;
        /// <summary>“复位平均值”请求挂在哪个流程号上：只有那条流程的后台事务能取走，另一条流程看不到。</summary>
        private volatile string? _resetAvgFlow;
        private JsonElement? _latestSnapshot;

        private DateTime _lastSnapshotPublishedAt;
        private DateTime _lastCsvPathAt;
        // 数据停更：DLL 那边一次取走全部待取帧，空数组就表示"没有新帧"。
        // 这里只负责记一条日志（不弹框、不动布局），恢复时再补一条。
        private const int StaleAfterMs = 1500;
        private long _lastFrameWallMs;
        private bool _staleLogged;

        /// <summary>
        /// 本窗口唯一一份实时快照。所有页面、流程、状态灯都从 AppHost.Bridge 取，
        /// 不允许再各自调用 CoreApi.Snapshot()。换窗口 = 换一份，状态不串台。
        /// </summary>
        public JsonElement? LatestSnapshot => _latestSnapshot;

        /// <summary>原生调用入口（命令槽/调用队列都在 AppHost.Core 那一份实例里）。</summary>
        private readonly CoreApi _core;

        // 依赖注入：只拿自己真正要写的那几个窄模型，不接任何“外壳 VM”。
        private readonly LiveValuesViewModel _live;
        private readonly AverageViewModel _avgMain;
        private readonly AverageViewModel _avgTemp;
        private readonly AverageViewModel _avgHeat;
        private readonly FlowTopViewModel _topMain;
        private readonly FlowTopViewModel _topTemp;
        private readonly FlowTopViewModel _topHeat;
        private readonly EnvironmentViewModel _env;
        private readonly ConditionsViewModel _cond;
        private readonly FlowRowsViewModel _flows;
        private readonly StatusBarViewModel _status;
        private readonly ModeWatchViewModel _watch;
        private readonly TrendFeedViewModel _trend;

        public CoreBridge(CoreApi core, LiveValuesViewModel live,
                          AverageViewModel avgMain, AverageViewModel avgTemp, AverageViewModel avgHeat,
                          FlowTopViewModel topMain, FlowTopViewModel topTemp, FlowTopViewModel topHeat,
                          EnvironmentViewModel env, ConditionsViewModel cond, FlowRowsViewModel flows,
                          StatusBarViewModel status, ModeWatchViewModel watch, TrendFeedViewModel trend)
        {
            _core = core;
            _live = live;
            _avgMain = avgMain;
            _avgTemp = avgTemp;
            _avgHeat = avgHeat;
            _topMain = topMain;
            _topTemp = topTemp;
            _topHeat = topHeat;
            _env = env;
            _cond = cond;
            _flows = flows;
            _status = status;
            _watch = watch;
            _trend = trend;
        }

        /// <summary>按流程号取那条流程自己的平均值 / 顶部读数 / 表格，三条流程互不串台。</summary>
        private (AverageViewModel Avg, FlowTopViewModel Top, FlowTable Table) Target(string flow)
            => flow?.ToUpperInvariant() switch
            {
                "TEMP" => (_avgTemp, _topTemp, _flows.TempFlow),
                "HEAT" => (_avgHeat, _topHeat, _flows.HeatFlow),
                _ => (_avgMain, _topMain, _flows.SampleFlow)
            };

        /// <summary>快照发布事件，按 1 秒节流；订阅者只读这份快照，不再单独取数。</summary>
        public event Action<JsonElement>? SnapshotUpdated;

        /// <summary>
        /// IniSetting.ini 载入内存完成（启动时异步，可能在页面 Loaded 之后）。
        /// 信息页要在这一刻之后才能把「这条试验的样品名称」盖上去，否则会被 ini 冲回旧值。
        /// </summary>
        public event Action? IniLoaded;

        public bool Started => _started;

        public async Task StartAsync()
        {
            if (_started) return;

            var result = await _core.RunAsync(() =>
            {
                if (!_core.Start("", out var error))
                    return (Started: false, Error: error, State: (JsonElement?)null,
                            Ini: (JsonElement?)null);
                return (Started: true, Error: "", State: _core.State(),
                        Ini: (JsonElement?)Services.IniSettingStore.LoadView());
            });

            if (!result.Started)
            {
                _status.AppendLog("核心启动失败：" + result.Error);
                return;
            }

            // 参数文件归 WPF：C++ 不再持有 IniSetting.ini 的镜像，也不再需要推送。
            _started = true;
            
            _status.AppendLog("CommonLib 已加载：进程内直接调用（无服务进程 / 无命名管道 / 无订阅发布）");
            if (result.State is { } st) ApplyState(st);
            if (result.Ini is { } ini) ApplyIni(ini);
        }

        /// <summary>
        /// IniSetting.ini values straight from the DLL: the old Form1B/1C/1D fields
        /// are filled with what the operator left in the file, not with blanks.
        /// </summary>
        private void ApplyIni(JsonElement ini)
        {
            if (ini.TryGetProperty("basic", out var b) && b.ValueKind == JsonValueKind.Object)
            {
                _env.SampleId = GetString(b, "sample_id", _env.SampleId);
                _env.HoseModel = GetString(b, "hose_model", _env.HoseModel);
                _env.EnvTemp = GetDouble(b, "temp_c", _env.EnvTemp);
                _env.EnvHumidity = GetDouble(b, "humidity_pct", _env.EnvHumidity);
                _env.TestDate = GetString(b, "date", _env.TestDate);
                // 样品段时长以秒为准（SCANSHUC40）；分钟视图由 SampleSeconds setter 自己算。
                _cond.SampleSeconds = (int)GetDouble(b, "sample_seconds", _cond.SampleSeconds);
            }
            if (ini.TryGetProperty("position", out var p) && p.ValueKind == JsonValueKind.Object)
            {
                _env.SafeMove = GetDouble(p, "safe_move", _env.SafeMove);
                _env.D_Data1 = GetString(p, "temp_cal_h", _env.D_Data1);
                _env.D_Data2 = GetString(p, "temp_cal_d", _env.D_Data2);
                _env.D_Data3 = GetString(p, "heat_cal_h", _env.D_Data3);
                _env.D_Data4 = GetString(p, "heat_cal_d", _env.D_Data4);
                _env.D_Data5 = GetString(p, "sample_h", _env.D_Data5);
                _env.D_Data6 = GetString(p, "sample_d", _env.D_Data6);
                _env.D_Data7 = GetString(p, "safe_move", _env.D_Data7);
                // The eighth frame word is always 0000 (old Form1C Button8:
                // D_Data8 = HEX4W2(0)); it is never sent as a coordinate.
                _env.D_Data8 = "0";
            }
            if (ini.TryGetProperty("test", out var t) && t.ValueKind == JsonValueKind.Object)
            {
                _live.AirVelocity = GetDouble(t, "air_velocity", _live.AirVelocity);
                // 试验边界条件九项（BC1..BC9）是现场手填，由 WPF 自己显示、自己保存到
                // Ui\config\IniSetting.ini；这里不再每帧用 C++ 的 ini 快照回写输入框，
                // 否则现场正在填的数会被 300ms 一次的快照冲掉。
            }
            // 边界条件只有这一条载入通道：21..29 → BC1..BC9（BC9 顺手同步表格用的 WaterRate）。
            Services.TestConditions.LoadInto(_cond);
            // 旧 Form1B 十项基本信息：启动时从 IniSetting.ini（SCANSHUC1..10）带入，
            // 页面保存时再写回；只在这里读一次，免得每帧刷新冲掉现场正在填的字。
            Services.BasicInfoStore.LoadInto(_env.BasicInfo);
            // 检测依据统一成国标（用户 2026-12-23 定：本期只做国标，美式 AC 20-135 暂不可选）。
            // 旧 ini 里这一格可能是空、也可能是随手写的别的字；只在这里规范一次，
            // 之后页面显示、保存写回、报告表头三处用到的都是同一个值。
            if (_env.BasicInfo.TestBasis != "GB/T 29592-2013")
                _env.BasicInfo.TestBasis = "GB/T 29592-2013";
            _live.RaiseAll(); _env.RaiseAll(); _cond.RaiseAll(); _status.RaiseAll();       // after every block, not between them
            var count = Services.IniSettingStore.Load().Count;
            _status.AppendLog($"IniSetting.ini 已由 WPF 读取：{count} 个键，样品 {_env.SampleId}，样品段时长 {_cond.SampleSeconds} 秒（SCANSHUC40）");
            IniLoaded?.Invoke();
        }

        public void Stop()
        {
            if (!_started) return;
            _core.Stop();
            _started = false;
        }

        /// <summary>One UI tick: native reads run off-thread; only view-model updates run on the UI thread.</summary>
        public async Task PullAsync()
        {
            if (!_started || _pulling) return;
            _pulling = true;
            try
            {
                var since = _logCursor;
                var result = await _core.RunAsync(() =>
                {
                    var samples = _core.Samples();
                    var state = _core.State();
                    var (lines, cursor) = _core.Logs(since);
                    return (Samples: samples, State: state, Lines: lines, Cursor: cursor);
                });

                // 一次取回来的是一组帧（通常 1 帧，界面卡过就是 2~N 帧）：
                // 逐帧按顺序喂给同一套处理，表格/均值/曲线的分母都不会少。
                var frames = 0;
                if (result.Samples is { ValueKind: JsonValueKind.Array } arr)
                {
                    foreach (var frame in arr.EnumerateArray())
                    {
                        ApplySnapshot(frame);
                        _latestSnapshot = frame.Clone();
                        frames++;
                    }
                }

                if (frames > 0)
                {
                    if (_staleLogged)
                    {
                        _staleLogged = false;
                        _status.AppendLog("数据恢复：重新收到 PLC 采集帧。");
                    }
                    _lastFrameWallMs = Environment.TickCount64;
                    var now = DateTime.UtcNow;
                    if (_lastSnapshotPublishedAt == default ||
                        (now - _lastSnapshotPublishedAt).TotalMilliseconds >= 1000)
                    {
                        _lastSnapshotPublishedAt = now;
                        if (_latestSnapshot is { } latest) SnapshotUpdated?.Invoke(latest);
                    }
                }
                else if (_lastFrameWallMs != 0 &&
                         Environment.TickCount64 - _lastFrameWallMs > StaleAfterMs && !_staleLogged)
                {
                    // 空数组＝DLL 里没有新帧：PLC 无回应，或写动作/重试占着串口。
                    // 只记一条，恢复时补一条，绝不每 300 ms 刷屏。
                    _staleLogged = true;
                    _status.AppendLog($"数据停更：超过 {StaleAfterMs} ms 没有新采集帧（PLC 无回应或串口被占用）。");
                }

                if (result.State is { } st) ApplyState(st);

                // run 1→0：不管是手动停止、流程走完 TEST_END，还是异常停止，都按
                // “开始到停止这一段”生成 Excel；数据行一直在 WPF 这边攒着，C++ 不落文件。
                // 兜底：流程收尾已经把本轮结算过（_runSettled）就不再重复出。
                var running = _status.LabelRUN1 == 1;
                if (_wasRunning && !running && !_runSettled)
                    AppHost.Current.Saver.OnRunStopped("试验停止 / 回原点", withReport: !_runOnlyData);
                _wasRunning = running;

                if (result.Cursor != _logCursor)
                {
                    foreach (var line in result.Lines) _status.AppendLog(line);
                    _logCursor = result.Cursor;
                }
            }
            finally
            {
                _pulling = false;
            }
        }

        private void ApplySnapshot(JsonElement c)
        {
            _live.T1 = GetDouble(c, "t1", _live.T1);
            _live.T2 = GetDouble(c, "t2", _live.T2);
            _live.Pressure = GetDouble(c, "pressure", _live.Pressure);
            _live.Flow = GetDouble(c, "flow", _live.Flow);
            var plcOkNow = GetBool(c, "plc_ok", false);
            // PLC 上电就绪握手（手册 2-4-4，现场实测约 59 s）：这段显示"PLC 启动中"，
            // 不弹故障、不记通信中断——它不是通讯坏了，只是 PLC 还没初始化完。
            var plcStarting = GetBool(c, "plc_starting", false);
            var plcStartSec = (int)GetDouble(c, "plc_start_sec", 0);
            _live.PlcOk = plcOkNow;
            _status.ModbusOk = GetBool(c, "modbus_ok", false);
            // 仿真下 C++ 不再拼假报文，raw_frame 为空；这一格改为固定文案，避免停在上一帧的真实报文。
            var rawFrame = GetString(c, "raw_frame", "");
            _status.Label2T0 = string.IsNullOrWhiteSpace(rawFrame)
                ? WpfAppUI.Localization.Lang.Translate("仿真模式（未发帧）")
                : rawFrame;
            _status.Label2T1 = GetString(c, "reg_text", _status.Label2T1);
            _status.PlcEndCode = GetString(c, "plc_end_code", _status.PlcEndCode);
            _status.LabelRUN1 = GetBool(c, "run", false) ? 1 : 0;
            if (plcStarting)
                _status.DeviceState = WpfAppUI.Localization.Lang.Translate("PLC 启动中")
                                      + $"（{plcStartSec} s）";
            else
                _status.DeviceState = plcOkNow
                    ? WpfAppUI.Localization.Lang.Translate("在线 / PLC 通讯正常")
                    : WpfAppUI.Localization.Lang.Translate("PLC 无应答");

            // 回读字（只读显示）：DM0018 的三个到位灯 + DM001A 的输出去回读
            _status.AckTemp = GetBool(c, "ack_temp", _status.AckTemp);
            _status.AckHeat = GetBool(c, "ack_heat", _status.AckHeat);
            _status.AckSample = GetBool(c, "ack_sample", _status.AckSample);
            _status.Out1 = GetBool(c, "out1", _status.Out1);
            _status.Out2 = GetBool(c, "out2", _status.Out2);
            _status.Out3 = GetBool(c, "out3", _status.Out3);
            // 状态字显示：主值十六进制（与报文逐字对照），括号里补十进制四位
            // （旧工程 LabelDT24/26 曾按十进制串取位，留作对照）。到位灯由 C++ 算成 bool。
            _status.StatusLimitText = StatusWordText("DM0018", c, "status_limit_raw");
            _status.StatusOutText = StatusWordText("DM001A", c, "status_out_raw");
            // 定位页实时位置：AR 区三轴（只读，A276~A279 旋转/升降 + A322~A323 前后），旋转按 ±4348↔±90° 换算，高度/距离 ÷10。
            _env.ArOk = GetBool(c, "ar_ok", false);
            _env.ArRot = (int)GetDouble(c, "ar_rot", _env.ArRot);
            _env.ArHeight = (int)GetDouble(c, "ar_height", _env.ArHeight);
            _env.ArDist = (int)GetDouble(c, "ar_dist", _env.ArDist);
            // AR 原始报文（两帧 TX/RX 原样字符串），定位页与状态监视页直接显示。
            _env.ArFrameText = GetString(c, "ar_frame", _env.ArFrameText);
            // D74 脉冲目标值（D70~D77 诊断块，只在 A 区窗口期读）：定位页一行显示，平时是 0。
            _env.Dm0074 = (int)GetDouble(c, "dm0074", _env.Dm0074);
            _watch.TickModeWatch();

            var ts = (long)GetDouble(c, "timestamp", 0);
            // 曲线只画以太网 I/O 模块（192.168.1.11/.12）自己的实时值。模块断线、
            // 通道没接线、模块回 0x8000（通道无效）时这里给 NaN：曲线断开、顶部显示
            // "--"，绝不回退 PLC 串口的读数——两套系统本来就互不相干，混用会让
            // "网线拔了还在出数"看起来像真机在测。
            var invalid = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
            double curveP = double.NaN, curveT = double.NaN, curveF = double.NaN;
            // 各支路的全部通道：一屏多曲线（压力1/2/3…）靠它，曲线页不再只认一个 pressure。
            var modules = new System.Collections.Generic.Dictionary<string, double>(StringComparer.Ordinal);
            if (c.TryGetProperty("modbus", out var mbv) && mbv.ValueKind == JsonValueKind.Object)
            {
                // 仿真开关只在 C++ 侧（modbus.json 的 simulate）；这里只读标志做提示，
                // 不参与任何计算——仿真和真机走的是同一套 values 字段。
                var mbSim = mbv.TryGetProperty("simulate", out var simv) &&
                            simv.ValueKind == JsonValueKind.True;
                _status.ModbusSimulateText = mbSim
                    ? WpfAppUI.Localization.Lang.Translate("Modbus 仿真（无报文）")
                    : "";
                if (mbv.TryGetProperty("invalid", out var inv) && inv.ValueKind == JsonValueKind.Array)
                {
                    foreach (var one in inv.EnumerateArray())
                    {
                        var name = one.GetString();
                        if (!string.IsNullOrEmpty(name)) invalid.Add(name);
                    }
                }
                if (mbv.TryGetProperty("values", out var mv) && mv.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in mv.EnumerateObject())
                    {
                        var name = prop.Name;
                        if (name == null) continue;
                        if (!(name.StartsWith("pressure", StringComparison.Ordinal) ||
                              name.StartsWith("flow", StringComparison.Ordinal) ||
                              name.StartsWith("pt", StringComparison.Ordinal))) continue;
                        if (invalid.Contains(name)) continue;
                        if (prop.Value.ValueKind != JsonValueKind.Number) continue;
                        if (prop.Value.TryGetDouble(out var dv) && double.IsFinite(dv)) modules[name] = dv;
                    }
                    curveP = ModuleValue(mv, invalid, "pressure");
                    curveT = ModuleValue(mv, invalid, "pt1");
                    curveF = ModuleValue(mv, invalid, "flow");
                }
                // 进口压力 / 进口流量 / 出口压力 / 出口流量：优先取 192.168.1.11 模拟量模块
                // 自己的工程量（快照 devices 段里的 eng 对象，本机标定换算后的值）。
                // 汇总口在线时 .11 处于待命、eng 为空，就退回 values 里的同名字段（APP 转发的数）。
                // 直连模式下这条路径与 3.1 节的两点标定完全一致，不再经过 ÷100。
                var analogEng = new System.Collections.Generic.Dictionary<string, double>(StringComparer.Ordinal);
                if (mbv.TryGetProperty("devices", out var mdev) && mdev.ValueKind == JsonValueKind.Array)
                {
                    foreach (var one in mdev.EnumerateArray())
                    {
                        if (GetString(one, "role", "") != "analog") continue;
                        if (!one.TryGetProperty("eng", out var eng) || eng.ValueKind != JsonValueKind.Object) continue;
                        foreach (var p in eng.EnumerateObject())
                            if (p.Value.ValueKind == JsonValueKind.Number &&
                                p.Value.TryGetDouble(out var ev) && double.IsFinite(ev))
                                analogEng[p.Name] = ev;
                    }
                }
                void PreferAnalog(ref double slot, string name)
                {
                    if (analogEng.TryGetValue(name, out var av)) slot = av;
                }
                PreferAnalog(ref curveP, "pressure");
                PreferAnalog(ref curveF, "flow");
                _live.TrendPOut = analogEng.TryGetValue("pressure2", out var apOut)
                    ? apOut
                    : (modules.TryGetValue("pressure2", out var mpOut) ? mpOut : double.NaN);
                _live.TrendFOut = analogEng.TryGetValue("flow2", out var afOut)
                    ? afOut
                    : (modules.TryGetValue("flow2", out var mfOut) ? mfOut : double.NaN);
                // 出口温度取 PT100 第 2 路（pt2），只给样品段用；曲线页仍只画 pt1。
                _live.TrendTOut = modules.TryGetValue("pt2", out var mtOut) ? mtOut : double.NaN;
                _trend.TrendSource = DescribeSource(mbv);
                _trend.TrendSourceBrief = DescribeSourceBrief(mbv);
            }
            else
            {
                _status.ModbusSimulateText = "";
                _trend.TrendSource = "无采集链路（快照里没有 modbus 段）";
                _trend.TrendSourceBrief = _trend.TrendSource;
            }
            _live.TrendP = curveP;
            _live.TrendT = curveT;
            _live.TrendF = curveF;
            _trend.AddTrendPoint(ts, curveP, curveT, curveF, modules);
            // 曲线历史由 WPF 自己留档（每秒一行），Excel / 报告都不用它，与串口数据完全分开。
            AppHost.Current.Curves.Append(ts, curveP, curveT, curveF);

            // Form1D: seven thermocouples + water in/out + gas analyser values.
            if (c.TryGetProperty("channels", out var ch) && ch.ValueKind == JsonValueKind.Object)
            {
                _live.T3 = GetDouble(ch, "t3", _live.T3);
                _live.T4 = GetDouble(ch, "t4", _live.T4);
                _live.T5 = GetDouble(ch, "t5", _live.T5);
                _live.T6 = GetDouble(ch, "t6", _live.T6);
                _live.T7 = GetDouble(ch, "t7", _live.T7);
                _live.T8 = GetDouble(ch, "t8", _live.T8);
                _live.T9 = GetDouble(ch, "t9", _live.T9);
                // 进水 / 出水那两格直接跟这两路通道：DM0007 / DM0008 就是每秒一个字，
                // 待机（还没开始试验、没有每秒行）也必须有值，不能等流程行。
                _live.WaterIn = _live.T8;
                _live.WaterOut = _live.T9;
                // 热流速率 / 热通量同源：Q = 69.745 × 流量 × (T9−T8)，只要水温和流量到手就能算，
                // 不必等“每秒行”。通道一秒才更新一次，所以界面视觉上仍是 1 Hz 跳动。
                _live.HeatRate = HeatCalc.Watts(_live.WaterRate, _live.T8, _live.T9);
                _live.HeatFlux = HeatCalc.FluxKwM2(_live.HeatRate);
                _status.O2 = GetDouble(ch, "o2_pct", _status.O2);
                _status.CO = GetDouble(ch, "co_ppm", _status.CO);
            }

            // 一帧进环：这里只做“存下来”，不做任何统计。取帧、累加、1 秒结算、满 120 秒定版
            // 全部在流程的“后台事务”里做（SampleTestWork / ThermoCalWork 的那一拍）。
            // 一帧进环：这里只做“存下来”，不做任何统计。表格、120 秒均值、进度判定
            // 全部留给流程循环按秒来取（泵线程与流程线程之间靠这个环解耦，谁也不等谁）。
            _frameRing.Push(new SampleFrame(
                ts,
                _live.T1, _live.T2, _live.T3, _live.T4, _live.T5, _live.T6, _live.T7,
                _live.T8, _live.T9, _live.WaterRate,
                _live.TrendP, _live.TrendT, _live.TrendF, _live.PlcOk));

            _status.ElapsedMs = (long)GetDouble(c, "elapsed_ms", _status.ElapsedMs);
        }

        /// <summary>UI 线程：把三条流程线程结算好的行 / 均值 / 备注取走，按流程号各归各页。</summary>
        public void DrainToUi()
        {
            var on = _captureFlag;
            if (on && !_live.CaptureActive)
            {
                _flows.ReportArmed = true;
                _status.AppendLog("进入试验段，按秒记录试验数据；结束（回原点 / 关火）后自动导出。");
            }
            _live.CaptureActive = on;

            (string Flow, FlowNotePacket P) note;
            while (_noteQ.TryDequeue(out note))
            {
                // 分段提示只进状态日志，不再往表格里插“—— 热流段 ——”这类分隔行
                _status.AppendLog(note.P.Text);
            }

            (string Flow, FlowAvgPacket P) avg;
            while (_avgQ.TryDequeue(out avg))
            {
                var target = Target(avg.Flow);
                target.Avg.SetComputedAverages(avg.P.Temps, avg.P.Frames, avg.P.Freeze);
                if (avg.P.Freeze) target.Avg.AvgCountDownDone = true;
            }

            (string Flow, FlowRowPacket P) item;
            while (_rowQ.TryDequeue(out item))
            {
                var target = Target(item.Flow);
                var row = item.P;
                target.Avg.SetSecondAverages(row.Temps);
                // 顶部五格全部实时：这一秒的进水/出水/热流速率/热通量（不再有段内均值）
                target.Top.Set(row.WaterRate, row.WaterIn, row.WaterOut, row.HeatRate, row.HeatFlux);
                // 界面「实时值」的唯一写者就是这一秒的采样行：进/出水、热流速率、热通量
                // 都按 1 Hz 刷新（与设备侧每秒一个字对齐）。各流程自己的 Top 只留给
                // 报告与阶段看板内部用，界面上不再出现第二份同名读数。
                _live.WaterIn = row.WaterIn;
                _live.WaterOut = row.WaterOut;
                _live.HeatRate = row.HeatRate;
                _live.HeatFlux = row.HeatFlux;

                var sample = new SampleRow
                {
                    Date = row.Time.ToString("yyyy-MM-dd"),
                    Time = row.Time.ToString("HH:mm:ss.fff"),
                    T1 = row.T1, T2 = row.T2, T3 = row.T3, T4 = row.T4,
                    T5 = row.T5, T6 = row.T6, T7 = row.T7,
                    WaterIn = row.WaterIn, WaterOut = row.WaterOut,
                    TestSeconds = row.TestSeconds,
                    WaterRate = row.WaterRate,
                    HeatRate = row.HeatRate,
                    HeatFlux = row.HeatFlux,
                    Pressure = row.Pressure, FluidTemp = row.FluidTemp, Flow = row.Flow,
                    State = "运行",
                    Segment = row.Segment
                };
                // 每秒一条都进“全过程数据”（样品流程按段落实例 raw.json；校准流程段末导 xlsx）；
                // 只有样品段、燃烧满 120 秒之后的行进报告表格。
                target.Table.AppendRaw(sample);
                // 阶段看板（样品测试页的曲线 + 当前值）直接吃这一秒的整行：不分段、不等 120 秒。
                RowTap?.Invoke(item.Flow, sample);
                if (row.InReport)
                {
                    sample.No = target.Table.NextNo;
                    target.Table.Append(sample);
                }
            }
        }

        internal void SetCapture(bool on) => _captureFlag = on;

        /// <summary>
        /// 每秒一条“全过程行”（任何燃烧段都有，不等 120 秒）：界面挂这个口子喂阶段看板的曲线。
        /// 参数是流程号 + 那一行；由界面自己挂、自己摘（页面卸载时置 null）。
        /// </summary>
        internal Action<string, SampleRow>? RowTap { get; set; }

        // 流程线程 → UI 线程的三个投放口（只放纯数据包，不碰任何控件）。
        // 三条流程的数据端口各自带流程号：MAIN / TEMP / HEAT 的包只进各自的表/平均值/顶部。
        internal void PublishRows(string flow, List<FlowRowPacket> rows)
        {
            foreach (var p in rows) _rowQ.Enqueue((flow, p));
        }
        internal void PublishAverages(string flow, List<FlowAvgPacket> avgs)
        {
            foreach (var p in avgs) _avgQ.Enqueue((flow, p));
        }
        internal void PublishNotes(string flow, List<FlowNotePacket> notes)
        {
            foreach (var p in notes) _noteQ.Enqueue((flow, p));
        }

        /// <summary>操作员按“复位平均值”：只立一个标记，由那条流程的后台事务在它那一拍里清自己那份累加器。</summary>
        public void ResetAvgAccumulators(string flow) => _resetAvgFlow = flow;

        /// <summary>只让标记所属的那条流程取走；另一条流程来取不算数，标记留着给对方。</summary>
        internal bool TryConsumeResetRequest(string flow)
        {
            var cur = _resetAvgFlow;
            if (cur is null) return false;
            if (!string.Equals(cur, flow, StringComparison.OrdinalIgnoreCase)) return false;
            _resetAvgFlow = null;
            return true;
        }

        /// <summary>
        /// 流程线程发现“流程收尾（正常完成 / 停止 / 回原点 / 异常）”，把导出这件事交回 UI 线程
        /// （导出是 IO，不在流程里做）。2026-12-17 起这是导出的主触发点：
        /// “停止”按钮不下发 001F，PLC 的 RUN1 不变，只靠 run 位会永远不导出。
        /// </summary>
        /// <param name="withReport">false = 只落数据 Excel，不出检测报告（样品测试中途停止用）。</param>
        internal void RequestExport(string reason, bool withReport = true)
        {
            var app = System.Windows.Application.Current;
            if (app is null)
            {
                if (_runSettled) return;
                DrainToUi();
                _runSettled = true;
                _runOnlyData = !withReport;
                // 试验实例先收口（判状态/算时长/关数据文件），再导出 Excel：报告路径回填时实例已在终态。
                AppHost.Current.Runs.NotifyFlowFinished(reason);
                AppHost.Current.Saver.OnRunStopped(reason, withReport);
                return;
            }
            app.Dispatcher.BeginInvoke(new Action(() =>
            {
                // 本轮已经结算过就不再出：关火 / run 位这些余波不能在停止之后再补一份报告。
                if (_runSettled) return;
                // 先把队列里还没落进表的行取空，再导出，避免最后 0~2 行漏掉。
                DrainToUi();
                _runSettled = true;
                _runOnlyData = !withReport;
                // 与无窗口分支同一顺序：实例先收口，再让 Saver 出 Excel/报告。
                AppHost.Current.Runs.NotifyFlowFinished(reason);
                AppHost.Current.Saver.OnRunStopped(reason, withReport);
            }));
        }

        /// <summary>“开始试验”时复位本轮结算标记（必须在开始那一刻复位，
        /// 否则上一轮结算过的标记会把这一轮的导出全部挡掉）。</summary>
        internal void BeginSettlementRound()
        {
            _runSettled = false;
            _runOnlyData = false;
            AbnormalReason = null;
        }

        /// <summary>本轮试验的“不合口径”原因（温度段燃烧不足 120 秒这类）：有值时试验收口判异常。</summary>
        internal string? AbnormalReason { get; private set; }

        /// <summary>记一条不合口径的原因（只记第一条，后面同类不再重复）。</summary>
        internal void MarkAbnormal(string reason) => AbnormalReason ??= reason;

        private void ApplyState(JsonElement c)
        {
            _status.LabelRUN1 = GetBool(c, "run", false) ? 1 : 0;
            // C++ 不再产 CSV；界面显示的“当前曲线文件”就是 WPF 自己每秒落一行的那份。
            var stamp = DateTime.UtcNow;
            if ((stamp - _lastCsvPathAt).TotalSeconds >= 5)
            {
                _lastCsvPathAt = stamp;
                _status.CsvPath = AppHost.Current.Curves.Newest();
            }
            if (GetBool(c, "simulate", false))
            {
                _status.DeviceState = WpfAppUI.Localization.Lang.Translate("仿真模式（未连接硬件）");
            }
            _cond.Simulate = GetBool(c, "simulate", _cond.Simulate);
        }

    }
}


