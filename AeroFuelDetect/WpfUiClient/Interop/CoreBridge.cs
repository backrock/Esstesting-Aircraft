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
        private long _lastSampleTimestamp;
        private bool _wasRunning;
        // 帧累加 / 满 1 秒结算 / 2 分钟均值 / 段内热流累计都在 SampleAggregator；
        // 记录范围（试验段判据、关火锁）在 SegmentTracker。
        private readonly SampleAggregator _agg = new();
        private readonly SegmentTracker _seg = new();
        private DateTime _lastSampleAt;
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
        private readonly AverageViewModel _avg;
        private readonly EnvironmentViewModel _env;
        private readonly ConditionsViewModel _cond;
        private readonly FlowRowsViewModel _flows;
        private readonly StatusBarViewModel _status;
        private readonly ModeWatchViewModel _watch;
        private readonly TrendFeedViewModel _trend;

        public CoreBridge(CoreApi core, LiveValuesViewModel live, AverageViewModel avg,
                          EnvironmentViewModel env, ConditionsViewModel cond, FlowRowsViewModel flows,
                          StatusBarViewModel status, ModeWatchViewModel watch, TrendFeedViewModel trend)
        {
            _core = core;
            _live = live;
            _avg = avg;
            _env = env;
            _cond = cond;
            _flows = flows;
            _status = status;
            _watch = watch;
            _trend = trend;
        }

        /// <summary>快照发布事件，按 1 秒节流；订阅者只读这份快照，不再单独取数。</summary>
        public event Action<JsonElement>? SnapshotUpdated;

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
                _cond.TestMinutes = (int)GetDouble(b, "test_minutes", _cond.TestMinutes);
            }
            if (ini.TryGetProperty("position", out var p) && p.ValueKind == JsonValueKind.Object)
            {
                _env.HeatCapacity = GetDouble(p, "heat_capacity", _env.HeatCapacity);
                _env.SafeMove = GetDouble(p, "safe_move", _env.SafeMove);
                _env.D_Data1 = GetString(p, "temp_cal_h", _env.D_Data1);
                _env.D_Data2 = GetString(p, "temp_cal_d", _env.D_Data2);
                _env.D_Data3 = GetString(p, "heat_cal_h", _env.D_Data3);
                _env.D_Data4 = GetString(p, "heat_cal_d", _env.D_Data4);
                _env.D_Data5 = GetString(p, "sample_h", _env.D_Data5);
                _env.D_Data6 = GetString(p, "sample_d", _env.D_Data6);
                _env.D_Data7 = GetString(p, "safe_move", _env.D_Data7);
                // The eighth frame word is always 0000 (old Form1C Button8:
                // D_Data8 = HEX4W2(0)). The heat capacity 227 is stored in the ini
                // and shown on screen, it is never sent as a coordinate.
                _env.D_Data8 = "0";
            }
            if (ini.TryGetProperty("test", out var t) && t.ValueKind == JsonValueKind.Object)
            {
                _live.AirVelocity = GetDouble(t, "air_velocity", _live.AirVelocity);
                // “平均热通量 kW/m2”在旧 Form1D 里从未被赋值（TextBox21 恒为 designer 的 "0"），
                // 也没有可用公式，因此固定为 0，不再借用振动频率（旧代码此处误绑 vibration）。
                _live.HeatFlux = 0;
                // 试验边界条件九项（BC1..BC9）是现场手填，由 WPF 自己显示、自己保存到
                // Ui\config\IniSetting.ini；这里不再每帧用 C++ 的 ini 快照回写输入框，
                // 否则现场正在填的数会被 300ms 一次的快照冲掉。
            }
            // 边界条件只有这一条载入通道：21..29 → BC1..BC9（BC9 顺手同步表格用的 WaterRate）。
            Services.TestConditions.LoadInto(_cond);
            // 旧 Form1B 十项基本信息：启动时从 IniSetting.ini（SCANSHUC1..10）带入，
            // 页面保存时再写回；只在这里读一次，免得每帧刷新冲掉现场正在填的字。
            Services.BasicInfoStore.LoadInto(_env.BasicInfo);
            _live.RaiseAll(); _env.RaiseAll(); _cond.RaiseAll(); _status.RaiseAll();       // after every block, not between them
            var count = Services.IniSettingStore.Load().Count;
            _status.AppendLog($"IniSetting.ini 已由 WPF 读取：{count} 个键，样品 {_env.SampleId}，时长 {_cond.TestMinutes} 分钟");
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
                var running = _status.LabelRUN1 == 1;
                if (_wasRunning && !running) AppHost.Current.Saver.OnRunStopped("试验停止 / 回原点");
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

        private void StartCaptureReport()
        {
            // 进入试验段即“本段开始记录”：数据行由 FlushSecondRow 每秒追加，C++ 不再开任何 CSV。
            _flows.ReportArmed = true;
            _status.AppendLog("进入试验段，按秒记录试验数据；结束（回原点 / 关火）后自动导出。");
        }

        private void ApplySnapshot(JsonElement c)
        {
            var out2Before = _status.Out2;
            _live.T1 = GetDouble(c, "t1", _live.T1);
            _live.T2 = GetDouble(c, "t2", _live.T2);
            _live.Pressure = GetDouble(c, "pressure", _live.Pressure);
            _live.Flow = GetDouble(c, "flow", _live.Flow);
            _live.PlcOk = GetBool(c, "plc_ok", false);
            _status.ModbusOk = GetBool(c, "modbus_ok", false);
            // 仿真下 C++ 不再拼假报文，raw_frame 为空；这一格改为固定文案，避免停在上一帧的真实报文。
            var rawFrame = GetString(c, "raw_frame", "");
            _status.Label2T0 = string.IsNullOrWhiteSpace(rawFrame)
                ? WpfAppUI.Localization.Lang.Translate("仿真模式（未发帧）")
                : rawFrame;
            _status.Label2T1 = GetString(c, "reg_text", _status.Label2T1);
            _status.PlcEndCode = GetString(c, "plc_end_code", _status.PlcEndCode);
            _status.LabelRUN1 = GetBool(c, "run", false) ? 1 : 0;
            _status.DeviceState = GetBool(c, "plc_ok", false)
                ? WpfAppUI.Localization.Lang.Translate("在线 / PLC 通讯正常")
                : WpfAppUI.Localization.Lang.Translate("PLC 无应答");

            // 回读字（只读显示）：DM0024 的三个到位灯 + DM0026 的输出去回读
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
            // 定位页实时位置：AR 区三轴（只读），旋转按 ±4348↔±90° 换算，高度/距离 ÷10。
            _env.ArOk = GetBool(c, "ar_ok", false);
            _env.ArRot = (int)GetDouble(c, "ar_rot", _env.ArRot);
            _env.ArHeight = (int)GetDouble(c, "ar_height", _env.ArHeight);
            _env.ArDist = (int)GetDouble(c, "ar_dist", _env.ArDist);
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
                // 进水 / 出水温度：1.1 版 Form1D 顶部两格（TextBox10 / TextBox11）显示的是
                // LabelT8 / LabelT9（DM0007 / DM0008 ×0.1）的段内均值，不是 DM000C / DM000E 的真水温，
                // 所以这里只取原始通道，顶部由 FlushSecondRow 的累计器给值。
                // 液温：旧工程 Form1D 的 LabelDT16（D0010），同一口径 x0.01。
                _live.Liquid = GetDouble(ch, "t_liquid", _live.Liquid);
                _status.O2 = GetDouble(ch, "o2_pct", _status.O2);
                _status.CO = GetDouble(ch, "co_ppm", _status.CO);
            }

            // 热流速率：1.1 版是「本段满 120 秒后开始累计 T8/T9，取均值再乘热容」，
            // 这里不再按实时 ΔT 算，改由 FlushSecondRow 的累计器给值（见该方法注释）。

            // 记录范围＝三个试验位置上的燃烧保温段，不是整条流程：
            // MAIN 第 5 步温度段、第 8 步热流段、第 11 步样品段，以及第 14/17 步回到
            // 热流位/温度位后的燃烧保温段（同一位置的试验还没结束，仍要记）。
            // 预热、切位置、等 DM0024 到位、开始/停止这些步骤一概不记。
            // 校准子流程则是定位到位后的燃烧计时段（第 5 步）。
            var running = _status.LabelRUN1 == 1;
            if (running && !_wasRunning)
            {
                _seg.OnRunStarted();
                // 新一轮试验从 0 起：旧工程复位处把 SUMTH/SUMTHB 两组和计数一起清 0。
                ResetHeatAccumulators();
            }
            // 记录/报告口径跟着“正在跑（或刚跑完）的那条流程”走，与当前打开哪一页无关：
            // 每条流程在 Start 时登记了自己的 FlowTable（表 + 模板 + 导出标题）。
            // 没跑过任何流程时退回样品表，和以前默认值一致。
            var table = AppHost.Current.Engine.CurrentTable ?? _flows.SampleFlow;
            var flowId = table.FlowId;
            var flow = AppHost.Current.Engine.GetState(flowId);
            // 平均值什么时候出数，只听右侧那个倒计时（带 AvgGate 标注的步骤）：
            // StepElapsedMs 走到 StepWaitMs 就是倒计时归零，和 FlowProgressView 用的是同两个量。
            // 只置真不置假：段一结束流程就跳到下一步，若允许回退会把刚到的信号冲掉。
            if (flow.AvgGate && flow.StepWaitMs > 0 && flow.StepElapsedMs >= flow.StepWaitMs)
                _avg.AvgCountDownDone = true;
            // 哪几步要记数据行由步骤自己带段名（Segment 非空即试验段），这里不按流程名、不按步号分支。
            var capture = _seg.ShouldRecord(running, flow);

            if (capture && !_live.CaptureActive)
            {
                // 换段时先插一行文字分隔（温度段 / 热流段 / 样品段），表里一眼能分出三段。
                table.Append(new SampleRow
                {
                    IsNote = true,
                    Note = "—— " + Localization.Lang.Translate(flow.Segment!) + " ——",
                    State = "分段"
                });
                _status.AppendLog($"{flow.StepName}：开始按秒记录试验数据。");
                StartCaptureReport();
                // 换段＝新一组累计（旧工程热流校准段 SUMTH、样品段 SUMTHB），计数从 0 起。
                _agg.ResetHeat();            // 段内热流 + 2 分钟均值一起归零（段与段之间不混）
            }

            if (_live.CaptureActive && out2Before && !_status.Out2)
            {
                _seg.Close();
                capture = false;
                _status.AppendLog("检测到点火输出已关闭（关火），停止数据加载并按本段数据导出。");
                AppHost.Current.Saver.OnRunStopped("手动关火");
            }
            _live.CaptureActive = capture;

            _status.ElapsedMs = (long)GetDouble(c, "elapsed_ms", _status.ElapsedMs);

            if (!_live.CaptureActive)
            {
                // 收尾：段结束时不满 1 秒的那几帧也写一条（"倒计时停了再塞一条"），
                // 之后才清累加器，避免最后半秒的数据丢掉。
                if (_agg.HasSecond) FlushSecondRow(table);
                // 段末"再算一条就结束"：倒计时已归零，就用累加器里所有帧结算最后这一次并定版冻结。
                // 定版后（SetComputedAverages 里有 _avgFrozen 门）后面的段都改不动它，直到重新开始试验。
                if (_avg.AvgCountDownDone) PushAverages(true);
                _lastSampleTimestamp = 0;
                _agg.ResetSecond();
                ResetAvgAccumulators();
            }
            else if (_live.PlcOk && ts > _lastSampleTimestamp)
            {
                // C++ 侧 300 ms 采一次，每帧自带时间戳；这里只做累加。
                // 表格行不再由外部 1 秒定时器触发（定时器与帧节拍会错位，导致漏条），
                // 改成"这段样本跨满 1 秒就立刻求平均、插一行"。
                // 同一帧同时进秒累加器与 2 分钟累加器（一帧算一次，绝不做 T1+T2 这种跨通道相加）。
                _agg.AddFrame(new[]
                {
                    _live.T1, _live.T2, _live.T3, _live.T4, _live.T5, _live.T6, _live.T7
                }, ts);
                _lastSampleAt = DateTimeOffset.FromUnixTimeMilliseconds(ts).LocalDateTime;
                _lastSampleTimestamp = ts;
                if (_agg.SecondDue(ts))
                    FlushSecondRow(table);     // 满 1 秒：这一秒的 3~4 帧求平均后直接插进表格
            }
        }

        /// <summary>把当前这段时间内累到的 T1~T7 求平均，追加一行，并刷新第二行平均值。</summary>
        public void FlushSecondRow(FlowTable table)
        {
            if (!_agg.TakeSecond(out var avg, out _)) return;
            var t1 = avg[0]; var t2 = avg[1]; var t3 = avg[2]; var t4 = avg[3];
            var t5 = avg[4]; var t6 = avg[5]; var t7 = avg[6];
            _avg.SetSecondAverages(t1, t2, t3, t4, t5, t6, t7);

            // 顶部进水/出水：段内从第一秒起就累计 T8/T9，显示"到目前为止的段内均值"。
            // 1.1 版是"计数过 120 秒才开始累加"，可校准段正好 120 秒时永远进不去，
            // 顶部就一直是 0（表格列是瞬时值，所以会出现"表格有数、顶部为 0"）。
            // 分母用实际累计秒数，段结束即停；换段时由下方清零重新累计。
            // 段内进/出水累计（同时负责“本秒读到 0 就沿用上一次有效值”的口径）。
            var (meanIn, meanOut) = _agg.AccumulateHeat(_live.T8, _live.T9);
            _live.WaterIn = meanIn;
            _live.WaterOut = meanOut;
            _live.HeatRate = _env.HeatCapacity * (meanOut - meanIn);

            var when = _lastSampleAt == default ? DateTime.Now : _lastSampleAt;
            var row = new SampleRow
            {
                No = table.NextNo,
                Date = when.ToString("yyyy-MM-dd"),
                Time = when.ToString("HH:mm:ss.fff"),
                T1 = t1, T2 = t2, T3 = t3, T4 = t4, T5 = t5, T6 = t6, T7 = t7,
                WaterIn = _live.T8, WaterOut = _live.T9,
                TestSeconds = (int)(_status.ElapsedMs / 1000),
                WaterRate = _live.WaterRate, HeatRate = _live.HeatRate, HeatFlux = _live.HeatFlux,
                Pressure = double.IsFinite(_live.TrendP) ? _live.TrendP : double.NaN,
                FluidTemp = double.IsFinite(_live.TrendT) ? _live.TrendT : double.NaN,
                Flow = double.IsFinite(_live.TrendF) ? _live.TrendF : double.NaN,
                State = "运行"
            };
            table.Append(row);

            // 平均值出数时机：两个页面一致，只听右侧燃烧倒计时（第 5 步 2 分钟），
            // 归零了才出数，没归零保持 "--"。
            if (_avg.AvgCountDownDone)
                PushAverages(false);
        }

        /// <summary>清空 2 分钟平均值的段累加器（换段 / 重新开始试验时调用）。</summary>
        public void ResetAvgAccumulators() => _agg.ResetAverage();

        /// <summary>
        /// 把段累加器结算成 7 个通道的平均值推给界面：Σ ÷ 帧数，不碰表格。
        /// freeze=true 只在段末结算那一次用，界面据此把热电偶段的 2 分钟平均值定版。
        /// </summary>
        private void PushAverages(bool freeze)
        {
            if (!_agg.TryAverage(out var v, out var n)) return;
            _avg.SetComputedAverages(v[0], v[1], v[2], v[3], v[4], v[5], v[6], n, freeze);
        }

        /// <summary>
        /// 清空热流累计器并让顶部「进水口 / 出水口 / 平均热流速率」回 0，
        /// 对应旧工程复位处把 SUMTH1/2、SUMTHB1/2、TSTJS2/3、PJTH1/2 全清 0。
        /// </summary>
        private void ResetHeatAccumulators()
        {
            _agg.ResetHeat();
            _live.WaterIn = 0;
            _live.WaterOut = 0;
            _live.HeatRate = 0;
        }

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


