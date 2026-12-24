// =============================================================================
// StageBoardViewModel：样品测试页的“阶段看板”（取代原来的实时数据表）
//
// 一个阶段只显示这一阶段自己的量：
//   预热      —— 只有倒计时，没有任何曲线和数值（预热段本来不记录数据）
//   温度段    —— 七个热电偶：七条曲线 + 七个当前值
//   温度段结束—— 只留七个热电偶的平均值（数字），曲线不再画
//   热流段    —— 进水 / 出水两条温度曲线 + 热流速率 / 热通量 / 水流量 的当前值
//   样品段    —— 进水 / 出水 / 热电偶平均值 三条曲线 + 热通量等当前值
//
// 换段即清空：进入新阶段时缓冲全部丢掉，画面上不留上一段的痕迹。
// 数据来源只有一条：CoreBridge 每秒结算好的全过程行（RowTap），任何燃烧段都有，
// 与“表格满 120 秒才进报告”是两回事，所以曲线上来就有值。
// =============================================================================
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows.Media;
using WpfAppUI.Services;

namespace WpfAppUI.ViewModels
{
    /// <summary>看板上的一个当前值：颜色圆点 + 名称 + 数值（颜色与同一条曲线一致）。</summary>
    public sealed class StageValue
    {
        public string Label { get; init; } = "";
        public string Text { get; init; } = "";
        public string Unit { get; init; } = "℃";
        public Brush Brush { get; init; } = Brushes.Gray;
    }

    /// <summary>一条曲线：名称 + 颜色 + 逐秒的点（第 0 点就是本段第 1 秒）。</summary>
    public sealed class StageSeries
    {
        public string Name { get; init; } = "";
        public Brush Brush { get; init; } = Brushes.Gray;
        public double[] Points { get; init; } = Array.Empty<double>();
    }

    public sealed class StageBoardViewModel : NotifyVm
    {
        public enum Kind { None, Preheat, Temp, TempDone, Heat, Sample, Result }

        /// <summary>七个热电偶要七种颜色：深浅两套主题下都看得清的固定色板。</summary>
        private static readonly Brush[] Palette = BuildPalette();

