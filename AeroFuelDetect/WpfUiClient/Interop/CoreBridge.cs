using System;
using System.Globalization;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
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
                        Config: CoreApi.Config(), Ini: CoreApi.Ini());
            });

            if (!result.Started)
            {
                vm.AppendLog("核心启动失败：" + result.Error);
                return;
            }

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
                vm.WaterRate = GetDouble(t, "water_rate", vm.WaterRate);
                vm.BC1 = GetNumText(t, "air_velocity");
                vm.BC2 = GetNumText(t, "hose_diameter");
                vm.BC3 = GetNumText(t, "vibration");
                vm.BC4 = GetNumText(t, "vibration2");
                vm.BC5 = GetNumText(t, "vibration3");
                vm.BC6 = GetNumText(t, "pressure_mpa");
                vm.BC7 = GetNumText(t, "flow_lmin");
                vm.BC8 = GetNumText(t, "water_in_c");
                if (double.TryParse(vm.BC8, NumberStyles.Float, CultureInfo.InvariantCulture, out var savedWaterTemp) &&
                    (savedWaterTemp <= -300.0 || savedWaterTemp >= 1500.0))
                {
                    vm.BC8 = "";
                    vm.AppendLog("忽略 IniSetting.ini 中无效的水温值（可能是热电偶开路码）；请核对后重新填写。");
                }
            }
            var count = (int)GetDouble(ini, "count", 0);
            vm.OnIniChanged();       // after every block, not between them
            vm.AppendLog($"IniSetting.ini 已由 CommonLib 解析：{count} 个键，样品 {vm.SampleId}，时长 {vm.TestMinutes} 分钟");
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

                if (result.Snapshot is { } snap) ApplySnapshot(vm, snap);

                if (result.State is { } st) ApplyState(vm, st, false);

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

        private static void ApplySnapshot(MainViewModel vm, JsonElement c)
        {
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
            vm.StatusLimitText = "DM0024=" + GetHex4(c, "status_limit_raw", "----");
            vm.StatusOutText = "DM0026=" + GetHex4(c, "status_out_raw", "----");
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
            vm.SeqText = GetString(c, "seq", vm.SeqText);

            // Form1D: seven thermocouples + water in/out + gas analyser values.
            if (c.TryGetProperty("channels", out var ch) && ch.ValueKind == JsonValueKind.Object)
            {
                vm.T3 = GetDouble(ch, "t3", vm.T3);
                vm.T4 = GetDouble(ch, "t4", vm.T4);
                vm.T5 = GetDouble(ch, "t5", vm.T5);
                vm.T6 = GetDouble(ch, "t6", vm.T6);
                vm.T7 = GetDouble(ch, "t7", vm.T7);
                vm.T8 = GetDouble(ch, "t8", vm.T8);
                vm.WaterIn = GetDouble(ch, "t_water_in", vm.WaterIn);
                vm.WaterOut = GetDouble(ch, "t_water_out", vm.WaterOut);
                vm.FluidTemp = GetDouble(ch, "t_liquid", vm.FluidTemp);
                vm.O2 = GetDouble(ch, "o2_pct", vm.O2);
                vm.CO = GetDouble(ch, "co_ppm", vm.CO);
            }

            // 热流速率与旧 Form1D 的 HOTA1 同式：热容 ×（出水 − 进水）。两路都为 0 时
            // 说明 PLC 没给数，保留 0 而不是算出负值；异常 ΔT 也按 0 处理。
            var dT = vm.WaterOut - vm.WaterIn;
            vm.HeatRate = Math.Abs(dT) < 1e-9 ? 0 : Math.Round(vm.HeatCapacity * dT, 1);

            vm.ElapsedMs = (long)GetDouble(c, "elapsed_ms", vm.ElapsedMs);
            vm.RemainingMs = (long)GetDouble(c, "remaining_ms", vm.RemainingMs);

            if (vm.LabelRUN1 != 1)
            {
                _lastSampleTimestamp = 0;
            }
            else if (vm.PlcOk && ts > _lastSampleTimestamp)
            {
                var when = DateTimeOffset.FromUnixTimeMilliseconds(ts).LocalDateTime;
                var row = new SampleRow
                {
                    No = vm.Rows.Count + 1,
                    Date = when.ToString("yyyy-MM-dd"),
                    Time = when.ToString("HH:mm:ss.fff"),
                    T1 = vm.T1, T2 = vm.T2, T3 = vm.T3, T4 = vm.T4,
                    T5 = vm.T5, T6 = vm.T6, T7 = vm.T7,
                    WaterIn = vm.WaterIn, WaterOut = vm.WaterOut,
                    TestSeconds = (int)(vm.ElapsedMs / 1000),
                    WaterRate = vm.WaterRate, HeatRate = vm.HeatRate, HeatFlux = vm.HeatFlux,
                    Pressure = double.IsFinite(vm.TrendP) ? vm.TrendP : double.NaN,
                    FluidTemp = vm.PlcOk ? vm.FluidTemp : double.NaN,
                    Flow = double.IsFinite(vm.TrendF) ? vm.TrendF : double.NaN,
                    State = "运行"
                };
                vm.AddSampleRow(row);
                _lastSampleTimestamp = ts;
            }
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
            vm.CsvPath = GetString(c, "session_csv", GetString(c, "continuous_csv", vm.CsvPath));
            vm.PositionStart = GetString(c, "position_start", vm.PositionStart);
            vm.SeqText = GetString(c, "seq_text", vm.SeqText);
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
