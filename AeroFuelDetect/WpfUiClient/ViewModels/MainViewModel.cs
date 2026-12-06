using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;

namespace WpfAppUI.ViewModels
{
    /// <summary>One row of the 17 column table on the old Form1D.</summary>
    public sealed class SampleRow
    {
        public int No { get; set; }
        public string Date { get; set; } = "";
        public string Time { get; set; } = "";
        public int TestSeconds { get; set; }            // 测试时间 S
        public double T1 { get; set; }
        public double T2 { get; set; }
        public double T3 { get; set; }
        public double T4 { get; set; }
        public double T5 { get; set; }
        public double T6 { get; set; }
        public double T7 { get; set; }
        public double WaterIn { get; set; }
        public double WaterOut { get; set; }
        // 表列“水流量 L/min”：现场没有水流量计，取 IniSetting.ini 的 SCANSHUC29
        // 水流速率设定值（旧 Form1D 第 11 列同样是 TextBox9 设定值），不是实测。
        public double WaterRate { get; set; }          // 水流量 L/min（设定值）
        public double HeatRate { get; set; }           // 热流速率 W = 热容 × (出水 − 进水)
        public double HeatFlux { get; set; }           // 热通量 kW/m2
        public double Pressure { get; set; }           // 流体压力 bar
        public double PressureKpa => Pressure * 100.0; // 表格按 kPa 显示（旧 Form1D 列名）
        public double FluidTemp { get; set; }          // 流体温度 ℃
        public double Flow { get; set; }               // 流体流量 L/min
        public string PressureKpaDisplay => double.IsFinite(PressureKpa)
            ? PressureKpa.ToString("F0", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string FluidTempDisplay => double.IsFinite(FluidTemp)
            ? FluidTemp.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string FlowDisplay => double.IsFinite(Flow)
            ? Flow.ToString("F0", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string State { get; set; } = "";
    }

    /// <summary>One acquisition sample, kept for the trend chart.</summary>
    public sealed class TrendPoint
    {
        public long Ts { get; init; }
        public double Pressure { get; init; }
        public double Temperature { get; init; }
        public double Flow { get; init; }

        // 网口模块的全部通道（pressure / pressure2..8 / flow.. / pt1..8）。
        // 一条支路一个压力、一个流量，曲线页要能把 2#、3# 支路和 1# 画在同一张图上；
        // 历史/模拟曲线没有多通道，Modules 为空，退回上面的单值字段。
        public IReadOnlyDictionary<string, double> Modules { get; init; }
            = EmptyModules;

        private static readonly IReadOnlyDictionary<string, double> EmptyModules
            = new Dictionary<string, double>();
    }

    /// <summary>
    /// Single shared view model. All pages inherit this instance through the
    /// Window DataContext, so every page sees the same live values.
    /// </summary>
    public class MainViewModel : INotifyPropertyChanged
    {
        // ---------------- status page (original AForm4) ----------------
        private string _label2T0 = "";
        public string Label2T0 { get => _label2T0; set => Set(ref _label2T0, value); }

        private string _label2T1 = "";
        public string Label2T1 { get => _label2T1; set => Set(ref _label2T1, value); }

        private double _t1;
        public double T1 { get => _t1; set { if (Set(ref _t1, value)) OnPropertyChanged(nameof(T1Display)); } }

        private double _t2;
        public double T2 { get => _t2; set { if (Set(ref _t2, value)) OnPropertyChanged(nameof(T2Display)); } }

        private double _pressure;
        public double Pressure { get => _pressure; set => Set(ref _pressure, value); }

        private double _flow;
        public double Flow { get => _flow; set => Set(ref _flow, value); }

        private string _plcEndCode = "";
        public string PlcEndCode { get => _plcEndCode; set => Set(ref _plcEndCode, value); }

        private string _deviceState = "未连接";
        public string DeviceState { get => _deviceState; set => Set(ref _deviceState, value); }

        private string _csvPath = "";
        public string CsvPath { get => _csvPath; set => Set(ref _csvPath, value); }

        private string _logText = "";
        public string LogText { get => _logText; set => Set(ref _logText, value); }

        // ---------------- operation page (original Form1D) ----------------
        private int _labelRUN1;
        public int LabelRUN1 { get => _labelRUN1; set => Set(ref _labelRUN1, value); }

        // ---------------- location page (original Form1C) ----------------
        // Only operator-entered data lives here. The start address, the register layout
        // and the frame itself belong to CppService (business/action_map.cpp).
        private string _positionStart = "";
        public string PositionStart { get => _positionStart; set => Set(ref _positionStart, value); }

        private string _seqText = "";
        public string SeqText { get => _seqText; set => Set(ref _seqText, value); }

        // Form1C positioning coordinates. DECIMAL, exactly what the operator typed in
        // the old textboxes (50 units = 1 mm). The C++ engine turns them into 4 hex
        // digits for the FINS frame, the same way the old HEX4W2() did.
        private string _d1 = "";
        public string D_Data1 { get => _d1; set => Set(ref _d1, value); }
        private string _d2 = "";
        public string D_Data2 { get => _d2; set => Set(ref _d2, value); }
        private string _d3 = "";
        public string D_Data3 { get => _d3; set => Set(ref _d3, value); }
        private string _d4 = "";
        public string D_Data4 { get => _d4; set => Set(ref _d4, value); }
        private string _d5 = "";
        public string D_Data5 { get => _d5; set => Set(ref _d5, value); }
        private string _d6 = "";
        public string D_Data6 { get => _d6; set => Set(ref _d6, value); }
        private string _d7 = "";
        public string D_Data7 { get => _d7; set => Set(ref _d7, value); }
        private string _d8 = "";
        public string D_Data8 { get => _d8; set => Set(ref _d8, value); }

        // ---------------- IniSetting.ini, loaded once from the DLL ----------------
        public string SampleId { get; set; } = "";
        public string HoseModel { get; set; } = "";
        public double EnvTemp { get; set; }
        public double EnvHumidity { get; set; }
        public string TestDate { get; set; } = "";
        public int TestMinutes { get; set; } = 5;
        public double HeatCapacity { get; set; } = 227;
        public double SafeMove { get; set; } = 1800;

        private long _elapsedMs;
        public long ElapsedMs { get => _elapsedMs; set { if (Set(ref _elapsedMs, value)) { OnPropertyChanged(nameof(ElapsedText)); OnPropertyChanged(nameof(RemainingText)); } } }

        private long _remainingMs;
        public long RemainingMs { get => _remainingMs; set { if (Set(ref _remainingMs, value)) OnPropertyChanged(nameof(RemainingText)); } }

        public string ElapsedText => $"{ElapsedMs / 1000 / 60:00}:{ElapsedMs / 1000 % 60:00}";
        public string RemainingText => RemainingMs > 0
            ? $"{RemainingMs / 1000 / 60:00}:{RemainingMs / 1000 % 60:00}"
            : ElapsedMs > 0 ? "00:00" : $"{TestMinutes:00}:00";

        // ---------------- Form1D extra process values ----------------
        private double _t3; public double T3 { get => _t3; set { if (Set(ref _t3, value)) OnPropertyChanged(nameof(T3Display)); } }
        private double _t4; public double T4 { get => _t4; set { if (Set(ref _t4, value)) OnPropertyChanged(nameof(T4Display)); } }
        private double _t5; public double T5 { get => _t5; set { if (Set(ref _t5, value)) OnPropertyChanged(nameof(T5Display)); } }
        private double _t6; public double T6 { get => _t6; set { if (Set(ref _t6, value)) OnPropertyChanged(nameof(T6Display)); } }
        private double _t7; public double T7 { get => _t7; set { if (Set(ref _t7, value)) OnPropertyChanged(nameof(T7Display)); } }
        private double _t8; public double T8 { get => _t8; set => Set(ref _t8, value); }
        private double _waterIn; public double WaterIn { get => _waterIn; set { if (Set(ref _waterIn, value)) OnPropertyChanged(nameof(WaterInDisplay)); } }
        private double _waterOut; public double WaterOut { get => _waterOut; set { if (Set(ref _waterOut, value)) OnPropertyChanged(nameof(WaterOutDisplay)); } }
        private double _airVelocity; public double AirVelocity { get => _airVelocity; set => Set(ref _airVelocity, value); }
        private double _heatFlux; public double HeatFlux { get => _heatFlux; set => Set(ref _heatFlux, value); }
        private double _heatRate; public double HeatRate { get => _heatRate; set { if (Set(ref _heatRate, value)) OnPropertyChanged(nameof(HeatRateDisplay)); } }
        private double _fluidTemp; public double FluidTemp { get => _fluidTemp; set => Set(ref _fluidTemp, value); }
        // 中段“水流速率 L/min”与表格第 11 列共用这一个值，来自 ini SCANSHUC29。
        private double _waterRate; public double WaterRate { get => _waterRate; set => Set(ref _waterRate, value); }

        // 旧 Form1D 上半区「试验边界条件」8 个可编辑框 → IniSetting.ini [Parameter] SCANSHUC21..28
        // 顺序与旧窗体一致（按 X 坐标）：试件位置气流速度 / 软管内径 / 振动频率 / 振幅 /
        // 加速度 / 流体压力 / 流量 / 温度。
        private string _bc1 = ""; public string BC1 { get => _bc1; set => Set(ref _bc1, value); }
        private string _bc2 = ""; public string BC2 { get => _bc2; set => Set(ref _bc2, value); }
        private string _bc3 = ""; public string BC3 { get => _bc3; set => Set(ref _bc3, value); }
        private string _bc4 = ""; public string BC4 { get => _bc4; set => Set(ref _bc4, value); }
        private string _bc5 = ""; public string BC5 { get => _bc5; set => Set(ref _bc5, value); }
        private string _bc6 = ""; public string BC6 { get => _bc6; set => Set(ref _bc6, value); }
        private string _bc7 = ""; public string BC7 { get => _bc7; set => Set(ref _bc7, value); }
        private string _bc8 = ""; public string BC8 { get => _bc8; set => Set(ref _bc8, value); }
        private double _o2; public double O2 { get => _o2; set => Set(ref _o2, value); }
        private double _co; public double CO { get => _co; set => Set(ref _co, value); }

        // 17 column real-time table, appended per acquisition sample while a test runs.
        public ObservableCollection<SampleRow> Rows { get; } = new();
        public const int RowCapacity = 2000;


        // ---------------- trend page configuration ----------------
        private double _pressureMin = 0;
        public double PressureMin { get => _pressureMin; set => Set(ref _pressureMin, value); }

        private double _pressureMax = 1.0;
        public double PressureMax { get => _pressureMax; set => Set(ref _pressureMax, value); }

        private double _tempMin = 0;
        public double TempMin { get => _tempMin; set => Set(ref _tempMin, value); }

        private double _tempMax = 120;
        public double TempMax { get => _tempMax; set => Set(ref _tempMax, value); }

        private double _flowMin = 0;
        public double FlowMin { get => _flowMin; set => Set(ref _flowMin, value); }

        private double _flowMax = 200;
        public double FlowMax { get => _flowMax; set => Set(ref _flowMax, value); }

        private int _timeWindowSec = 120;
        public int TimeWindowSec { get => _timeWindowSec; set => Set(ref _timeWindowSec, value); }

        // True while the engine is running its simulation backend (no hardware).
        // Stays true until the DLL reports otherwise, so the chart never flips to
        // "live" just because a snapshot arrived.
        private bool _simulate = true;
        public bool Simulate { get => _simulate; set => Set(ref _simulate, value); }

        // ---------------- 回读提示（只读：界面只改文字和颜色，绝不下发） ----------------
        // DM0024 的三个到位灯，判据与旧程序一致（十六进制串左数第 3/2/1 位 == 1）。
        // DM0026 是 D0014/D0015/D0016 的输出回读灯。
        private bool _ackTemp; public bool AckTemp { get => _ackTemp; set => Set(ref _ackTemp, value); }
        private bool _ackHeat; public bool AckHeat { get => _ackHeat; set => Set(ref _ackHeat, value); }
        private bool _ackSample; public bool AckSample { get => _ackSample; set => Set(ref _ackSample, value); }
        private bool _out1; public bool Out1 { get => _out1; set => Set(ref _out1, value); }
        private bool _out2; public bool Out2 { get => _out2; set => Set(ref _out2, value); }
        private bool _out3; public bool Out3 { get => _out3; set => Set(ref _out3, value); }

        private string _statusLimitText = "DM0024=----";
        public string StatusLimitText { get => _statusLimitText; set => Set(ref _statusLimitText, value); }

        private string _statusOutText = "DM0026=----";
        public string StatusOutText { get => _statusOutText; set => Set(ref _statusOutText, value); }

        // "已下发但回读未到位"提示。点过 MODE_TEMP_CAL / MODE_HEAT_CAL / MODE_SAMPLE_TEST
        // 之后由界面自己计秒；到位就变绿，超时只变红并提示去查联锁，程序不会补发任何帧。
        public const int ModeAckTimeoutSec = 60;

        private string _modeWatchText = "回读：等待下发模式字";
        public string ModeWatchText { get => _modeWatchText; set => Set(ref _modeWatchText, value); }

        private string _modeWatchState = "idle";   // idle / wait / ok / late（XAML 按它上色）
        public string ModeWatchState { get => _modeWatchState; set => Set(ref _modeWatchState, value); }

        private string _watchKey = "";
        private string _watchLabel = "";
        private DateTime _watchAt = DateTime.MinValue;

        /// <summary>模式字下发成功后调用：开始计秒，等 DM0024 对应灯亮。</summary>
        public void ArmModeWatch(string act)
        {
            string key, label;
            switch (act.Trim().ToUpperInvariant())
            {
                case "MODE_TEMP_CAL": key = "temp"; label = "温度校准"; break;
                case "MODE_HEAT_CAL": key = "heat"; label = "热流校准"; break;
                case "MODE_SAMPLE_TEST": key = "sample"; label = "样品测试"; break;
                default: return;
            }
            _watchKey = key;
            _watchLabel = label;
            _watchAt = DateTime.Now;
            ModeWatchState = "wait";
            ModeWatchText = $"{label} 已下发 · 回读未到位 0s";
        }

        /// <summary>每个快照 tick 调一次。只读 DM0024 的三个灯，不产生任何写动作。</summary>
        public void TickModeWatch()
        {
            if (_watchKey.Length == 0) return;
            var on = _watchKey == "temp" ? AckTemp : _watchKey == "heat" ? AckHeat : AckSample;
            var sec = (int)Math.Max(0, (DateTime.Now - _watchAt).TotalSeconds);
            if (on)
            {
                ModeWatchState = "ok";
                ModeWatchText = $"{_watchLabel} 回读已到位 · 用时 {sec}s";
                return;
            }
            if (sec >= ModeAckTimeoutSec)
            {
                ModeWatchState = "late";
                ModeWatchText = $"{_watchLabel} 已下发 {sec}s 仍未到位（查 PLC 联锁；程序不会自动补发）";
                return;
            }
            ModeWatchState = "wait";
            ModeWatchText = $"{_watchLabel} 已下发 · 回读未到位 {sec}s（上限 {ModeAckTimeoutSec}s）";
        }

        // Link state of the two acquisition paths. The trend page uses these to
        // decide whether a live curve is legitimate or must stay on history/sim.
        private bool _plcOk;
        public bool PlcOk
        {
            get => _plcOk;
            set
            {
                if (!Set(ref _plcOk, value)) return;
                OnPropertyChanged(nameof(T1Display));
                OnPropertyChanged(nameof(T2Display));
                OnPropertyChanged(nameof(T3Display));
                OnPropertyChanged(nameof(T4Display));
                OnPropertyChanged(nameof(T5Display));
                OnPropertyChanged(nameof(T6Display));
                OnPropertyChanged(nameof(T7Display));
                OnPropertyChanged(nameof(WaterInDisplay));
                OnPropertyChanged(nameof(WaterOutDisplay));
                OnPropertyChanged(nameof(HeatRateDisplay));
            }
        }

        private bool _modbusOk;
        public bool ModbusOk { get => _modbusOk; set => Set(ref _modbusOk, value); }

        // ---- 网口模块（以太网 I/O，192.168.1.11/.12）自己的实时值 ----
        // 曲线页顶部只显示这一路的数：模块断线、通道未接、模块报 0x8000 时是 NaN，
        // 界面显示 "--"，绝不回退到 PLC 串口的读数（两套系统互不相干）。
        private double _trendP = double.NaN;
        private double _trendT = double.NaN;
        private double _trendF = double.NaN;

        public double TrendP
        {
            get => _trendP;
            set
            {
                if (!Set(ref _trendP, value)) return;
                OnPropertyChanged(nameof(TrendPText));
                OnPropertyChanged(nameof(PressureDisplay));
            }
        }

        public double TrendT
        {
            get => _trendT;
            set
            {
                if (!Set(ref _trendT, value)) return;
                OnPropertyChanged(nameof(TrendTText));
                OnPropertyChanged(nameof(FluidTempDisplay));
            }
        }

        public double TrendF
        {
            get => _trendF;
            set
            {
                if (!Set(ref _trendF, value)) return;
                OnPropertyChanged(nameof(TrendFText));
                OnPropertyChanged(nameof(FlowDisplay));
            }
        }

        public string TrendPText => double.IsFinite(_trendP) ? _trendP.ToString("F3") + " bar" : "-- 无数据";
        public string TrendTText => double.IsFinite(_trendT) ? _trendT.ToString("F1") + " ℃" : "-- 无数据";
        public string TrendFText => double.IsFinite(_trendF) ? _trendF.ToString("F2") + " L/min" : "-- 无数据";
        public string T1Display => PlcOk ? T1.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string T2Display => PlcOk ? T2.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string T3Display => PlcOk ? T3.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string T4Display => PlcOk ? T4.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string T5Display => PlcOk ? T5.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string T6Display => PlcOk ? T6.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string T7Display => PlcOk ? T7.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string WaterInDisplay => PlcOk ? WaterIn.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string WaterOutDisplay => PlcOk ? WaterOut.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string HeatRateDisplay => PlcOk ? HeatRate.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string PressureDisplay => double.IsFinite(_trendP) ? _trendP.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string FluidTempDisplay => double.IsFinite(_trendT) ? _trendT.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string FlowDisplay => double.IsFinite(_trendF) ? _trendF.ToString("F0", System.Globalization.CultureInfo.InvariantCulture) : "--";

        // 数据到底来自哪一路：从站 APP 汇总口（127.0.0.1:502 / 24 字）还是备用直连模块。
        // 由 CoreBridge 从快照 modbus.devices 里算出来，曲线页直接显示，不再靠猜。
        private string _trendSource = "";
        public string TrendSource
        {
            get => _trendSource;
            set => Set(ref _trendSource, value);
        }

        public bool ShowPressure { get; set; } = true;
        public bool ShowTemperature { get; set; } = true;
        public bool ShowFlow { get; set; } = true;

        // ---------------- trend buffer ----------------
        private readonly List<TrendPoint> _trend = new();
        private readonly object _trendLock = new();
        public const int TrendCapacity = 5000;

        public void AddTrendPoint(long ts, double pressure, double temperature, double flow,
                                  IReadOnlyDictionary<string, double>? modules = null)
        {
            lock (_trendLock)
            {
                _trend.Add(new TrendPoint
                {
                    Ts = ts,
                    Pressure = pressure,
                    Temperature = temperature,
                    Flow = flow,
                    Modules = modules ?? new Dictionary<string, double>()
                });
                if (_trend.Count > TrendCapacity)
                {
                    _trend.RemoveRange(0, _trend.Count - TrendCapacity);
                }
            }
        }

        public TrendPoint[] GetTrendSnapshot()
        {
            lock (_trendLock)
            {
                return _trend.ToArray();
            }
        }

        public void ClearTrend()
        {
            lock (_trendLock) { _trend.Clear(); }
        }

        // ---------------- log ----------------
        private const int MaxLogLines = 400;

        public void AppendLog(string txt)
        {
            var sb = new StringBuilder(LogText);
            sb.Append(DateTime.Now.ToString("HH:mm:ss")).Append(' ').AppendLine(txt);
            var lines = sb.ToString().Split('\n');
            if (lines.Length > MaxLogLines)
            {
                sb.Clear();
                for (int i = lines.Length - MaxLogLines; i < lines.Length; i++)
                {
                    sb.AppendLine(lines[i]);
                }
            }
            LogText = sb.ToString();
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return false;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
            return true;
        }

        private void OnPropertyChanged(string name)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        /// <summary>IniSetting values arrived after the window was built: refresh the bindings.</summary>
        public void OnIniChanged()
        {
            foreach (var n in new[]
                     {
                         nameof(SampleId), nameof(HoseModel), nameof(EnvTemp), nameof(EnvHumidity),
                         nameof(TestDate), nameof(TestMinutes), nameof(HeatCapacity), nameof(SafeMove),
                         nameof(RemainingText), nameof(AirVelocity), nameof(HeatFlux),
                         nameof(D_Data1), nameof(D_Data2), nameof(D_Data3), nameof(D_Data4),
                         nameof(D_Data5), nameof(D_Data6), nameof(D_Data7), nameof(D_Data8)
                     })
            {
                OnPropertyChanged(n);
            }
        }

        /// <summary>Appends one live row to the Form1D table, keeping the newest 2000.</summary>
        public void AddSampleRow(SampleRow row)
        {
            Rows.Add(row);
            while (Rows.Count > RowCapacity) Rows.RemoveAt(0);
        }

        public void RaiseAll()
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }
    }
}
