// =============================================================================
// StageBoardViewModel：样品测试页的“阶段看板”（取代原来的实时数据表）
//
// 一个阶段只显示这一阶段自己的量：
//   预热      —— 只有倒计时，没有任何曲线和数值（预热段本来不记录数据）
//   温度段    —— 七个热电偶：七条曲线 + 七个当前值
//   温度段结束—— 只留七个热电偶的平均值（数字），曲线不再画
//   热流段    —— 热流速率（W）/ 热通量（kW/m²）两张小图，各一根 Y 轴 + 水流量等当前值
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
    /// <summary>
    /// 看板上的一个当前值：颜色圆点 + 名称 + 数值（颜色与同一条曲线一致）。
    /// 集合实例在换段时才重建，平时每秒只改 Text —— 这样 ItemsControl 不会每秒重建一遍子控件。
    /// </summary>
    public sealed class StageValue : System.ComponentModel.INotifyPropertyChanged
    {
        private static readonly System.ComponentModel.PropertyChangedEventArgs TextChanged =
            new(nameof(Text));

        public string Label { get; init; } = "";
        public string Unit { get; init; } = "℃";
        public Brush Brush { get; init; } = Brushes.Gray;

        private string _text = "";
        public string Text
        {
            get => _text;
            set
            {
                if (_text == value) return;
                _text = value;
                PropertyChanged?.Invoke(this, TextChanged);
            }
        }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    }

    /// <summary>一条曲线：名称 + 颜色 + 逐秒的点（第 0 点就是本段第 1 秒）。
    /// Points 直接引用缓冲列表，不再每次 ToArray 拷贝一份（每秒拉一次，点越多拷越多）。</summary>
    public sealed class StageSeries
    {
        public string Name { get; init; } = "";
        public Brush Brush { get; init; } = Brushes.Gray;
        public IReadOnlyList<double> Points { get; init; } = Array.Empty<double>();
    }

    public sealed class StageBoardViewModel : NotifyVm
    {
        public enum Kind { None, Preheat, Temp, Heat, Sample, Result }

        /// <summary>七个热电偶要七种颜色：取 Ui.Chart.Series* 令牌（深浅两套主题各一份），
        /// 顺序就是 1#~7# 蓝 / 绿 / 红 / 橙 / 紫 / 青 / 灰，与原型 TC_COLORS 一一对应。
        /// 改色只改 Themes\Tokens.Ui.Light/Dark.xaml。</summary>
        private static readonly Brush[] Palette = BuildPalette();

        private static Brush[] BuildPalette()
        {
            var keys = new[]
            {
                "Ui.Chart.Series1", "Ui.Chart.Series2", "Ui.Chart.Series3", "Ui.Chart.Series4",
                "Ui.Chart.Series5", "Ui.Chart.Series6", "Ui.Chart.Series7",
            };
            var arr = new Brush[keys.Length];
            for (var i = 0; i < keys.Length; i++) arr[i] = Hmi.Themes.ThemeBrushes.Get(keys[i], Brushes.Gray);
            return arr;
        }

        /// <summary>第 index 条曲线该用什么颜色（结果页贴报告曲线时也用这一套，别另起一份色）。</summary>
        internal static Brush SeriesBrush(int index) => Palette[index % Palette.Length];

        private Kind _kind = Kind.None;
        private readonly List<List<double>> _buf = new();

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

        private string _title = Localization.Lang.Translate("待机");
        public string Title { get => _title; private set => Set(ref _title, value); }

        private string _hint = "";
        public string Hint { get => _hint; private set => Set(ref _hint, value); }

        // 看板数值：布局（哪几个项、什么名字/单位/颜色）换段时才重建；每秒只跑 _fillValues 改 Text。
        private List<StageValue> _values = new();
        public IReadOnlyList<StageValue> Values => _values;
        private Action _fillValues = static () => { };

        /// <summary>温度段用单张曲线（七路热电偶同一单位 ℃）；热流段改成两张小图，样品段改成三张小图。</summary>
        public bool ChartVisible => _kind == Kind.Temp;

        /// <summary>热流段：热流速率（W）与热通量（kW/m²）单位不同，左右各一张图，不混一根轴（2026-12-25 用户口径）。</summary>
        public bool HeatChartsVisible => _kind == Kind.Heat;

        /// <summary>样品段：三张小图（两条压力 / 两条温度 / 一条流量）。</summary>
        public bool SampleChartsVisible => _kind == Kind.Sample;

        /// <summary>第几段（0 起，按步号区间算；-1 = 还没进段）。</summary>
        public int StageIndex => _planIndex;

        private int _planIndex = -1;

        /// <summary>阶段胶囊的一段（运行页顶部那条 5 个胶囊用这个渲染，不再在 XAML 里写死三段）。</summary>
        public sealed class StagePill
        {
            public string No { get; init; } = "";
            public string Title { get; init; } = "";
            /// <summary>待开始 / 进行中 / 已完成。</summary>
            public string State { get; init; } = "待开始";
            /// <summary>后面还有段才画分隔箭头。</summary>
            public bool Arrow { get; init; }
        }

        // 系统 5 段：温度段 / 热流段 / 样品段 / 回热流段 / 回温度段（与 FlowDefinitions 的 MAIN 段一一对应）。
        private static readonly string[] PillTitles = { "温度段", "热流段", "样品段", "回热流段", "回温度段" };

        private List<StagePill> _stages = BuildPills(-1, false, false, false);
        /// <summary>上一拍每段的状态；每秒先比这 5 个字符串，没变就一个对象都不建。</summary>
        private readonly string?[] _pillState = new string?[PillTitles.Length];
        /// <summary>上一次建胶囊用的语言：切了就强制重画一次，否则每秒比较的还是同一串中文键，永远不刷新。</summary>
        private bool _pillsEnglish = Localization.Lang.IsEnglish;

        /// <summary>胶囊列表：当前段「进行中」，前面的「已完成」，后面的「待开始」；
        /// 正常跑完全「已完成」，中途停止 / 故障停机则当前段标「已停止」，后面的段不亮。</summary>
        public IReadOnlyList<StagePill> Stages => _stages;

        private static List<StagePill> BuildPills(int index, bool running, bool allDone, bool halted)
        {
            var list = new List<StagePill>(PillTitles.Length);
            for (var i = 0; i < PillTitles.Length; i++)
                list.Add(new StagePill
                {
                    No = (i + 1).ToString(),
                    // 标题和状态词都按当前语言取：段名本身还是中文键（FlowDefinitions 按中文段名配对），只在显示时翻。
                    Title = Localization.Lang.Translate(PillTitles[i]),
                    State = Localization.Lang.Translate(PillStateOf(i, index, running, allDone, halted)),
                    Arrow = i < PillTitles.Length - 1
                });
            return list;
        }

        private static string PillStateOf(int i, int index, bool running, bool allDone, bool halted)
            => allDone || i < index ? "已完成"
                : i == index ? (halted ? "已停止" : running ? "进行中" : "待开始")
                : "待开始";

        /// <summary>状态没变就直接返回：这条路每秒被调一次，不能每次都 new 一串胶囊对象。</summary>
        private void RefreshStages(bool allDone, bool halted)
        {
            // 语言切了：把上一拍状态清空，逼这一拍重建胶囊（标题/状态词换语言）；
            // 看板数值那几格的标签也是这里拼的，一并按当前段重建布局。
            if (_pillsEnglish != Localization.Lang.IsEnglish)
            {
                _pillsEnglish = Localization.Lang.IsEnglish;
                Array.Clear(_pillState, 0, _pillState.Length);
                SetLayout(_kind);
            }
            var changed = _stages.Count != PillTitles.Length;
            for (var i = 0; i < PillTitles.Length; i++)
            {
                var state = PillStateOf(i, _planIndex, _isRunning, allDone, halted);
                if (_pillState[i] == state) continue;
                _pillState[i] = state;
                changed = true;
            }
            if (!changed) return;
            _stages = BuildPills(_planIndex, _isRunning, allDone, halted);
            OnPropertyChanged(nameof(Stages));
        }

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
                        Points = _buf[i]
                    });
                }
                return list;
            }
        }

        /// <summary>样品段：两张压力曲线（进口/出口）共用一根轴。</summary>
        public IReadOnlyList<StageSeries> PressureSeries
            => Pair(_sPIn, _sPOut, "进口压力", "出口压力", Palette[0], Palette[1]);

        /// <summary>样品段：两张温度曲线（进口/出口）共用一根轴。</summary>
        public IReadOnlyList<StageSeries> TempSeries
            => Pair(_sTIn, _sTOut, "进口温度", "出口温度", Palette[2], Palette[3]);

        /// <summary>样品段：流量单独一张图（单位 L/min，不能和压力/温度混轴）。</summary>
        public IReadOnlyList<StageSeries> FlowSeries => Single(_sFlow, "流量", Palette[4]);

        /// <summary>热流段：热流速率单独一张图（W）。</summary>
        public IReadOnlyList<StageSeries> HeatRateSeries => Single(_sHeatRate, "热流速率", Palette[3]);

        /// <summary>热流段：热通量单独一张图（kW/m²）。</summary>
        public IReadOnlyList<StageSeries> HeatFluxSeries => Single(_sHeatFlux, "热通量", Palette[4]);

        private static IReadOnlyList<StageSeries> Pair(List<double> a, List<double> b,
                                                       string na, string nb, Brush ba, Brush bb)
            => new[]
            {
                new StageSeries { Name = na, Brush = ba, Points = a },
                new StageSeries { Name = nb, Brush = bb, Points = b }
            };

        private static IReadOnlyList<StageSeries> Single(List<double> a, string n, Brush b)
            => new[] { new StageSeries { Name = n, Brush = b, Points = a } };

        private static readonly string[] TempNames = { "1#", "2#", "3#", "4#", "5#", "6#", "7#" };
        private static readonly string[] SampleNames = { "进水", "出水", "热电偶平均" };

        private static string[] SeriesNames(Kind kind) => kind switch
        {
            Kind.Temp => TempNames,
            Kind.Sample => SampleNames,
            _ => Array.Empty<string>()
        };

        /// <summary>换段/换类型后统一通知一遍：哪几块图可见、各条曲线、单位与合格窗口都重取。</summary>
        private void RefreshCurves()
        {
            OnPropertyChanged(nameof(ChartVisible));
            OnPropertyChanged(nameof(HeatChartsVisible));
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
            SetLayout(_kind);
        }

        /// <summary>每秒一次：按流程快照决定当前是哪个阶段，换段就清空重来。</summary>
        public void ApplySnapshot(TestFlowSnapshot s)
        {
            var kind = Decide(s);

            // 段号按“步号区间”算：5 段一路往后走，胶囊跟着段号亮，不再有“回退”问题。
            var done = s.Phase is TestFlowPhase.Done;                    // 只有正常跑完才五段全绿
            var halted = s.Phase is TestFlowPhase.Stopped or TestFlowPhase.FatalStop;
            // 停止后引擎不再给 PlanIndex（只有 Running/Stopping 才带段号），回落到停下来之前那一段，
            // 这样停下时是“走到哪段停在哪段”，而不是整排灰掉。
            var planIdx = done ? PillTitles.Length - 1 : s.PlanIndex;
            // 停止时引擎不再给段号：段号原地不动（就是停在那一拍之前那一段），不回退、不清空。
            if (planIdx < 0) planIdx = _planIndex;
            var segChanged = planIdx >= 0 && _planIndex >= 0 && planIdx != _planIndex;

            if (kind != _kind)
            {
                Settle(_kind);
                // 从“还没进段”走到温度段时保留已有缓冲：温度段的曲线要从常温点连过来，
                // 不能等段名出现才开始记，否则开头那几十秒 20 几度就被丢掉了。
                var keepTemp = (_kind is Kind.None or Kind.Preheat) && kind == Kind.Temp;
                _kind = kind;
                PrepareBuffers(kind, keepTemp);
                RefreshCurves();
            }
            else if (segChanged && _kind is Kind.Temp or Kind.Heat or Kind.Sample)
            {
                // 同类型相邻段（热流段 → 回热流段）：同类段已经结算过，这里只清本段曲线，不动结算值。
                Settle(_kind);
                PrepareBuffers(_kind, false);
                RefreshCurves();
            }
            else
            {
                _fillValues();
            }

            if (planIdx != _planIndex)
            {
                _planIndex = planIdx;
                OnPropertyChanged(nameof(StageIndex));
            }

            Title = TitleOf(_kind);
            Hint = HintOf(s);
            IsRunning = s.Phase == TestFlowPhase.Running || s.Phase == TestFlowPhase.Stopping;
            RefreshStages(done, halted);
        }

        /// <summary>
        /// 「重新开始」用：只把阶段看板回到初始（待机、曲线清空），不动数据表、不动引擎。
        /// 用户口径（2026-12-23）：仅阶段与步骤归位。
        /// </summary>
        public void ResetStage()
        {
            _kind = Kind.None;
            _planIndex = -1;
            PrepareBuffers(Kind.None, false);
            // 上一轮的痕迹全清：结算过的段、结算值、实时值缓存；不清的话「重新开始」后结果区先显示上一轮的数。
            Array.Clear(_settled);
            _final[FinalWater] = _final[FinalRate] = _final[FinalFlux] = double.NaN;
            _lastHeatRate = _lastHeatFlux = _lastWaterRate = double.NaN;
            _lastWaterIn = _lastWaterOut = double.NaN;
            _livePIn = _livePOut = _liveTIn = _liveTOut = _liveFlow = double.NaN;
            _liveOk = false;
            Array.Clear(_live);
            Title = TitleOf(Kind.None);
            Hint = "";
            IsRunning = false;
            RefreshStages(false, false);
            RefreshCurves();
            OnPropertyChanged(nameof(StageIndex));
        }

        private Kind Decide(TestFlowSnapshot s)
        {
            // 试验结束（正常完成 / 停机 / 故障停机）：看板改成显示结果。
            if (s.Phase is TestFlowPhase.Done or TestFlowPhase.Stopped or TestFlowPhase.FatalStop)
                return Kind.Result;

            if (s.Phase != TestFlowPhase.Running && s.Phase != TestFlowPhase.Stopping) return Kind.None;

            // 看板按“这一步落在哪一段”的类型走（5 段：温度 / 热流 / 样品 / 回热流 / 回温度，
            // 每段自带 BoardKind），从本段第一步就成立，不用等燃烧步（用户口径 2026-12-25）。
            switch (s.PlanKind)
            {
                case "Temp": return Kind.Temp;
                case "Heat": return Kind.Heat;
                case "Sample": return Kind.Sample;
            }

            // 没分段 / 步号越界时，回落到流程循环自己标的段名。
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

        private static string TitleOf(Kind kind) => Localization.Lang.Translate(kind switch
        {
            Kind.Temp => "温度段（七个热电偶）",
            Kind.Heat => "热流段",
            Kind.Sample => "样品段",
            Kind.Result => "试验结果",
            _ => "待机"
        });

        private string HintOf(TestFlowSnapshot s)
        {
            var en = Localization.Lang.IsEnglish;
            if (_kind == Kind.Result)
                return en ? "Test finished — click “Start test” to run again" : "试验已结束，按“开始试验”可重新开始";
            if (s.Phase is TestFlowPhase.Idle)
                return en ? "Click “Start test”, then the flow advances step by step" : "点“开始试验”后按步骤自动推进";

            if (s.StepWaitMs > 0)
            {
                var remain = Math.Max(0, s.StepWaitMs - s.StepElapsedMs);
                var t = TimeSpan.FromMilliseconds(remain);
                var clock = t.TotalHours >= 1
                    ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}"
                    : $"{t.Minutes:00}:{t.Seconds:00}";
                return remain > 0
                    ? (en ? $"Left {clock}" : $"剩余 {clock}")
                    : (en ? "Ending soon" : "即将结束");
            }
            return en
                ? $"Step {s.Step}/{s.StepCount} · {Localization.Lang.Translate(s.StepName)}"
                : $"第 {s.Step}/{s.StepCount} 步 · {s.StepName}";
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
                    _lastWaterIn = r.WaterIn;
                    _lastWaterOut = r.WaterOut;
                    // 热流段两张图：热流速率、热通量（缺值留空不连线，跟表格口径一致）。
                    if (double.IsFinite(r.HeatRate)) _sHeatRate.Add(r.HeatRate);
                    if (double.IsFinite(r.HeatFlux)) _sHeatFlux.Add(r.HeatFlux);
                    _fillValues();
                    break;
                case Kind.Sample:
                    // 样品段的曲线和数字都走 FeedLive 的实时值，这里只留报告口径的三个量，避免一秒两个点。
                    _lastHeatRate = r.HeatRate;
                    _lastHeatFlux = r.HeatFlux;
                    _lastWaterRate = r.WaterRate;
                    _lastWaterIn = r.WaterIn;
                    _lastWaterOut = r.WaterOut;
                    break;
            }
        }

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
            // 热流段两张小图是这个段自己的：热流段 → 回热流段换段时必须清，
            // 否则两条线跨段、跨轮一直往后接（2026-12-25 修复）。
            _sHeatRate.Clear();
            _sHeatFlux.Clear();
            if (kind == Kind.Sample)
            {
                // 样品段用的是单独三张小图的缓冲，进段时清空重来。
                _sPIn.Clear(); _sPOut.Clear(); _sTIn.Clear(); _sTOut.Clear(); _sFlow.Clear();
            }
            if (keep && _buf.Count == names.Length) return;
            _buf.Clear();
            foreach (var _ in names) _buf.Add(new List<double>());
        }

        /// <summary>
        /// 段结束结算一次（进下一段时调）：热流段 / 样品段定格热流速率、热通量、水流量。
        /// 七个热电偶平均不在这里算——那是 AverageViewModel 的口径（温度段满 120 秒才出、只结算一次），
        /// 结果看板直接读它，别再算第二遍（2026-12-25 用户口径：120 秒后有数据才结算）。
        /// 同类段只结算第一次——回热流段进来时已经结算过，直接跳过，不覆盖结果看板。
        /// </summary>
        private void Settle(Kind kind)
        {
            if (kind is not (Kind.Heat or Kind.Sample)) return;
            var i = (int)kind;
            if (_settled[i]) return;
            _settled[i] = true;

            // 只记事到的数：本段没采到值就保留前一次结算的数，别把结果看板刷成 “--”。
            if (double.IsFinite(_lastWaterRate)) _final[FinalWater] = _lastWaterRate;
            if (double.IsFinite(_lastHeatRate)) _final[FinalRate] = _lastHeatRate;
            if (double.IsFinite(_lastHeatFlux)) _final[FinalFlux] = _lastHeatFlux;
        }

        /// <summary>换段时重建看板数值的布局：哪几项、名称、单位、颜色；之后每秒只改 Text。</summary>
        private void SetLayout(Kind kind)
        {
            // 待机时按页面自己的 IdleKind 决定显示哪一组（热流校准页待机就显示水温/热流，不显示热电偶）。
            if (kind == Kind.None && IdleKind != Kind.Temp)
                kind = IdleKind == Kind.Sample ? Kind.Sample : Kind.Heat;

            switch (kind)
            {
                case Kind.Result:
                    _values = new List<StageValue>(10);
                    for (var i = 0; i < 7; i++)
                        _values.Add(new StageValue { Label = AvgLabel(i), Brush = Palette[i % Palette.Length] });
                    _values.Add(new StageValue { Label = Localization.Lang.Translate("水流量"), Unit = "L/min", Brush = Palette[6] });
                    _values.Add(new StageValue { Label = Localization.Lang.Translate("热流速率"), Unit = "W", Brush = Palette[3] });
                    _values.Add(new StageValue { Label = Localization.Lang.Translate("热通量"), Unit = "kW/m2", Brush = Palette[4] });
                    _fillValues = FillResult;
                    break;

                case Kind.Heat:
                    _values = new List<StageValue>(5)
                    {
                        new() { Label = Localization.Lang.Translate("进水"), Brush = Palette[0] },
                        new() { Label = Localization.Lang.Translate("出水"), Brush = Palette[2] },
                        new() { Label = Localization.Lang.Translate("热流速率"), Unit = "W", Brush = Palette[3] },
                        new() { Label = Localization.Lang.Translate("热通量"), Unit = "kW/m2", Brush = Palette[4] },
                        new() { Label = Localization.Lang.Translate("水流量"), Unit = "L/min", Brush = Palette[6] }
                    };
                    _fillValues = FillHeat;
                    break;

                case Kind.Sample:
                    _values = new List<StageValue>(5)
                    {
                        new() { Label = Localization.Lang.Translate("进口压力"), Unit = "bar", Brush = Palette[0] },
                        new() { Label = Localization.Lang.Translate("出口压力"), Unit = "bar", Brush = Palette[1] },
                        new() { Label = Localization.Lang.Translate("进口温度"), Brush = Palette[2] },
                        new() { Label = Localization.Lang.Translate("出口温度"), Brush = Palette[3] },
                        new() { Label = Localization.Lang.Translate("流量"), Unit = "L/min", Brush = Palette[4] }
                    };
                    _fillValues = FillSample;
                    break;

                default:
                    _values = new List<StageValue>(7);
                    for (var i = 0; i < 7; i++)
                        _values.Add(new StageValue { Label = $"{i + 1}#", Brush = Palette[i % Palette.Length] });
                    _fillValues = FillTemps;
                    break;
            }

            OnPropertyChanged(nameof(Values));
            _fillValues();
        }

        /// <summary>热电偶平均值那几格的标签：中文「1# 平均」，英文「1# avg」（编号本身不翻）。</summary>
        private static string AvgLabel(int i)
            => Localization.Lang.IsEnglish ? $"{i + 1}# avg" : $"{i + 1}# 平均";

        private void FillTemps()
        {
            for (var i = 0; i < _values.Count && i < 7; i++)
                SetText(_values[i], LiveOrLast(i), "F1");
        }

        private void FillHeat()
        {
            if (_values.Count < 5) return;
            SetText(_values[0], _lastWaterIn, "F1");
            SetText(_values[1], _lastWaterOut, "F1");
            SetText(_values[2], _lastHeatRate, "F2");
            SetText(_values[3], _lastHeatFlux, "F2");
            SetText(_values[4], _lastWaterRate, "F1");
        }

        private void FillSample()
        {
            if (_values.Count < 5) return;
            SetText(_values[0], _livePIn, "F2");
            SetText(_values[1], _livePOut, "F2");
            SetText(_values[2], _liveTIn, "F1");
            SetText(_values[3], _liveTOut, "F1");
            SetText(_values[4], _liveFlow, "F2");
        }

        private void FillResult()
        {
            // 七个热电偶平均直接读 AverageViewModel 的定版值（温度段满 120 秒才出、只结算一次），
            // 看板不再自己攒一份，口径只有一处。
            var means = Avg?.Averages;
            for (var i = 0; i < 7 && i < _values.Count; i++)
                SetText(_values[i], means is not null && i < means.Length ? means[i] : double.NaN, "F1");
            if (_values.Count < 10) return;
            SetText(_values[7], _final[FinalWater], "F2");
            SetText(_values[8], _final[FinalRate], "F2");
            SetText(_values[9], _final[FinalFlux], "F2");
        }

        private static void SetText(StageValue item, double value, string fmt)
            => item.Text = double.IsFinite(value) ? value.ToString(fmt, CultureInfo.InvariantCulture) : "--";

        /// <summary>
        /// 喂整帧现场实时值（LiveFrame：PLC 状态 + T1~T7 热电偶 + 样品段进出口压力/温度、流量），每秒一次。
        /// 看板顶部的数字和曲线都用这一份值：数字在跳，曲线就跟着动，一点不差。
        /// </summary>
        public void FeedLive(LiveFrame f)
        {
            var t = f.Temps;
            _liveOk = f.PlcOk;
            _live[0] = t.T1; _live[1] = t.T2; _live[2] = t.T3; _live[3] = t.T4;
            _live[4] = t.T5; _live[5] = t.T6; _live[6] = t.T7;
            _livePIn = f.PIn; _livePOut = f.POut; _liveTIn = f.TIn; _liveTOut = f.TOut; _liveFlow = f.Flow;

            if (_kind is Kind.None or Kind.Preheat or Kind.Temp) Append(_live);
            else if (_kind == Kind.Sample)
            {
                // 样品段三张小图：点和上面的数字同一个值。
                _sPIn.Add(f.PIn); _sPOut.Add(f.POut);
                _sTIn.Add(f.TIn); _sTOut.Add(f.TOut);
                _sFlow.Add(f.Flow);
                OnPropertyChanged(nameof(PressureSeries));
                OnPropertyChanged(nameof(TempSeries));
                OnPropertyChanged(nameof(FlowSeries));
            }
            _fillValues();
        }

        /// <summary>
        /// 待机（还没点开始）时读数卡显示哪一段的项。样品页/温度段流程用默认 Temp（七路热电偶），
        /// 热流校准页设成 Heat：待机就显示水温 / 热流那几项，不显示跟自己无关的热电偶。
        /// </summary>
        public Kind IdleKind { get; init; } = Kind.Temp;

        /// <summary>热电偶平均值的口径唯一来源（温度段满 120 秒才出，只结算一次）。结果看板读它。</summary>
        public AverageViewModel? Avg { get; init; }

        private double _lastHeatRate = double.NaN, _lastHeatFlux = double.NaN, _lastWaterRate = double.NaN;
        // 热流段读数卡上的“进水 / 出水”：这两路只有流程行里有（SampleRow.WaterIn/WaterOut），
        // 热电偶缓冲里没有，之前拿 Last(0)/Last(1) 去取，永远是 --（2026-12-25 修复）。
        private double _lastWaterIn = double.NaN, _lastWaterOut = double.NaN;
        /// <summary>
        /// 热流段 / 样品段是否已经结算过。5 段里“回热流段”与热流段同类，回段进来时已结算过就直接跳过，
        /// 不覆盖结果看板（2026-12-25 用户口径：回段只实时显示，不保留数据）。
        /// </summary>
        private readonly bool[] _settled = new bool[6];

        /// <summary>结算后给结果看板用的三个量：水流量、热流速率、热通量（样品段末值为准，没跑样品段就用热流段的）。</summary>
        private readonly double[] _final = { double.NaN, double.NaN, double.NaN };
        private const int FinalWater = 0, FinalRate = 1, FinalFlux = 2;

        // 现场实时值（T1~T7）与是否有效；看板数字优先用它，没有才退回缓冲最后一个点。
        private readonly double[] _live = new double[7];
        private bool _liveOk;

        private double LiveOrLast(int i)
        {
            if (_liveOk) return _live[i];
            return Last(i);
        }

        private double Last(int index)
            => index < _buf.Count && _buf[index].Count > 0 ? _buf[index][^1] : double.NaN;
    }
}