        private static Brush[] BuildPalette()
        {
            var hex = new[] { "#E15759", "#4E79A7", "#F28E2B", "#76B7B2", "#59A14F", "#C2A52C", "#B07AA1" };
            var arr = new Brush[hex.Length];
            for (var i = 0; i < hex.Length; i++)
            {
                var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex[i]));
                b.Freeze();
                arr[i] = b;
            }
            return arr;
        }

        private Kind _kind = Kind.None;
        private readonly List<List<double>> _buf = new();
        private double[] _tempMeans = Array.Empty<double>();
        // 温度段正式开始的缓冲下标（其前的点是定位/预热阶段的常温点，只画线、不进均值）。
        private int _tempSegStart;

        // 样品段三张小图的缓冲：进口/出口压力、进口/出口温度、流量（单位各不相同，所以分开画）。
        private readonly List<double> _sPIn = new();
        private readonly List<double> _sPOut = new();
        private readonly List<double> _sTIn = new();
        private readonly List<double> _sTOut = new();
        private readonly List<double> _sFlow = new();

        // 热流段两张小图的缓冲：热流速率（W）、热通量（kW/m²）——单位不同，各画一张（原型 calPage 热流校准版式）。
        private readonly List<double> _sHeatRate = new();
        private readonly List<double> _sHeatFlux = new();

        // 样品段的当前值（网口模块实时值，与曲线同源）。
        private double _livePIn = double.NaN, _livePOut = double.NaN, _liveTIn = double.NaN,
                       _liveTOut = double.NaN, _liveFlow = double.NaN;

        private string _title = "待机";
        public string Title { get => _title; private set => Set(ref _title, value); }

        private string _hint = "";
        public string Hint { get => _hint; private set => Set(ref _hint, value); }

        private IReadOnlyList<StageValue> _values = Array.Empty<StageValue>();
        public IReadOnlyList<StageValue> Values { get => _values; private set => Set(ref _values, value); }

        /// <summary>温度段/热流段用单张曲线；样品段改成三张小图（压力、温度、流量各自单位），所以单图只给前两段。</summary>
        public bool ChartVisible => _kind == Kind.Temp || _kind == Kind.Heat;

        /// <summary>样品段：三张小图（两条压力 / 两条温度 / 一条流量）。</summary>
        public bool SampleChartsVisible => _kind == Kind.Sample;

        /// <summary>三段里的第几段（0 温度段 / 1 热流段 / 2 样品段），只给运行页顶部的阶段胶囊着色用。
        /// 待机（还没进任何段）返回 -1：胶囊不高亮，三段都显示「待开始」。</summary>
        public int StageIndex => _kind switch
        {
            Kind.Heat => 1,
            Kind.Sample => 2,
            Kind.Result => 2,
            Kind.None => -1,
            _ => 0
        };

        private bool _isRunning;
        /// <summary>流程是否正在跑（含收尾中）。胶囊的「进行中」只在为真时显示，待机一律「待开始」。</summary>
        public bool IsRunning { get => _isRunning; private set => Set(ref _isRunning, value); }

        /// <summary>本段曲线的单位（三个段都是温度，统一 ℃）。</summary>
        public string ChartUnit => "℃";

        /// <summary>
        /// 合格窗口（℃）：温度段 900 下限、1200 上限，图上画成两条红线。
        /// 曲线全部落在两线之间才算正常，跑出红线一眼就能看出来；热流段、样品段没有这个窗口。
        /// </summary>
        private const double BandLowC = 900.0;
        private const double BandHighC = 1200.0;

        public double? BandLow => _kind == Kind.Temp ? BandLowC : null;
        public double? BandHigh => _kind == Kind.Temp ? BandHighC : null;

        /// <summary>给 StageChartView 画线用；顺序与 Values 的颜色一一对应。</summary>
        public IReadOnlyList<StageSeries> Series
        {
            get
            {
                var names = SeriesNames(_kind);
                if (names.Length == 0 || _buf.Count != names.Length) return Array.Empty<StageSeries>();
                var list = new List<StageSeries>(names.Length);
                for (var i = 0; i < names.Length; i++)
                {
                    list.Add(new StageSeries
                    {
                        Name = names[i],
                        Brush = Palette[i % Palette.Length],
                        Points = _buf[i].ToArray()
                    });
                }
                return list;
            }
        }

        /// <summary>样品段：两张压力曲线（进口/出口）共用一根轴。</summary>
        public IReadOnlyList<StageSeries> PressureSeries
            => Pair(_sPIn, _sPOut, "进口压力", "出口压力", Palette[1], Palette[2]);

        /// <summary>样品段：两张温度曲线（进口/出口）共用一根轴。</summary>
        public IReadOnlyList<StageSeries> TempSeries
            => Pair(_sTIn, _sTOut, "进口温度", "出口温度", Palette[0], Palette[3]);

        /// <summary>样品段：流量单独一张图（单位 L/min，不能和压力/温度混轴）。</summary>
        public IReadOnlyList<StageSeries> FlowSeries => Single(_sFlow, "流量", Palette[4]);

        /// <summary>热流段：热流速率单独一张图（W）。</summary>
        public IReadOnlyList<StageSeries> HeatRateSeries => Single(_sHeatRate, "热流速率", Palette[2]);

        /// <summary>热流段：热通量单独一张图（kW/m²）。</summary>
        public IReadOnlyList<StageSeries> HeatFluxSeries => Single(_sHeatFlux, "热通量", Palette[3]);

        private static IReadOnlyList<StageSeries> Pair(List<double> a, List<double> b,
                                                       string na, string nb, Brush ba, Brush bb)
            => new[]
            {
                new StageSeries { Name = na, Brush = ba, Points = a.ToArray() },
                new StageSeries { Name = nb, Brush = bb, Points = b.ToArray() }
            };

        private static IReadOnlyList<StageSeries> Single(List<double> a, string n, Brush b)
            => new[] { new StageSeries { Name = n, Brush = b, Points = a.ToArray() } };

        private static string[] SeriesNames(Kind kind) => kind switch
        {
            Kind.Temp => new[] { "1#", "2#", "3#", "4#", "5#", "6#", "7#" },
            Kind.Heat => new[] { "进水", "出水" },
            Kind.Sample => new[] { "进水", "出水", "热电偶平均" },
            _ => Array.Empty<string>()
        };

        /// <summary>每秒一次：按流程快照决定当前是哪个阶段，换段就清空重来。</summary>
        public void ApplySnapshot(TestFlowSnapshot s)
        {
            var kind = Decide(s);
            if (kind != _kind)
            {
                if (_kind == Kind.Temp) FreezeTempMeans();
                // 从“还没进段”走到温度段时保留已有缓冲：温度段的曲线要从常温点连过来，
                // 不能等段名出现才开始记，否则开头那几十秒 20 几度就被丢掉了。
                var keepTemp = (_kind is Kind.None or Kind.Preheat) && kind == Kind.Temp;
                _kind = kind;
                PrepareBuffers(kind, keepTemp);
                if (kind == Kind.Temp) _tempSegStart = keepTemp ? _buf.Count : 0;
                OnPropertyChanged(nameof(ChartVisible));
                OnPropertyChanged(nameof(SampleChartsVisible));
                OnPropertyChanged(nameof(Series));
                OnPropertyChanged(nameof(PressureSeries));
                OnPropertyChanged(nameof(TempSeries));
                OnPropertyChanged(nameof(FlowSeries));
                OnPropertyChanged(nameof(HeatRateSeries));
                OnPropertyChanged(nameof(HeatFluxSeries));
                OnPropertyChanged(nameof(ChartUnit));
                OnPropertyChanged(nameof(BandLow));
                OnPropertyChanged(nameof(BandHigh));
                OnPropertyChanged(nameof(StageIndex));
            }

            Title = TitleOf(_kind);
            Hint = HintOf(s);
            Values = _kind == Kind.Result ? ResultValues() : CurrentValues();
            IsRunning = s.Phase == TestFlowPhase.Running || s.Phase == TestFlowPhase.Stopping;
        }

        /// <summary>
        /// 「重新开始」用：只把阶段看板回到初始（待机、曲线清空），不动数据表、不动引擎。
        /// 用户口径（2026-12-23）：仅阶段与步骤归位。
        /// </summary>
        public void ResetStage()
        {
            _kind = Kind.None;
            PrepareBuffers(Kind.None, false);
            _tempSegStart = 0;
            Title = TitleOf(Kind.None);
            Hint = "";
            Values = CurrentValues();
            IsRunning = false;
            OnPropertyChanged(nameof(ChartVisible));
            OnPropertyChanged(nameof(SampleChartsVisible));
            OnPropertyChanged(nameof(Series));
            OnPropertyChanged(nameof(PressureSeries));
            OnPropertyChanged(nameof(TempSeries));
            OnPropertyChanged(nameof(FlowSeries));
            OnPropertyChanged(nameof(HeatRateSeries));
            OnPropertyChanged(nameof(HeatFluxSeries));
            OnPropertyChanged(nameof(ChartUnit));
            OnPropertyChanged(nameof(BandLow));
            OnPropertyChanged(nameof(BandHigh));
            OnPropertyChanged(nameof(StageIndex));
        }

        private Kind Decide(TestFlowSnapshot s)
        {
            // 试验结束（正常完成 / 停机 / 故障停机）：看板改成显示结果。
            if (s.Phase is TestFlowPhase.Done or TestFlowPhase.Stopped or TestFlowPhase.FatalStop)
                return Kind.Result;

            if (s.Phase != TestFlowPhase.Running && s.Phase != TestFlowPhase.Stopping) return Kind.None;

            switch (s.Segment)
            {
                case "温度段": return Kind.Temp;
                case "热流段": return Kind.Heat;
                case "样品段": return Kind.Sample;
            }

            // 没有段名的都是中间过程（预热、定位、移动、等设备到位）：保持当前段的展示，不闪空；
            // 试验刚点开始、还没进第一段，就直接按温度段出看板 —— 一开始就有曲线。
            if (_kind is Kind.Temp or Kind.Heat or Kind.Sample) return _kind;
            return Kind.Temp;
        }

        private static string TitleOf(Kind kind) => kind switch
        {
            Kind.Temp => "温度段（七个热电偶）",
            Kind.TempDone => "温度段已结束（热电偶平均值）",
            Kind.Heat => "热流段",
            Kind.Sample => "样品段",
            Kind.Result => "试验结果",
            _ => "待机"
        };

        private string HintOf(TestFlowSnapshot s)
        {
            if (_kind == Kind.Result) return "试验已结束，按“开始试验”可重新开始";
            if (s.Phase is TestFlowPhase.Idle) return "点“开始试验”后按步骤自动推进";

            if (s.StepWaitMs > 0)
            {
                var remain = Math.Max(0, s.StepWaitMs - s.StepElapsedMs);
                var t = TimeSpan.FromMilliseconds(remain);
                return remain > 0
                    ? $"剩余 {(t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}")}"
                    : "即将结束";
            }
            return $"第 {s.Step}/{s.StepCount} 步 · {s.StepName}";
        }

        /// <summary>每秒一行：热流段/样品段吃这一行；温度段的曲线由 FeedLive 按实时值打点（与数字同源）。</summary>
        public void Sample(SampleRow r)
        {
            switch (_kind)
            {
                case Kind.Heat:
                    _lastHeatRate = r.HeatRate;
                    _lastHeatFlux = r.HeatFlux;
                    _lastWaterRate = r.WaterRate;
                    // 热流页两张图：热流速率、热通量（缺值留空不连线，跟表格口径一致）；
                    // 进水/出水仍进主缓冲，样品测试页热流段那张图照旧可用。
                    if (double.IsFinite(r.HeatRate)) _sHeatRate.Add(r.HeatRate);
                    if (double.IsFinite(r.HeatFlux)) _sHeatFlux.Add(r.HeatFlux);
                    Append(new[] { r.WaterIn, r.WaterOut });
                    Values = CurrentValues();
                    break;
                case Kind.Sample:
                    // 样品段的曲线和数字都走 FeedLive 的实时值，这里只留报告口径的三个量，避免一秒两个点。
                    _lastHeatRate = r.HeatRate;
                    _lastHeatFlux = r.HeatFlux;
                    _lastWaterRate = r.WaterRate;
                    break;
            }
            OnPropertyChanged(nameof(Series));
        }

        private static double Mean7(SampleRow r) => (r.T1 + r.T2 + r.T3 + r.T4 + r.T5 + r.T6 + r.T7) / 7.0;

        private void Append(double[] values)
        {
            for (var i = 0; i < values.Length && i < _buf.Count; i++) _buf[i].Add(values[i]);
        }

        /// <summary>
        /// 换段时重建缓冲。keep=true 时只换缓冲“长度分类”而不清数据（温度段继承预热/定位阶段的常温点）。
        /// 还没有段名的 None/Preheat 也按温度段那七路先备好，这样 Sample 才攒得下数据。
        /// </summary>
        private void PrepareBuffers(Kind kind, bool keep)
        {
            var names = SeriesNames(kind);
            if (names.Length == 0) names = SeriesNames(Kind.Temp);
            if (kind == Kind.Sample)
            {
                // 样品段用的是单独三张小图的缓冲，进段时清空重来。
                _sPIn.Clear(); _sPOut.Clear(); _sTIn.Clear(); _sTOut.Clear(); _sFlow.Clear();
            }
            if (keep && _buf.Count == names.Length) return;
            _buf.Clear();
            foreach (var _ in names) _buf.Add(new List<double>());
        }

        /// <summary>温度段结束：把七路各自整段的均值算出来，之后只显示这七个数字。</summary>
        private void FreezeTempMeans()
        {
            _tempMeans = new double[_buf.Count];
            for (var i = 0; i < _buf.Count; i++)
            {
                var list = _buf[i];
                // 平均值按“温度段内”算：定位/预热阶段攒下的常温点只画进曲线，不参与均值。
                var from = Math.Min(_tempSegStart, list.Count);
                _tempMeans[i] = list.Count - from <= 0 ? double.NaN : list.Skip(from).Average();
            }
        }

        /// <summary>试验结束后的结果：七路热电偶平均值 + 水流量/热流速率/热通量（取数同报告口径）。</summary>
        private IReadOnlyList<StageValue> ResultValues()
        {
            List<StageValue> list = new();
            for (var i = 0; i < 7; i++)
            {
                var v = i < _tempMeans.Length ? _tempMeans[i] : double.NaN;
                list.Add(new StageValue
                {
                    Label = $"{i + 1}# 平均",
                    Text = double.IsFinite(v) ? v.ToString("F1", CultureInfo.InvariantCulture) : "--",
                    Brush = Palette[i % Palette.Length]
                });
            }
            list.Add(Chip("水流量", _lastWaterRate, "F2", Palette[4], "L/min"));
            list.Add(Chip("热流速率", _lastHeatRate, "F2", Palette[2], "W"));
            list.Add(Chip("热通量", _lastHeatFlux, "F2", Palette[3], "kW/m2"));
            return list;
        }

        private IReadOnlyList<StageValue> TempMeanValues()
        {
            var list = new List<StageValue>(7);
            for (var i = 0; i < 7; i++)
            {
                var v = i < _tempMeans.Length ? _tempMeans[i] : double.NaN;
                list.Add(new StageValue
                {
                    Label = $"{i + 1}# 平均",
                    Text = double.IsFinite(v) ? v.ToString("F1", CultureInfo.InvariantCulture) : "--",
                    Brush = Palette[i % Palette.Length]
                });
            }
            return list;
        }

        /// <summary>
        /// 喂一路现场实时值（T1~T7，每秒一次）。看板顶部的数字用这个，不是试验记录：
        /// 试验没开始、还在定位、在预热，数字也照样显示现场温度。
        /// </summary>
        /// <summary>
        /// 喂一路现场实时值（T1~T7 热电偶，以及样品段用的进口/出口压力、进口/出口温度、流量），每秒一次。
        /// 看板顶部的数字和曲线都用这一份值：数字在跳，曲线就跟着动，一点不差。
        /// </summary>
        public void FeedLive(bool plcOk, double t1, double t2, double t3, double t4, double t5, double t6, double t7,
                             double pIn = double.NaN, double pOut = double.NaN, double tIn = double.NaN,
                             double tOut = double.NaN, double flow = double.NaN)
        {
            _liveOk = plcOk;
            _live[0] = t1; _live[1] = t2; _live[2] = t3; _live[3] = t4;
            _live[4] = t5; _live[5] = t6; _live[6] = t7;
            _livePIn = pIn; _livePOut = pOut; _liveTIn = tIn; _liveTOut = tOut; _liveFlow = flow;

            if (_kind is Kind.None or Kind.Preheat or Kind.Temp) Append(_live);
            else if (_kind == Kind.Sample)
            {
                // 样品段三张小图：点和上面的数字同一个值。
                _sPIn.Add(pIn); _sPOut.Add(pOut);
                _sTIn.Add(tIn); _sTOut.Add(tOut);
                _sFlow.Add(flow);
                OnPropertyChanged(nameof(PressureSeries));
                OnPropertyChanged(nameof(TempSeries));
                OnPropertyChanged(nameof(FlowSeries));
                OnPropertyChanged(nameof(HeatRateSeries));
                OnPropertyChanged(nameof(HeatFluxSeries));
            }
            Values = CurrentValues();
        }

        /// <summary>
        /// 待机（还没点开始）时读数卡显示哪一段的项。样品页/温度段流程用默认 Temp（七路热电偶），
        /// 热流校准页设成 Heat：待机就显示水温 / 热流那几项，不显示跟自己无关的热电偶。
        /// </summary>
        public Kind IdleKind { get; init; } = Kind.Temp;

        /// <summary>本段的当前值（实时值优先；还没有实时值才退回缓冲最后一个点）。</summary>
        private IReadOnlyList<StageValue> CurrentValues()
        {
            List<StageValue> list = new();
            switch (_kind)
            {
                case Kind.None:
                    switch (IdleKind)
                    {
                        case Kind.Heat: list.AddRange(HeatValues()); break;
                        case Kind.Sample: list.AddRange(SampleValues()); break;
                        default:
                            for (var i = 0; i < 7; i++)
                                list.Add(Chip($"{i + 1}#", LiveOrLast(i), "F1", Palette[i % Palette.Length]));
                            break;
                    }
                    break;

                case Kind.Preheat:
                case Kind.Temp:
                    for (var i = 0; i < 7; i++)
                        list.Add(Chip($"{i + 1}#", LiveOrLast(i), "F1", Palette[i % Palette.Length]));
                    break;

                case Kind.Heat:
                    list.AddRange(HeatValues());
                    break;

                case Kind.Sample:
                    list.AddRange(SampleValues());
                    break;
            }
            return list;
        }

        private List<StageValue> HeatValues() => new()
        {
            Chip("进水", Last(0), "F1", Palette[0]),
            Chip("出水", Last(1), "F1", Palette[1]),
            Chip("热流速率", _lastHeatRate, "F2", Palette[2], "W"),
            Chip("热通量", _lastHeatFlux, "F2", Palette[3], "kW/m2"),
            Chip("水流量", _lastWaterRate, "F1", Palette[4], "L/min")
        };

        private List<StageValue> SampleValues() => new()
        {
            // 样品段五个实时值（油路进出口压力/温度 + 流量），与那三张小图一一对应。
            Chip("进口压力", _livePIn, "F2", Palette[1], "bar"),
            Chip("出口压力", _livePOut, "F2", Palette[2], "bar"),
            Chip("进口温度", _liveTIn, "F1", Palette[0]),
            Chip("出口温度", _liveTOut, "F1", Palette[3]),
            Chip("流量", _liveFlow, "F2", Palette[4], "L/min")
        };

        private double _lastHeatRate = double.NaN, _lastHeatFlux = double.NaN, _lastWaterRate = double.NaN;

        // 现场实时值（T1~T7）与是否有效；看板数字优先用它，没有才退回缓冲最后一个点。
        private readonly double[] _live = new double[7];
        private bool _liveOk;

        private double LiveOrLast(int i)
        {
            if (_liveOk) return _live[i];
            return Last(i);
        }

        private StageValue Chip(string label, double v, string fmt, Brush brush, string unit = "℃") => new()
        {
            Label = label,
            Text = double.IsFinite(v) ? v.ToString(fmt, CultureInfo.InvariantCulture) : "--",
            Unit = unit,
            Brush = brush
        };

        private double Last(int index)
            => index < _buf.Count && _buf[index].Count > 0 ? _buf[index][^1] : double.NaN;
    }
}
