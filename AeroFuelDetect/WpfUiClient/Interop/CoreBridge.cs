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
            // 到位即“本段开始记录”：数据行由 FlushSecondRow 每秒追加，C++ 不再开任何 CSV。
            vm.ReportArmed = true;
            vm.AppendLog("到位，开始按秒记录数据；结束（回原点 / 关火）后自动导出。");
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
            vm.DeviceState = GetBool(c, "plc_ok", false) ? "在线 / PLC 通讯正常" : "PLC 无应答";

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
                vm.O2 = GetDouble(ch, "o2_pct", vm.O2);
                vm.CO = GetDouble(ch, "co_ppm", vm.CO);
            }

            // 热流速率与旧 Form1D 的 HOTA1 同式：热容 ×（出水 − 进水）。两路都为 0 时
            // 说明 PLC 没给数，保留 0 而不是算出负值；异常 ΔT 也按 0 处理。
            var dT = vm.WaterOut - vm.WaterIn;
            vm.HeatRate = Math.Abs(dT) < 1e-9 ? 0 : Math.Round(vm.HeatCapacity * dT, 1);

            // 到位前不显示、不记表；到位后才打开数据窗口。回原点（流程退出 Running）
            // 或手动关火（点火输出 1→0）立刻关闭，并触发这一段的 Excel 报告。
            var running = vm.LabelRUN1 == 1;
            if (running && !_wasRunning) _captureClosed = false;
            var mode = vm.ActiveReportMode;
            var flowId = mode == "thermo" ? "TEMP_CAL" : mode == "heat" ? "HEATFLUX_CAL" : "MAIN";
            var flow = TestFlowEngine.Instance.GetState(flowId);
            var gatePassed = mode == "sample" ? flow.Step >= 11 : flow.Step >= 5;
            var capture = running && !_captureClosed &&
                          flow.Phase == TestFlowPhase.Running && gatePassed;

            if (capture && !vm.CaptureActive)
            {
                vm.AppendLog($"到位：{flow.StepName}，开始显示并记录数据。");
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

        /// <summary>
        /// 曲线数据到底是哪一路来的。C++ 侧是"从站汇总口优先、直连模块兜底"，
        /// 界面必须把这个事实写出来，否则现场没法判断眼前的数是 APP 转发的还是
        /// 我们自己去读模块的。只描述在线设备，离线的一律不写进"当前数据源"。
        /// </summary>
        private static string DescribeSource(JsonElement mb)
        {
            if (!mb.TryGetProperty("devices", out var devs) || devs.ValueKind != JsonValueKind.Array)
                return "未知（快照里没有 devices）";

            var primary = new System.Collections.Generic.List<string>();
            var backup = new System.Collections.Generic.List<string>();
            foreach (var d in devs.EnumerateArray())
            {
                bool online = d.TryGetProperty("online", out var o) && o.ValueKind == JsonValueKind.True;
                if (!online) continue;
                string role = GetString(d, "role", "");
                string one = string.Format(CultureInfo.InvariantCulture, "{0}:{1} unit{2} FC{3} {4}×{5}",
                    GetString(d, "ip", "?"), (int)GetDouble(d, "port", 502),
                    (int)GetDouble(d, "unit", 1), (int)GetDouble(d, "function", 4),
                    (int)GetDouble(d, "start", 0), (int)GetDouble(d, "count", 0));
                (role == "aggregator" ? primary : backup).Add(one);
            }
            if (primary.Count > 0) return "主源 · 从站汇总 " + string.Join(" ; ", primary);
            if (backup.Count > 0) return "备用 · 直连模块 " + string.Join(" ; ", backup);
            return "下位机未连接（无设备在线）";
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
            if (GetBool(c, "simulate", false)) vm.DeviceState = "仿真模式（未连接硬件）";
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
