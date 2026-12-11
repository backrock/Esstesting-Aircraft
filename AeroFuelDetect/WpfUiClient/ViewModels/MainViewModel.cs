// =============================================================================
// MainViewModel：整个界面的状态中枢（几乎所有页面都绑它）
//
// 主要内容：
//   SampleRows       试验数据表（旧 Form1D 的 17 列表格，按秒一行 + 段分隔行）
//   TrendPoints      曲线用的采样点（压力/温度/流量 + 网口模块多通道）
//   ModeWatchState   模式指令（0096/0097/0098）的到位跟踪状态机
//   LogLines / 状态栏文字 / 流程进度 / 语言刷新
//
// 提醒：这里的数值全部来自 CoreBridge 推来的快照，视图层不再做任何换算；
// 表格里的算术（平均值、热流速率、热通量）都写在 SampleRow 或 RecalculateAverages 里，
// 避免同一公式散落在 XAML 绑定里。
// =============================================================================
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
        public double AvgT2T6 => (T2 + T3 + T4 + T5 + T6) / 5.0;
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

        // —— 段分隔行：温度段 / 热流段 / 样品段之间插一行文字，整行只有文字没有数据 ——
        public bool IsNote { get; set; }
        public string Note { get; set; } = "";
        public string TimeCell => IsNote
            ? Note
            : TestSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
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
        // 从 CSV 读回来的历史曲线没有多通道，Modules 为空，退回上面的单值字段。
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
        private int _testMinutes = 5;
        public int TestMinutes
        {
            get => _testMinutes;
            set
            {
                if (!Set(ref _testMinutes, value)) return;
                OnPropertyChanged(nameof(RemainingText));
                // 试验时长对外仍是分钟（防火时间 SCANSHUC10 / 报告 / C++ test_minutes），
                // 样品测试页上手填的是秒，两者在 setter 里保持同步。
                if (_sampleSeconds != value * 60)
                {
                    _sampleSeconds = value * 60;
                    OnPropertyChanged(nameof(SampleSeconds));
                }
            }
        }

        // 样品段运行时长（秒）：页面直接填秒，流程按秒等待；保存时另存 SCANSHUC40，
        // 同时把四舍五入后的分钟数写回 SCANSHUC10，保证基本信息页/报告那边仍是分钟口径。
        private int _sampleSeconds = 300;
        public int SampleSeconds
        {
            get => _sampleSeconds;
            set { if (Set(ref _sampleSeconds, value)) OnPropertyChanged(nameof(RemainingText)); }
        }
        // 校准页的两个可配置时间：点火后先等待，再移动到校准位；到位后开始计燃烧时间。
        // 校准测试（热电偶 + 热流合并后只有一套）：
        //   预燃等待 → SCANSHUC30；热电偶燃烧 → SCANSHUC31；热流燃烧 → SCANSHUC33。
        private int _calPreBurnSeconds = 60;
        public int CalPreBurnSeconds { get => _calPreBurnSeconds; set => Set(ref _calPreBurnSeconds, value); }
        private int _calBurnSeconds = 120;
        public int CalBurnSeconds { get => _calBurnSeconds; set => Set(ref _calBurnSeconds, value); }
        private int _heatBurnSeconds = 120;
        public int HeatBurnSeconds { get => _heatBurnSeconds; set => Set(ref _heatBurnSeconds, value); }

        // 样品测试（MAIN 流程）的三段保温时长，单位“秒”（用户口径：流程时间是按秒走的）。
        //   预热（第 2 步）、温度段保温（第 5 / 17 步）、热流段保温（第 8 / 14 步，前后两段共用本值）；
        //   ini 键 SCANSHUC37/38/39（旧 34/35/36 是分钟口径，已弃用不再读）；
        //   样品段时长不在这里，仍走 TestMinutes（= IniSetting.ini SCANSHUC10「防火时间」，单位分钟）。
        private int _preheatSeconds = 300;
        public int PreheatSeconds { get => _preheatSeconds; set => Set(ref _preheatSeconds, value); }
        private int _tempHoldSeconds = 300;
        public int TempHoldSeconds { get => _tempHoldSeconds; set => Set(ref _tempHoldSeconds, value); }
        private int _heatHoldSeconds = 300;
        public int HeatHoldSeconds { get => _heatHoldSeconds; set => Set(ref _heatHoldSeconds, value); }
        public double HeatCapacity { get; set; } = 227;
        public double SafeMove { get; set; } = 1800;

        // 旧 Form1B 十项基本信息：手填，只存内存，报告生成时直接读取。
        public BasicInfo BasicInfo { get; } = new()
        {
            TestDate = DateTime.Now.ToString("yyyy-MM-dd"),
            FireMinutes = "5"
        };

        private long _elapsedMs;
        public long ElapsedMs { get => _elapsedMs; set { if (Set(ref _elapsedMs, value)) { OnPropertyChanged(nameof(ElapsedText)); OnPropertyChanged(nameof(RemainingText)); } } }

        public string ElapsedText => $"{ElapsedMs / 1000 / 60:00}:{ElapsedMs / 1000 % 60:00}";
        // 倒计时由 WPF 自己算：TestMinutes 是本机 ini 的值，ElapsedMs 来自快照。
        // C++ 不再保存试验时长、也不再算 remaining_ms。
        public string RemainingText
        {
            get
            {
                if (ElapsedMs <= 0) return $"{TestMinutes:00}:00";
                var remain = Math.Max(0L, (long)SampleSeconds * 1000L - ElapsedMs);
                return remain <= 0 ? "00:00" : $"{remain / 1000 / 60:00}:{remain / 1000 % 60:00}";
            }
        }

        // ---------------- Form1D extra process values ----------------
        private double _t3; public double T3 { get => _t3; set { if (Set(ref _t3, value)) OnPropertyChanged(nameof(T3Display)); } }
        private double _t4; public double T4 { get => _t4; set { if (Set(ref _t4, value)) OnPropertyChanged(nameof(T4Display)); } }
        private double _t5; public double T5 { get => _t5; set { if (Set(ref _t5, value)) OnPropertyChanged(nameof(T5Display)); } }
        private double _t6; public double T6 { get => _t6; set { if (Set(ref _t6, value)) OnPropertyChanged(nameof(T6Display)); } }
        private double _t7; public double T7 { get => _t7; set { if (Set(ref _t7, value)) OnPropertyChanged(nameof(T7Display)); } }
        private double _t8; public double T8 { get => _t8; set => Set(ref _t8, value); }
        // 旧 Form1D LabelT9：DM0008 ×0.1。1.1 版顶部「出水口温度」就是它的段内均值。
        private double _t9; public double T9 { get => _t9; set => Set(ref _t9, value); }

        // 旧 Form1D 第二行「每个热电偶温度平均值℃」：试验开始 120 s 后按采集行累计，
        // 与旧工程跳过前 120 s 再累加的口径一致；AvgFive 即旧 LabelW8（T2..T6 五个平均）。
        private double _avgT1; public double AvgT1 { get => _avgT1; private set { if (Set(ref _avgT1, value)) OnPropertyChanged(nameof(AvgT1Display)); } }
        private double _avgT2; public double AvgT2 { get => _avgT2; private set { if (Set(ref _avgT2, value)) OnPropertyChanged(nameof(AvgT2Display)); } }
        private double _avgT3; public double AvgT3 { get => _avgT3; private set { if (Set(ref _avgT3, value)) OnPropertyChanged(nameof(AvgT3Display)); } }
        private double _avgT4; public double AvgT4 { get => _avgT4; private set { if (Set(ref _avgT4, value)) OnPropertyChanged(nameof(AvgT4Display)); } }
        private double _avgT5; public double AvgT5 { get => _avgT5; private set { if (Set(ref _avgT5, value)) OnPropertyChanged(nameof(AvgT5Display)); } }
        private double _avgT6; public double AvgT6 { get => _avgT6; private set { if (Set(ref _avgT6, value)) OnPropertyChanged(nameof(AvgT6Display)); } }
        private double _avgT7; public double AvgT7 { get => _avgT7; private set { if (Set(ref _avgT7, value)) OnPropertyChanged(nameof(AvgT7Display)); } }
        // 第二行“每个热电偶温度平均值”：按 1 秒窗口对 T1~T7 分别求平均，
        // 表格每秒追加的也是这一组值，不再用累计平均。
        private double _secAvgT1, _secAvgT2, _secAvgT3, _secAvgT4, _secAvgT5, _secAvgT6, _secAvgT7;
        private bool _secAvgSet;
        public void SetSecondAverages(double t1, double t2, double t3, double t4, double t5, double t6, double t7)
        {
            _secAvgT1 = t1; _secAvgT2 = t2; _secAvgT3 = t3; _secAvgT4 = t4;
            _secAvgT5 = t5; _secAvgT6 = t6; _secAvgT7 = t7;
            _secAvgSet = true;
            OnPropertyChanged(nameof(SecAvgT1Display));
            OnPropertyChanged(nameof(SecAvgT2Display));
            OnPropertyChanged(nameof(SecAvgT3Display));
            OnPropertyChanged(nameof(SecAvgT4Display));
            OnPropertyChanged(nameof(SecAvgT5Display));
            OnPropertyChanged(nameof(SecAvgT6Display));
            OnPropertyChanged(nameof(SecAvgT7Display));
        }
        private double _avgFive; public double AvgFive { get => _avgFive; private set => Set(ref _avgFive, value); }
        private double _waterIn; public double WaterIn { get => _waterIn; set { if (Set(ref _waterIn, value)) OnPropertyChanged(nameof(WaterInDisplay)); } }
        private double _waterOut; public double WaterOut { get => _waterOut; set { if (Set(ref _waterOut, value)) OnPropertyChanged(nameof(WaterOutDisplay)); } }
        private double _liquid; public double Liquid { get => _liquid; set { if (Set(ref _liquid, value)) OnPropertyChanged(nameof(LiquidDisplay)); } }

        // ---- 定位页实时位置（AR 区只读，A0275~A0278 / A0322~A0323）----
        // 旋转：±4348 ↔ ±90°，显示成角度；高度/距离：1 坐标 = 10 脉冲，÷10 显示。
        private int _arRot; public int ArRot { get => _arRot; set { if (Set(ref _arRot, value)) OnPropertyChanged(nameof(ArRotDisplay)); } }
        private int _arHeight; public int ArHeight { get => _arHeight; set { if (Set(ref _arHeight, value)) OnPropertyChanged(nameof(ArHeightDisplay)); } }
        private int _arDist; public int ArDist { get => _arDist; set { if (Set(ref _arDist, value)) OnPropertyChanged(nameof(ArDistDisplay)); } }
        private bool _arOk; public bool ArOk { get => _arOk; set { if (Set(ref _arOk, value)) { OnPropertyChanged(nameof(ArRotDisplay)); OnPropertyChanged(nameof(ArHeightDisplay)); OnPropertyChanged(nameof(ArDistDisplay)); } } }
        public string ArRotDisplay => ArOk
            ? (ArRot / 4348.0 * 90.0).ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + "°"
            : "--";
        public string ArHeightDisplay => ArOk
            ? (ArHeight / 10.0).ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string ArDistDisplay => ArOk
            ? (ArDist / 10.0).ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        private double _airVelocity; public double AirVelocity { get => _airVelocity; set => Set(ref _airVelocity, value); }
        private double _heatFlux; public double HeatFlux { get => _heatFlux; set { if (Set(ref _heatFlux, value)) OnPropertyChanged(nameof(HeatFluxDisplay)); } }
        private double _heatRate; public double HeatRate { get => _heatRate; set { if (Set(ref _heatRate, value)) OnPropertyChanged(nameof(HeatRateDisplay)); } }
        // 中段“水流速率 L/min”与表格第 11 列共用这一个值，由 BC9（SCANSHUC29）驱动：
        // 手填框是唯一来源，报告第 29 号字段也取 BC9，三处不会各说各话。
        private double _waterRate; public double WaterRate { get => _waterRate; set { if (Set(ref _waterRate, value)) OnPropertyChanged(nameof(WaterRateDisplay)); } }

        // 旧 Form1D 上半区「试验边界条件」九项 → IniSetting.ini [Parameter] SCANSHUC21..29
        // 顺序与旧窗体一致（按 X 坐标）：试件位置气流速度 / 软管内径 / 振动频率 / 振幅 /
        // 加速度 / 流体压力 / 流量 / 温度 / 水流速率。三个试验页共用这一份，读写统一走
        // Services.TestConditions。
        private string _bc1 = ""; public string BC1 { get => _bc1; set => Set(ref _bc1, value); }
        private string _bc2 = ""; public string BC2 { get => _bc2; set => Set(ref _bc2, value); }
        private string _bc3 = ""; public string BC3 { get => _bc3; set => Set(ref _bc3, value); }
        private string _bc4 = ""; public string BC4 { get => _bc4; set => Set(ref _bc4, value); }
        private string _bc5 = ""; public string BC5 { get => _bc5; set => Set(ref _bc5, value); }
        private string _bc6 = ""; public string BC6 { get => _bc6; set => Set(ref _bc6, value); }
        private string _bc7 = ""; public string BC7 { get => _bc7; set => Set(ref _bc7, value); }
        private string _bc8 = ""; public string BC8 { get => _bc8; set => Set(ref _bc8, value); }
        private string _bc9 = "";
        public string BC9
        {
            get => _bc9;
            set
            {
                if (!Set(ref _bc9, value)) return;
                // 表格「水流量 L/min」列和中段显示都用 WaterRate，必须跟着手填框走。
                WaterRate = double.TryParse((_bc9 ?? "").Trim(), System.Globalization.NumberStyles.Float,
                                            System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0;
            }
        }
        private double _o2; public double O2 { get => _o2; set => Set(ref _o2, value); }
        private double _co; public double CO { get => _co; set => Set(ref _co, value); }

        // 17 column real-time table, appended per acquisition sample while a test runs.
        // 三条试验路径各一份，切换页面不串数据；ActiveRows 指向当前页面正在跑的那一份。
        public ObservableCollection<SampleRow> SampleRows { get; } = new();
        // 校准测试（热电偶 + 热流合并成一页一条流程）：两段共用这一份表，中间插分隔行。
        public ObservableCollection<SampleRow> CalRows { get; } = new();
        public ObservableCollection<SampleRow> Rows => SampleRows;
        private ObservableCollection<SampleRow> _activeRows = null!;
        public ObservableCollection<SampleRow> ActiveRows => _activeRows ??= SampleRows;
        public const int RowCapacity = 2000;

        // 当前页面属于哪条试验：sample / cal。停止时自动出报告按它选模板。
        public string ActiveReportMode { get; private set; } = "sample";

        // 点「开始试验」且到位后才开始记数据行；任何停止路径只允许出一次报告。
        public bool ReportArmed { get; set; }

        public void SetActiveRows(string mode)
        {
            ActiveReportMode = mode;
            _activeRows = mode switch
            {
                "cal" => CalRows,
                _ => SampleRows
            };
            OnPropertyChanged(nameof(ActiveRows));
            RecalculateAverages();
        }

        /// <summary>
        /// 顶部「热电偶平均值」：累加本段燃烧开始后的前 120 秒（2 分钟）的每一个采集行，
        /// 烧满 2 分钟才用「累加值 ÷ 累加次数」出数；不满 2 分钟一律显示 "--"。
        /// 段起点 = 表格里最后一个分段（—— xxx段 ——）之后的第一个采集行；
        /// 2 分钟窗口满了之后的行走不进累加，数值自然固定；段结束后仍保留这一段的结果。
        /// </summary>
        public void RecalculateAverages()
        {
            var rows = ActiveRows;
            // 热电偶段的平均值只要算出过一次就冻结：之后进入热流段、中间插分隔行、
            // 来回切页面都不再重算，更不会退回 "--"；只有重新「开始试验」才 ResetAverages()。
            if (rows == CalRows && _avgFrozen) return;
            int startIdx = 0;
            string lastNote = "";
            for (int i = rows.Count - 1; i >= 0; i--)
            {
                if (rows[i].IsNote) { startIdx = i + 1; lastNote = rows[i].Note ?? ""; break; }
            }
            // CAL 页只有一段"热电偶平均值"：它只属于热电偶段。热流段哪怕热电偶段没烧满
            // 120 秒也不能拿热流段的数据去顶，直接保持原样（"--" 或已冻结的值）。
            if (rows == CalRows && lastNote.Contains("热流")) return;
            // 什么时候该出数：只听右侧那个倒计时（第 5 步燃烧计时，StepElapsedMs 到 StepWaitMs）。
            // 倒计时没归零 → 保持 "--"；归零 → 手上几行就按几行算，n==0 之外的都必须显示。
            if (rows == CalRows && !AvgCountDownDone) return;
            double s1 = 0, s2 = 0, s3 = 0, s4 = 0, s5 = 0, s6 = 0, s7 = 0;
            var n = 0;
            for (int i = startIdx; i < rows.Count; i++)
            {
                var r = rows[i];
                if (r.IsNote) continue;         // 段分隔行没有数据，不参与平均
                s1 += r.T1; s2 += r.T2; s3 += r.T3; s4 += r.T4;
                s5 += r.T5; s6 += r.T6; s7 += r.T7;
                n++;
            }
            if (n == 0)
            {
                // 一行都没有：确实算不出来，保持 "--"。
                AvgT1 = AvgT2 = AvgT3 = AvgT4 = AvgT5 = AvgT6 = AvgT7 = 0;
                AvgFive = 0;
                SetAvgReady(false);
                return;
            }
            AvgT1 = s1 / n; AvgT2 = s2 / n; AvgT3 = s3 / n; AvgT4 = s4 / n;
            AvgT5 = s5 / n; AvgT6 = s6 / n; AvgT7 = s7 / n;
            AvgFive = (AvgT2 + AvgT3 + AvgT4 + AvgT5 + AvgT6) / 5.0;
            SetAvgReady(true);
            if (rows == CalRows && !_avgFrozen)
            {
                _avgFrozen = true;   // 热电偶段 2 分钟平均值定版
                AppendLog($"热电偶 2 分钟平均值已定版：累加 {n} 次。");
            }
        }

        /// <summary>倒计时是否已归零（由 CoreBridge 每帧按第 5 步 StepElapsedMs/StepWaitMs 写入）。</summary>
        public bool AvgCountDownDone { get; set; }

        private bool _avgFrozen;

        /// <summary>重新开始一次试验时把平均值彻底清掉（连同冻结标志），回到 "--"。</summary>
        public void ResetAverages()
        {
            _avgFrozen = false;
            AvgCountDownDone = false;
            AvgT1 = AvgT2 = AvgT3 = AvgT4 = AvgT5 = AvgT6 = AvgT7 = 0;
            AvgFive = 0;
            SetAvgReady(false);
        }

        private bool _avgReady;
        /// <summary>本段是否已经有可用的平均值（有数据才显示，段结束后保持显示）。</summary>
        public bool AvgReady => _avgReady;
        private void SetAvgReady(bool ready)
        {
            if (_avgReady == ready) return;
            _avgReady = ready;
            foreach (var n in new[]
                     {
                         nameof(AvgReady), nameof(AvgT1Display), nameof(AvgT2Display), nameof(AvgT3Display),
                         nameof(AvgT4Display), nameof(AvgT5Display), nameof(AvgT6Display), nameof(AvgT7Display),
                         nameof(AvgFiveDisplay)
                     })
            {
                OnPropertyChanged(n);
            }
        }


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

        // 到位后才开始显示/记录；回原点、关火或试验停止后立即关闭，界面回到 “--”。
        private bool _captureActive;
        public bool CaptureActive
        {
            get => _captureActive;
            set
            {
                if (!Set(ref _captureActive, value)) return;
                if (!value) _secAvgSet = false;
                OnPropertyChanged(nameof(T1Display));
                OnPropertyChanged(nameof(T2Display));
                OnPropertyChanged(nameof(T3Display));
                OnPropertyChanged(nameof(T4Display));
                OnPropertyChanged(nameof(T5Display));
                OnPropertyChanged(nameof(T6Display));
                OnPropertyChanged(nameof(T7Display));
                OnPropertyChanged(nameof(WaterInDisplay));
                OnPropertyChanged(nameof(WaterOutDisplay));
                OnPropertyChanged(nameof(LiquidDisplay));
                OnPropertyChanged(nameof(WaterRateDisplay));
                OnPropertyChanged(nameof(HeatRateDisplay));
                OnPropertyChanged(nameof(HeatFluxDisplay));
                OnPropertyChanged(nameof(PressureDisplay));
                OnPropertyChanged(nameof(FluidTempDisplay));
                OnPropertyChanged(nameof(FlowDisplay));
                OnPropertyChanged(nameof(AvgT1Display));
                OnPropertyChanged(nameof(AvgT2Display));
                OnPropertyChanged(nameof(AvgT3Display));
                OnPropertyChanged(nameof(AvgT4Display));
                OnPropertyChanged(nameof(AvgT5Display));
                OnPropertyChanged(nameof(AvgT6Display));
                OnPropertyChanged(nameof(AvgT7Display));
                OnPropertyChanged(nameof(SecAvgT1Display));
                OnPropertyChanged(nameof(SecAvgT2Display));
                OnPropertyChanged(nameof(SecAvgT3Display));
                OnPropertyChanged(nameof(SecAvgT4Display));
                OnPropertyChanged(nameof(SecAvgT5Display));
                OnPropertyChanged(nameof(SecAvgT6Display));
                OnPropertyChanged(nameof(SecAvgT7Display));
            }
        }

        // "已下发但回读未到位"提示。点过 MODE_TEMP_CAL / MODE_HEAT_CAL / MODE_SAMPLE_TEST
        // 之后由界面自己计秒；到位就变绿，超时只变红并提示去查联锁，程序不会补发任何帧。
        public const int ModeAckTimeoutSec = 60;

        private string _modeWatchText = WpfAppUI.Localization.Lang.IsEnglish
            ? "Read-back: waiting for the mode word"
            : "回读：等待下发模式字";
        public string ModeWatchText { get => _modeWatchText; set => Set(ref _modeWatchText, value); }

        private string _modeWatchState = "idle";   // idle / wait / ok / late（XAML 按它上色）
        public string ModeWatchState { get => _modeWatchState; set => Set(ref _modeWatchState, value); }

        private string _watchKey = "";
        private DateTime _watchAt = DateTime.MinValue;

        // 语言切换时不用重建：标签每次现算，下一个 tick 就跟着变。
        private string WatchLabel()
        {
            var en = WpfAppUI.Localization.Lang.IsEnglish;
            switch (_watchKey)
            {
                case "temp": return en ? "Temperature calibration" : "温度校准";
                case "heat": return en ? "Heat-flux calibration" : "热流校准";
                case "sample": return en ? "Sample test" : "样品测试";
                default: return "";
            }
        }

        /// <summary>模式字下发成功后调用：开始计秒，等 DM0024 对应灯亮。</summary>
        public void ArmModeWatch(string act)
        {
            string key;
            switch (act.Trim().ToUpperInvariant())
            {
                case "MODE_TEMP_CAL": key = "temp"; break;
                case "MODE_HEAT_CAL": key = "heat"; break;
                case "MODE_SAMPLE_TEST": key = "sample"; break;
                default: return;
            }
            _watchKey = key;
            _watchAt = DateTime.Now;
            ModeWatchState = "wait";
            TickModeWatch();
        }

        /// <summary>人工放行（DM0024 等不到位时点“标记已到位”）：状态栏改成人工确认，别再红着报未到位。</summary>
        public void MarkModeAckManual()
        {
            if (_watchKey.Length == 0) return;
            ModeWatchState = "manual";
            var label = WatchLabel();
            ModeWatchText = WpfAppUI.Localization.Lang.IsEnglish
                ? $"{label} arrival confirmed manually"
                : $"{label} 已人工确认到位";
        }

        /// <summary>流程结束 / 停止 / 超时收口：停止盯模式字，避免结束后继续报“未到位”。</summary>
        public void ClearModeWatch()
        {
            _watchKey = "";
            _watchAt = DateTime.MinValue;
            ModeWatchState = "idle";
            ModeWatchText = WpfAppUI.Localization.Lang.IsEnglish
                ? "Read-back: waiting for the mode word"
                : "回读：等待下发模式字";
        }

        /// <summary>每个快照 tick 调一次。只读 DM0024 的三个灯，不产生任何写动作。</summary>
        public void TickModeWatch()
        {
            // 空闲态也每 tick 刷新一次：切换中英文后这句提示要立刻跟着变。
            if (_watchKey.Length == 0)
            {
                var idle = WpfAppUI.Localization.Lang.IsEnglish
                    ? "Read-back: waiting for the mode word"
                    : "回读：等待下发模式字";
                if (ModeWatchText != idle) ModeWatchText = idle;
                return;
            }
            // 人工放行过就定住：回读位不会亮，但人已经确认，不能再刷成“未到位”。
            if (ModeWatchState == "manual")
            {
                ModeWatchText = WpfAppUI.Localization.Lang.IsEnglish
                    ? $"{WatchLabel()} arrival confirmed manually"
                    : $"{WatchLabel()} 已人工确认到位";
                return;
            }
            // 已经到位过就定住，别因为后面 STOP_TEST 把灯打回 0 又报“未到位”。
            if (ModeWatchState == "ok")
            {
                var secOk = (int)Math.Max(0, (DateTime.Now - _watchAt).TotalSeconds);
                var lblOk = WatchLabel();
                ModeWatchText = WpfAppUI.Localization.Lang.IsEnglish
                    ? $"{lblOk} ack confirmed · {secOk}s"
                    : $"{lblOk} 回读已到位 · 用时 {secOk}s";
                return;
            }
            var on = _watchKey == "temp" ? AckTemp : _watchKey == "heat" ? AckHeat : AckSample;
            var sec = (int)Math.Max(0, (DateTime.Now - _watchAt).TotalSeconds);
            var en = WpfAppUI.Localization.Lang.IsEnglish;
            var label = WatchLabel();
            if (on)
            {
                ModeWatchState = "ok";
                ModeWatchText = en
                    ? $"{label} ack confirmed · {sec}s"
                    : $"{label} 回读已到位 · 用时 {sec}s";
                return;
            }
            if (sec >= ModeAckTimeoutSec)
            {
                ModeWatchState = "late";
                ModeWatchText = en
                    ? $"{label} dispatched {sec}s ago, still not acknowledged (check PLC interlocks; no auto resend)"
                    : $"{label} 已下发 {sec}s 仍未到位（查 PLC 联锁；程序不会自动补发）";
                return;
            }
            ModeWatchState = "wait";
            ModeWatchText = en
                ? $"{label} dispatched · not acknowledged {sec}s (limit {ModeAckTimeoutSec}s)"
                : $"{label} 已下发 · 回读未到位 {sec}s（上限 {ModeAckTimeoutSec}s）";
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
                OnPropertyChanged(nameof(LiquidDisplay));
                OnPropertyChanged(nameof(HeatRateDisplay));
            }
        }

        private bool _modbusOk;
        public bool ModbusOk { get => _modbusOk; set => Set(ref _modbusOk, value); }

        // Modbus 仿真提示：none 时为空串（状态栏不占位），仿真时显示“Modbus 仿真（无报文）”。
        private string _modbusSimulateText = "";
        public string ModbusSimulateText { get => _modbusSimulateText; set => Set(ref _modbusSimulateText, value); }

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

        public string TrendPText => double.IsFinite(_trendP) ? _trendP.ToString("F3") + " bar" : WpfAppUI.Localization.Lang.IsEnglish ? "-- no data" : "-- 无数据";
        public string TrendTText => double.IsFinite(_trendT) ? _trendT.ToString("F1") + " ℃" : WpfAppUI.Localization.Lang.IsEnglish ? "-- no data" : "-- 无数据";
        public string TrendFText => double.IsFinite(_trendF) ? _trendF.ToString("F2") + " L/min" : WpfAppUI.Localization.Lang.IsEnglish ? "-- no data" : "-- 无数据";

        /// <summary>
        /// 语言切换后由 MainWindow 调用：重算所有“算出来”的文本，让界面立刻跟上语言。
        /// </summary>
        public void RefreshLang()
        {
            OnPropertyChanged(nameof(TrendPText));
            OnPropertyChanged(nameof(TrendTText));
            OnPropertyChanged(nameof(TrendFText));
            TickModeWatch();   // 状态栏“回读：… 模式字”现算
        }
        // 旧 Form1D 在 PLC 无应答时显示 0.0；新流程要求“到位前/停止后不显示”，统一给 “--”。
        public string T1Display => PlcOk ? T1.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string T2Display => PlcOk ? T2.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string T3Display => PlcOk ? T3.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string T4Display => PlcOk ? T4.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string T5Display => PlcOk ? T5.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string T6Display => PlcOk ? T6.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string T7Display => PlcOk ? T7.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        // 进/出水不再跟 PlcOk 联动：定位/换段时串口忙会导致 PlcOk 瞬时 false，
        // 一 false 就把已经出来的温度显示成 “--”，看上去就是“消失了”。
        // 有值就一直显示到下次试验开始清 0 为止。
        public string WaterInDisplay => WaterIn != 0 ? WaterIn.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string WaterOutDisplay => WaterOut != 0 ? WaterOut.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string LiquidDisplay => PlcOk ? Liquid.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string WaterRateDisplay => PlcOk ? WaterRate.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        // 旧 LabelHOT 用 Strings.Format(...,"0.00")，所以热流速率显示两位小数。
        public string HeatRateDisplay => PlcOk ? HeatRate.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string HeatFluxDisplay => PlcOk ? HeatFlux.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string PressureDisplay => double.IsFinite(_trendP) ? _trendP.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) : "--";
        // 三个试验页的流体温度/压力/流量只认曲线（网口 I/O 模块）那一份，曲线没值就显示 “--”，
        // 不再回退 PLC 串口的字（两套系统互不相干，回退会让人以为串口也能出流量温度）。
        public string FluidTempDisplay => double.IsFinite(_trendT)
            ? _trendT.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string FlowDisplay => double.IsFinite(_trendF)
            ? _trendF.ToString("F0", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string AvgT1Display => AvgReady ? AvgT1.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string AvgT2Display => AvgReady ? AvgT2.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string AvgT3Display => AvgReady ? AvgT3.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string AvgT4Display => AvgReady ? AvgT4.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string AvgT5Display => AvgReady ? AvgT5.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string AvgT6Display => AvgReady ? AvgT6.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string AvgT7Display => AvgReady ? AvgT7.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string AvgFiveDisplay => AvgReady ? AvgFive.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string SecAvgT1Display => CaptureActive && _secAvgSet ? _secAvgT1.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string SecAvgT2Display => CaptureActive && _secAvgSet ? _secAvgT2.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string SecAvgT3Display => CaptureActive && _secAvgSet ? _secAvgT3.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string SecAvgT4Display => CaptureActive && _secAvgSet ? _secAvgT4.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string SecAvgT5Display => CaptureActive && _secAvgSet ? _secAvgT5.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string SecAvgT6Display => CaptureActive && _secAvgSet ? _secAvgT6.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";
        public string SecAvgT7Display => CaptureActive && _secAvgSet ? _secAvgT7.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "--";

        // 数据到底来自哪一路：从站 APP 汇总口（127.0.0.1:502 / 24 字）还是备用直连模块。
        // 由 CoreBridge 从快照 modbus.devices 里算出来，曲线页直接显示，不再靠猜。
        private string _trendSource = "";
        public string TrendSource
        {
            get => _trendSource;
            set => Set(ref _trendSource, value);
        }

        // 精简版（一行）：角色 + ip:port + 状态，不含 raw 与逐通道工程量，给小看板和底部状态行用。
        private string _trendSourceBrief = "";
        public string TrendSourceBrief
        {
            get => _trendSourceBrief;
            set => Set(ref _trendSourceBrief, value);
        }

        public bool ShowPressure { get; set; } = true;
        public bool ShowTemperature { get; set; } = true;
        public bool ShowFlow { get; set; } = true;

        // ---------------- trend buffer ----------------
        private readonly List<TrendPoint> _trend = new();
        private readonly object _trendLock = new();
        // 内存里保留约 12000 个点（按 2~3 点/秒约 70~100 分钟），够一次试验的回看；
        // 更长的时间跨度靠 Ui\data\RYCURVE 的 CSV + “选择历史文件”，内存不无限攒。
        public const int TrendCapacity = 12000;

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
            // 界面能看到的那份，同步落盘到 Ui\logs\ui_yyyyMMdd.log（按天，一份句柄）。
            Services.UiLogFile.Append(txt);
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
            var rows = ActiveRows;
            rows.Add(row);
            while (rows.Count > RowCapacity) rows.RemoveAt(0);
            RecalculateAverages();
        }

        public void RaiseAll()
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }
    }
}

