// =============================================================================
// CoreBridge：WPF 与 CommonLib.dll 之间唯一的"取数桥"
//
// 职责：
//   1) 启动 DLL 引擎（CoreApi.Start），把初始 state/config/ini 灌进 MainViewModel；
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
using WpfAppUI.Services;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Interop
{
    /// <summary>
    /// Pulls live data out of CommonLib.dll into the shared view model.
    /// The UI is a pure consumer: it polls the DLL every three seconds, it does not
    /// subscribe to anything and it never computes a register or a frame.
    /// </summary>
    public static class CoreBridge
    {
        private static long _logCursor;
        private static bool _catalogLogged;
        private static bool _started;
        private static MainViewModel? _vm;
        private static bool _pulling;
        private static long _lastSampleTimestamp;
        private static bool _wasRunning;
        private static bool _captureClosed;   // 关火/回原点后锁住，直到下一次 START_TEST
        private static readonly double[] _sumT = new double[7];
        private static int _sumN;
        private static DateTime _lastSampleAt;
        private static JsonElement? _latestSnapshot;
        private static DateTime _lastSnapshotPublishedAt;
        private static DateTime _lastCsvPathAt;

        /// <summary>
        /// 全局唯一一份实时快照。所有页面、流程、状态灯都从这里取，
        /// 不允许再各自调用 CoreApi.Snapshot()。
        /// </summary>
        public static JsonElement? LatestSnapshot => _latestSnapshot;

        /// <summary>快照发布事件，按 1 秒节流；订阅者只读这份快照，不再单独取数。</summary>
        public static event Action<JsonElement>? SnapshotUpdated;

        public static bool Started => _started;

        public static async Task StartAsync(MainViewModel vm)
        {
            if (_started) return;

            var result = await CoreApi.RunAsync(() =>
            {
                if (!CoreApi.Start("", out var error))
                    return (Started: false, Error: error, State: (JsonElement?)null,
                            Config: (JsonElement?)null, Ini: (JsonElement?)null);
                return (Started: true, Error: "", State: CoreApi.State(),
                        Config: CoreApi.Config(), Ini: (JsonElement?)Services.IniSettingStore.LoadView());
            });

            if (!result.Started)
            {
                vm.AppendLog("核心启动失败：" + result.Error);
                return;
            }

            // 参数文件归 WPF：C++ 不再持有 IniSetting.ini 的镜像，也不再需要推送。
            _started = true;
            _vm = vm;
            vm.AppendLog("CommonLib 已加载：进程内直接调用（无服务进程 / 无命名管道 / 无订阅发布）");
            if (result.State is { } st) ApplyState(vm, st, true);
            if (result.Config is { } cfg) ApplyState(vm, cfg, false);
            if (result.Ini is { } ini) ApplyIni(vm, ini);
        }

        /// <summary>
        /// IniSetting.ini values straight from the DLL: the old Form1B/1C/1D fields
        /// are filled with what the operator left in the file, not with blanks.
        /// </summary>
        private static void ApplyIni(MainViewModel vm, JsonElement ini)
        {
            if (ini.TryGetProperty("basic", out var b) && b.ValueKind == JsonValueKind.Object)
            {
                vm.SampleId = GetString(b, "sample_id", vm.SampleId);
                vm.HoseModel = GetString(b, "hose_model", vm.HoseModel);
                vm.EnvTemp = GetDouble(b, "temp_c", vm.EnvTemp);
                vm.EnvHumidity = GetDouble(b, "humidity_pct", vm.EnvHumidity);
                vm.TestDate = GetString(b, "date", vm.TestDate);
                vm.TestMinutes = (int)GetDouble(b, "test_minutes", vm.TestMinutes);
            }
            if (ini.TryGetProperty("position", out var p) && p.ValueKind == JsonValueKind.Object)
            {
                vm.HeatCapacity = GetDouble(p, "heat_capacity", vm.HeatCapacity);
                vm.SafeMove = GetDouble(p, "safe_move", vm.SafeMove);
                vm.D_Data1 = GetString(p, "temp_cal_h", vm.D_Data1);
                vm.D_Data2 = GetString(p, "temp_cal_d", vm.D_Data2);
                vm.D_Data3 = GetString(p, "heat_cal_h", vm.D_Data3);
                vm.D_Data4 = GetString(p, "heat_cal_d", vm.D_Data4);
                vm.D_Data5 = GetString(p, "sample_h", vm.D_Data5);
                vm.D_Data6 = GetString(p, "sample_d", vm.D_Data6);
                vm.D_Data7 = GetString(p, "safe_move", vm.D_Data7);
                // The eighth frame word is always 0000 (old Form1C Button8:
                // D_Data8 = HEX4W2(0)). The heat capacity 227 is stored in the ini
                // and shown on screen, it is never sent as a coordinate.
                vm.D_Data8 = "0";
            }
            if (ini.TryGetProperty("test", out var t) && t.ValueKind == JsonValueKind.Object)
            {
                vm.AirVelocity = GetDouble(t, "air_velocity", vm.AirVelocity);
                // “平均热通量 kW/m2”在旧 Form1D 里从未被赋值（TextBox21 恒为 designer 的 "0"），
                // 也没有可用公式，因此固定为 0，不再借用振动频率（旧代码此处误绑 vibration）。
                vm.HeatFlux = 0;
                // 试验边界条件九项（BC1..BC9）是现场手填，由 WPF 自己显示、自己保存到
                // Ui\config\IniSetting.ini；这里不再每帧用 C++ 的 ini 快照回写输入框，
                // 否则现场正在填的数会被 300ms 一次的快照冲掉。
            }
            // 边界条件只有这一条载入通道：21..29 → BC1..BC9（BC9 顺手同步表格用的 WaterRate）。
            Services.TestConditions.LoadInto(vm);
            // 旧 Form1B 十项基本信息：启动时从 IniSetting.ini（SCANSHUC1..10）带入，
            // 页面保存时再写回；只在这里读一次，免得每帧刷新冲掉现场正在填的字。
            Services.BasicInfoStore.LoadInto(vm.BasicInfo);
            vm.OnIniChanged();       // after every block, not between them
            var count = Services.IniSettingStore.Load().Count;
            vm.AppendLog($"IniSetting.ini 已由 WPF 读取：{count} 个键，样品 {vm.SampleId}，时长 {vm.TestMinutes} 分钟");
        }

        public static void Stop()
        {
            if (!_started) return;
            CoreApi.Stop();
            _started = false;
        }

        /// <summary>One UI tick: native reads run off-thread; only view-model updates run on the UI thread.</summary>
        public static async Task PullAsync(MainViewModel vm)
        {
            if (!_started || _pulling) return;
            _pulling = true;
            try
            {
                var since = _logCursor;
                var result = await CoreApi.RunAsync(() =>
                {
                    var snapshot = CoreApi.Snapshot();
                    var state = CoreApi.State();
                    var (lines, cursor) = CoreApi.Logs(since);
                    return (Snapshot: snapshot, State: state, Lines: lines, Cursor: cursor);
                });

                if (result.Snapshot is { } snap)
                {
                    ApplySnapshot(vm, snap);
                    _latestSnapshot = snap.Clone();
                    var now = DateTime.UtcNow;
                    if (_lastSnapshotPublishedAt == default ||
                        (now - _lastSnapshotPublishedAt).TotalMilliseconds >= 1000)
                    {
                        _lastSnapshotPublishedAt = now;
                        SnapshotUpdated?.Invoke(_latestSnapshot.Value);
                    }
                }

                if (result.State is { } st) ApplyState(vm, st, false);

                // run 1→0：不管是手动停止、流程走完 TEST_END，还是异常停止，都按
                // “开始到停止这一段”生成 Excel；数据行一直在 WPF 这边攒着，C++ 不落文件。
                var running = vm.LabelRUN1 == 1;
                if (_wasRunning && !running) Services.ReportAutoSaver.OnRunStopped(vm, "试验停止 / 回原点");
                _wasRunning = running;

                if (result.Cursor != _logCursor)
                {
                    foreach (var line in result.Lines) vm.AppendLog(line);
                    _logCursor = result.Cursor;
                }
            }
            finally
            {
                _pulling = false;
            }
        }

        private static void StartCaptureReport(MainViewModel vm)
        {
            // 进入试验段即“本段开始记录”：数据行由 FlushSecondRow 每秒追加，C++ 不再开任何 CSV。
            vm.ReportArmed = true;
            vm.AppendLog("进入试验段，按秒记录试验数据；结束（回原点 / 关火）后自动导出。");
        }

        private static void ApplySnapshot(MainViewModel vm, JsonElement c)
        {
            var out2Before = vm.Out2;
            vm.T1 = GetDouble(c, "t1", vm.T1);
            vm.T2 = GetDouble(c, "t2", vm.T2);
            vm.Pressure = GetDouble(c, "pressure", vm.Pressure);
            vm.Flow = GetDouble(c, "flow", vm.Flow);
            vm.PlcOk = GetBool(c, "plc_ok", false);
            vm.ModbusOk = GetBool(c, "modbus_ok", false);
            vm.Label2T0 = GetString(c, "raw_frame", vm.Label2T0);
            vm.Label2T1 = GetString(c, "reg_text", vm.Label2T1);
            vm.PlcEndCode = GetString(c, "plc_end_code", vm.PlcEndCode);
            vm.LabelRUN1 = GetBool(c, "run", false) ? 1 : 0;
            vm.DeviceState = GetBool(c, "plc_ok", false)
                ? WpfAppUI.Localization.Lang.Translate("在线 / PLC 通讯正常")
                : WpfAppUI.Localization.Lang.Translate("PLC 无应答");

            // 回读字（只读显示）：DM0024 的三个到位灯 + DM0026 的输出去回读
            vm.AckTemp = GetBool(c, "ack_temp", vm.AckTemp);
            vm.AckHeat = GetBool(c, "ack_heat", vm.AckHeat);
            vm.AckSample = GetBool(c, "ack_sample", vm.AckSample);
            vm.Out1 = GetBool(c, "out1", vm.Out1);
            vm.Out2 = GetBool(c, "out2", vm.Out2);
            vm.Out3 = GetBool(c, "out3", vm.Out3);
            // 状态字按旧工程口径显示：旧工程 LabelDT24/26 是“十进制字符串”，
            // 到位/输出灯全靠 Mid(十进制串, N, 1) 取位。所以主显示用十进制四位，
            // 后面括号补十六进制便于和报文对照。
            vm.StatusLimitText = StatusWordText("DM0024", c, "status_limit_raw");
            vm.StatusOutText = StatusWordText("DM0026", c, "status_out_raw");
            vm.TickModeWatch();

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
                vm.TrendSource = DescribeSource(mbv);
            }
            else
            {
                vm.TrendSource = "无采集链路（快照里没有 modbus 段）";
            }
            vm.TrendP = curveP;
            vm.TrendT = curveT;
            vm.TrendF = curveF;
            vm.AddTrendPoint(ts, curveP, curveT, curveF, modules);
            // 曲线历史由 WPF 自己留档（每秒一行），Excel / 报告都不用它，与串口数据完全分开。
            Services.TrendCsvStore.Append(ts, curveP, curveT, curveF);

            // Form1D: seven thermocouples + water in/out + gas analyser values.
            if (c.TryGetProperty("channels", out var ch) && ch.ValueKind == JsonValueKind.Object)
            {
                vm.T3 = GetDouble(ch, "t3", vm.T3);
                vm.T4 = GetDouble(ch, "t4", vm.T4);
                vm.T5 = GetDouble(ch, "t5", vm.T5);
                vm.T6 = GetDouble(ch, "t6", vm.T6);
                vm.T7 = GetDouble(ch, "t7", vm.T7);
                vm.T8 = GetDouble(ch, "t8", vm.T8);
                // 进水 / 出水温度：照旧工程 Form1D 的 LabelDT12 / LabelDT14（D000C / D000E），
                // 现场实测 2221 / 2212 -> 22.21 / 22.12 ℃。
                vm.WaterIn = GetDouble(ch, "t_water_in", vm.WaterIn);
                vm.WaterOut = GetDouble(ch, "t_water_out", vm.WaterOut);
                // 液温：旧工程 Form1D 的 LabelDT16（D0010），同一口径 x0.01。
                vm.Liquid = GetDouble(ch, "t_liquid", vm.Liquid);
                vm.O2 = GetDouble(ch, "o2_pct", vm.O2);
                vm.CO = GetDouble(ch, "co_ppm", vm.CO);
            }

            // 热流速率与旧 Form1D 的 HOTA1 同式：热容 ×（出水 − 进水）。两路都为 0 时
            // 说明 PLC 没给数，保留 0 而不是算出负值；异常 ΔT 也按 0 处理。
            var dT = vm.WaterOut - vm.WaterIn;
            vm.HeatRate = Math.Abs(dT) < 1e-9 ? 0 : Math.Round(vm.HeatCapacity * dT, 1);

            // 记录范围＝三个试验位置上的燃烧保温段，不是整条流程：
            // MAIN 第 5 步温度段、第 8 步热流段、第 11 步样品段，以及第 14/17 步回到
            // 热流位/温度位后的燃烧保温段（同一位置的试验还没结束，仍要记）。
            // 预热、切位置、等 DM0024 到位、开始/停止这些步骤一概不记。
            // 校准子流程则是定位到位后的燃烧计时段（第 5 步）。
            var running = vm.LabelRUN1 == 1;
            if (running && !_wasRunning) _captureClosed = false;
            var mode = vm.ActiveReportMode;
            var flowId = mode == "thermo" ? "TEMP_CAL" : mode == "heat" ? "HEATFLUX_CAL" : "MAIN";
            var flow = TestFlowEngine.Instance.GetState(flowId);
            var inTestSegment = mode == "sample"
                ? flow.Step == 5 || flow.Step == 8 || flow.Step == 11 || flow.Step == 14 || flow.Step == 17
                : flow.Step >= 5;
            var capture = running && !_captureClosed &&
                          flow.Phase == TestFlowPhase.Running && inTestSegment;

            if (capture && !vm.CaptureActive)
            {
                // 换段时先插一行文字分隔（温度段 / 热流段 / 样品段），表里一眼能分出三段。
                vm.AddSampleRow(new SampleRow
                {
                    IsNote = true,
                    Note = "—— " + SegmentLabel(flow.StepName) + " ——",
                    State = "分段"
                });
                vm.AppendLog($"{flow.StepName}：开始按秒记录试验数据。");
                StartCaptureReport(vm);
            }

            if (vm.CaptureActive && out2Before && !vm.Out2)
            {
                _captureClosed = true;
                capture = false;
                vm.AppendLog("检测到点火输出已关闭（关火），停止数据加载并按本段数据导出。");
                ReportAutoSaver.OnRunStopped(vm, "手动关火");
            }
            vm.CaptureActive = capture;

            vm.ElapsedMs = (long)GetDouble(c, "elapsed_ms", vm.ElapsedMs);

            if (!vm.CaptureActive)
            {
                _lastSampleTimestamp = 0;
                _sumN = 0;
                Array.Clear(_sumT, 0, _sumT.Length);
            }
            else if (vm.PlcOk && ts > _lastSampleTimestamp)
            {
                // C++ 侧 300 ms 采一次；这里只累加，满 1 秒由 FlushSecondRow 求平均后追加一行。
                _sumT[0] += vm.T1; _sumT[1] += vm.T2; _sumT[2] += vm.T3; _sumT[3] += vm.T4;
                _sumT[4] += vm.T5; _sumT[5] += vm.T6; _sumT[6] += vm.T7;
                _sumN++;
                _lastSampleAt = DateTimeOffset.FromUnixTimeMilliseconds(ts).LocalDateTime;
                _lastSampleTimestamp = ts;
            }
        }

        /// <summary>每秒调用一次：把这一秒内累到的 T1~T7 求平均，追加一行，并刷新第二行平均值。</summary>
        public static void FlushSecondRow(MainViewModel vm)
        {
            if (!vm.CaptureActive || _sumN <= 0) return;
            var n = _sumN;
            var t1 = _sumT[0] / n; var t2 = _sumT[1] / n; var t3 = _sumT[2] / n; var t4 = _sumT[3] / n;
            var t5 = _sumT[4] / n; var t6 = _sumT[5] / n; var t7 = _sumT[6] / n;
            vm.SetSecondAverages(t1, t2, t3, t4, t5, t6, t7);

            var when = _lastSampleAt == default ? DateTime.Now : _lastSampleAt;
            var row = new SampleRow
            {
                No = vm.ActiveRows.Count + 1,
                Date = when.ToString("yyyy-MM-dd"),
                Time = when.ToString("HH:mm:ss.fff"),
                T1 = t1, T2 = t2, T3 = t3, T4 = t4, T5 = t5, T6 = t6, T7 = t7,
                WaterIn = vm.WaterIn, WaterOut = vm.WaterOut,
                TestSeconds = (int)(vm.ElapsedMs / 1000),
                WaterRate = vm.WaterRate, HeatRate = vm.HeatRate, HeatFlux = vm.HeatFlux,
                Pressure = double.IsFinite(vm.TrendP) ? vm.TrendP : double.NaN,
                FluidTemp = double.IsFinite(vm.TrendT) ? vm.TrendT : double.NaN,
                Flow = double.IsFinite(vm.TrendF) ? vm.TrendF : double.NaN,
                State = "运行"
            };
            vm.AddSampleRow(row);

            _sumN = 0;
            Array.Clear(_sumT, 0, _sumT.Length);
        }

        /// <summary>把步骤名归成三个试验位置之一，供表内分隔行显示。</summary>
        private static string SegmentLabel(string stepName)
        {
            var T = WpfAppUI.Localization.Lang.Translate;
            if (stepName.Contains("样品", StringComparison.Ordinal)) return T("样品段");
            if (stepName.Contains("热流", StringComparison.Ordinal)) return T("热流段");
            if (stepName.Contains("温度", StringComparison.Ordinal)) return T("温度段");
            return stepName;
        }

        /// <summary>
        /// 曲线数据到底是哪一路来的，逐台写清在线状态与换算链。
        /// 主源（从站汇总口）在线时备用模块是被代码主动标成 standby 的，不是设备故障，
        /// 必须照实写“待命（主源在线，未轮询）”；直连模式下把 raw 与换算后的工程值
        /// 一起给出，现场能一眼核对两点标定算得对不对。
        /// </summary>
        private static string DescribeSource(JsonElement mb)
        {
            if (!mb.TryGetProperty("devices", out var devs) || devs.ValueKind != JsonValueKind.Array)
                return WpfAppUI.Localization.Lang.Translate("未知（快照里没有 devices）");

            var T = WpfAppUI.Localization.Lang.Translate;
            var lines = new System.Collections.Generic.List<string>();
            foreach (var d in devs.EnumerateArray())
            {
                string role = GetString(d, "role", "");
                string kind = role == "aggregator" ? T("汇总口(APP)") : T("直连模块");
                string addr = string.Format(CultureInfo.InvariantCulture, "{0}:{1} unit{2} FC{3} {4}×{5}",
                    GetString(d, "ip", "?"), (int)GetDouble(d, "port", 502),
                    (int)GetDouble(d, "unit", 1), (int)GetDouble(d, "function", 4),
                    (int)GetDouble(d, "start", 0), (int)GetDouble(d, "count", 0));
                bool enabled = GetBool(d, "enabled", true);
                bool online = GetBool(d, "online", false);
                string err = GetString(d, "error", "");

                if (!enabled)
                {
                    lines.Add(kind + " " + addr + " " + T("未启用（当前不是这一路）"));
                    continue;
                }
                if (!online)
                {
                    lines.Add(err.IndexOf("standby", StringComparison.OrdinalIgnoreCase) >= 0
                        ? kind + " " + addr + " " + T("待命（主源在线，未轮询）")
                        : kind + " " + addr + " " + T("离线/无应答"));
                    continue;
                }
                lines.Add(kind + " " + addr + " " + T("在线") + DescribeEng(d, role));
            }
            return lines.Count > 0 ? string.Join("\n", lines) : T("下位机未连接（无设备在线）");
        }

        /// <summary>在线设备：raw 原值 → 工程值，直连模式核对标定用；汇总口直接给 APP 算好的值。</summary>
        private static string DescribeEng(JsonElement d, string role)
        {
            if (!d.TryGetProperty("raw", out var raw) || raw.ValueKind != JsonValueKind.Array) return "";
            var rawParts = new System.Collections.Generic.List<string>();
            foreach (var w in raw.EnumerateArray())
                rawParts.Add(((int)w.GetDouble()).ToString(CultureInfo.InvariantCulture));

            if (!d.TryGetProperty("eng", out var eng) || eng.ValueKind != JsonValueKind.Object) return "";
            var engParts = new System.Collections.Generic.List<string>();
            foreach (var p in eng.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.Number) continue;
                string unit = p.Name == "pressure" ? " bar" : p.Name == "flow" ? " L/min" : p.Name == "pt1" ? " ℃" : "";
                engParts.Add(p.Name + " " + p.Value.GetDouble().ToString("F3", CultureInfo.InvariantCulture) + unit);
            }
            string tail = role == "aggregator" ? "（APP 已算工程量）" : "（本机标定换算）";
            string rawText = rawParts.Count > 6
                ? string.Join(",", rawParts.GetRange(0, 6)) + ",…"
                : string.Join(",", rawParts);
            return " · raw " + rawText + " → " + string.Join(" / ", engParts) + tail;
        }

        private static void ApplyState(MainViewModel vm, JsonElement c, bool full)
        {
            vm.LabelRUN1 = GetBool(c, "run", false) ? 1 : 0;
            // C++ 不再产 CSV；界面显示的“当前曲线文件”就是 WPF 自己每秒落一行的那份。
            var stamp = DateTime.UtcNow;
            if ((stamp - _lastCsvPathAt).TotalSeconds >= 5)
            {
                _lastCsvPathAt = stamp;
                vm.CsvPath = Services.TrendCsvStore.Newest();
            }
            vm.PositionStart = GetString(c, "position_start", vm.PositionStart);
            if (GetBool(c, "simulate", false))
            {
                vm.DeviceState = WpfAppUI.Localization.Lang.Translate("仿真模式（未连接硬件）");
            }
            vm.Simulate = GetBool(c, "simulate", vm.Simulate);

            if (!full || _catalogLogged) return;
            if (!c.TryGetProperty("actions", out var arr) || arr.ValueKind != JsonValueKind.Array) return;

            var names = new System.Collections.Generic.List<string>();
            foreach (var e in arr.EnumerateArray())
            {
                if (e.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                    names.Add(n.GetString() ?? "");
            }
            vm.AppendLog($"动作表（由 C++ 侧定义）：{names.Count} 项 → {string.Join(", ", names)}");
            _catalogLogged = true;
        }

        /// <summary>
        /// 动作成功后告诉界面"该开始等哪个回读灯"。下发失败不建立监视——
        /// 否则"根本没发出去"会被显示成"一直未到位"，误导现场。
        /// 这里只改界面状态，不重发、不补发、不触发任何动作。
        /// </summary>
        public static void NoteAction(string act, bool ok)
        {
            if (_vm is null || !ok) return;
            var vm = _vm;
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.HasShutdownStarted) return;
            if (dispatcher.CheckAccess()) vm.ArmModeWatch(act);
            else dispatcher.BeginInvoke(new Action(() => vm.ArmModeWatch(act)));
        }

        // ---------------- tolerant JSON helpers ----------------
        private static double GetDouble(JsonElement e, string name, double def)
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var p)) return def;
            if (p.ValueKind == JsonValueKind.Number) return p.GetDouble();
            if (p.ValueKind == JsonValueKind.String) return double.TryParse(p.GetString(), out var v) ? v : def;
            return def;
        }

        /// <summary>
        /// 取以太网模块某个通道的工程值：字段不存在（模块掉线时 C++ 侧会把该通道
        /// 从 values 里删掉）或落在 invalid 列表里，一律返回 NaN，由界面画成断点/--。
        /// </summary>
        private static double ModuleValue(JsonElement values, System.Collections.Generic.HashSet<string> invalid,
                                          string name)
        {
            if (invalid.Contains(name)) return double.NaN;
            if (!values.TryGetProperty(name, out var p)) return double.NaN;
            if (p.ValueKind == JsonValueKind.Number)
            {
                var v = p.GetDouble();
                return double.IsFinite(v) ? v : double.NaN;
            }
            if (p.ValueKind == JsonValueKind.String && double.TryParse(p.GetString(), out var s)) return s;
            return double.NaN;
        }

        /// <summary>原始状态字按 4 位十六进制显示；缺字段时显示 "----"，不假装成 0000。</summary>
        private static string GetHex4(JsonElement e, string name, string def)
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var p)) return def;
            if (p.ValueKind != JsonValueKind.Number) return def;
            var v = (int)p.GetDouble();
            return (v & 0xFFFF).ToString("X4", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// 状态字标签："DM0024=2010（0x07DA）"。旧工程把状态字当十进制串取位，
        /// 所以主值用十进制四位；括号里的十六进制只用于和报文逐字对照。
        /// </summary>
        private static string StatusWordText(string tag, JsonElement e, string name)
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var p)) return tag + "=----";
            if (p.ValueKind != JsonValueKind.Number) return tag + "=----";
            var v = (int)p.GetDouble() & 0xFFFF;
            return tag + "=" + v.ToString("D4", CultureInfo.InvariantCulture) + "（0x" + v.ToString("X4", CultureInfo.InvariantCulture) + "）";
        }

        private static bool GetBool(JsonElement e, string name, bool def)
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var p)) return def;
            return p.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number => p.GetDouble() != 0,
                JsonValueKind.String => p.GetString() == "true" || p.GetString() == "1",
                _ => def
            };
        }

        /// <summary>
        /// Number → invariant text (no trailing .0) for editable input boxes, so the
        /// ini value 2 does not come back as "2.0" when the operator saves it again.
        /// </summary>
        private static string GetNumText(JsonElement e, string name, string def = "")
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var p)) return def;
            if (p.ValueKind != JsonValueKind.Number) return GetString(e, name, def);
            var d = p.GetDouble();
            return Math.Abs(d - Math.Round(d)) < 1e-9
                ? ((long)Math.Round(d)).ToString(CultureInfo.InvariantCulture)
                : p.ToString();
        }

        private static string GetString(JsonElement e, string name, string def)
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var p)) return def;
            return p.ValueKind switch
            {
                JsonValueKind.String => p.GetString() ?? def,
                JsonValueKind.Number => p.ToString(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => def
            };
        }
    }
}
