// =============================================================================
// PageResult：结果页（按试验实例取数，2026-12-24 批 6-3）
//   口径（用户 2026-12-23 / 2026-12-24 定）：
//     - 全部只读，不改任何业务值，也不重算报告口径（报告里的数字仍由 ReportService 生成）；
//     - 有 run= 参数就按那条实例取数（run.json 元信息 + raw.json 过程数据），
//       没有就退回「进行中 / 最近一条」；
//     - 过程数据按段分块（raw.json 的 segments），原始数据区按段分块显示；
//       曲线按段取（用户 2026-12-30 口径）：温度段七路热电偶取燃烧满 120 秒之后的行、
//       热流段热流速率/热通量取整段、样品段进出口水温/流体压力/流量取整段；
//       回热流段与回温度段只存档，结果页不画；KPI 仍按报告口径（样品段）。
//     - 试验信息取这条实例自己的 basic 快照，边界条件仍读 IniSetting.ini 的当前值；
//     - 原始数据就在本页看（首屏 200 行 + 「加载更多」），需要时再导出 xlsx。
// =============================================================================
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WpfAppUI.Control;
using WpfAppUI.Services;
using WpfAppUI.Model;

namespace WpfAppUI.Pages
{
    public partial class PageResult : Page
    {
        private string _item = "hose";
        private string _runId = "";
        private TestRunModel? _run;
        private ExpHeadService? _head;

        /// <summary>
        /// 曲线与 KPI 用的那批行：报告口径（样品段）。没有样品段（提前停在那几段）才退回最后一段有数据的行。
        /// 进页面读一次盘，之后曲线、KPI、导出都用这一份。
        /// </summary>
        private IReadOnlyList<SampleRowModel> _rowsAll = Array.Empty<SampleRowModel>();

        /// <summary>本实例的全部段（段行数/燃烧秒看这里，导出一份数据表也用它）。</summary>
        private List<RunService.RawSegment> _segs = new();

        /// <summary>本实例按段拼好的行序列（分段表用，段与段不混）。</summary>
        private readonly List<SampleRowModel> _display = new();

        /// <summary>结果页曲线的线组：温度段 / 热流段（速率、通量）/ 样品段（水温、压力、流量），只在 Fill 里生成一次。</summary>
        private IReadOnlyList<StageSeries> _curveTemp = Array.Empty<StageSeries>();
        private IReadOnlyList<StageSeries> _curveHeat = Array.Empty<StageSeries>();
        private IReadOnlyList<StageSeries> _curveFlux = Array.Empty<StageSeries>();
        private IReadOnlyList<StageSeries> _curveSampleTemp = Array.Empty<StageSeries>();
        private IReadOnlyList<StageSeries> _curvePressure = Array.Empty<StageSeries>();
        private IReadOnlyList<StageSeries> _curveFlow = Array.Empty<StageSeries>();

        /// <summary>
        /// 三段各自的取数行（用户 2026-12-30 口径）：
        /// 温度段只取「燃烧满 120 秒之后」的行（这一段只有七路热电偶）；
        /// 热流段取整段（热流速率 / 热通量）；样品段取整段（进出口水温 / 流体压力 / 流量）。
        /// 回热流段、回温度段只存档，结果页不画。
        /// </summary>
        private List<SampleRowModel> _tempSegmentRows = new();
        private List<SampleRowModel> _heatSegmentRows = new();
        private List<SampleRowModel> _sampleSegmentRows = new();

        /// <summary>报告是异步生成的：进页面时还没落盘就每 2 秒刷一次文件区，直到出现或超时。</summary>
        private DispatcherTimer? _fileWatch;
        private int _fileWatchTicks;

        /// <summary>第 i 路热电偶这一行的值（0..6，与 Thermocouples 的下标一致）；越界给 NaN。</summary>
        private static double TcOf(SampleRowModel r, int i) => i switch
        {
            0 => r.T1, 1 => r.T2, 2 => r.T3, 3 => r.T4, 4 => r.T5, 5 => r.T6, 6 => r.T7,
            _ => double.NaN
        };

        /// <summary>文件区的一行：文件名、类别、时间、绝对路径。</summary>
        public sealed class ResultFile
        {
            public string Name { get; init; } = "";
            public string Kind { get; init; } = "";
            public string Time { get; init; } = "";
            public string Path { get; init; } = "";
        }

        private readonly System.Collections.ObjectModel.ObservableCollection<ResultFile> _files = new();

        public PageResult()
        {
            InitializeComponent();
            FileList.ItemsSource = _files;
            // 曲线是一次性位图：数据没变就不重画，窗口尺寸变化交给 Image 自己缩放，不挂 SizeChanged。
            Loaded += (_, _) =>
            {
                var it = AppHost.Current.Nav.Get("item");
                _item = string.IsNullOrEmpty(it) ? "hose" : it;
                _runId = AppHost.Current.Nav.Get("run");
                ExpHead.TabClicked += OnExpTab;
                _head?.Dispose();
                _head = ExpHeadService.Attach(ExpHead, _item, "result");
                Fill();
                // 启动时直达本页可能早于 BridgeService 从 IniSetting.ini 载入基本信息，
                // 第一次填充会看到空值；ini 载入完成后再补一次，保证进页面看到的就是已载入的值。
                AppHost.Current.Bridge.IniLoaded -= OnIniLoaded;
                AppHost.Current.Bridge.IniLoaded += OnIniLoaded;
                // 首屏布局完成后再补画一次：Loaded 那一刻画布还没量出宽高，Render 会直接返回。
                Dispatcher.BeginInvoke(new Action(() => { if (IsLoaded) DrawCurves(); }),
                    System.Windows.Threading.DispatcherPriority.Loaded);

                // 中英切换：静态文案靠 Lang.Apply 重扫，提示那句是代码拼的，得重新填一次。
                Localization.Lang.Changed -= OnLangChanged;
                Localization.Lang.Changed += OnLangChanged;
            };
            Unloaded += (_, _) =>
            {
                _fileWatch?.Stop();
                ExpHead.TabClicked -= OnExpTab;
                _head?.Dispose();
                _head = null;
                AppHost.Current.Bridge.IniLoaded -= OnIniLoaded;
                Localization.Lang.Changed -= OnLangChanged;
            };
        }

        /// <summary>语言切换后：整页重扫静态文案，再按当前语言重填状态提示。</summary>
        private void OnLangChanged(object? sender, EventArgs e)
        {
            if (!IsLoaded) return;
            Localization.Lang.Apply(this);
            Fill();
        }

        private void OnIniLoaded() => Fill();

        private void OnExpTab(object? sender, string tab)
            => ExpHeadService.Navigate(this, tab, _item, "PageResult", _runId);

        /// <summary>当前这条实例：导航带了 run= 就按编号找，否则取进行中/最近一条。</summary>
        private TestRunModel? ResolveRun()
        {
            var runs = AppHost.Current.Runs;
            if (!string.IsNullOrEmpty(_runId))
                return runs.Items.FirstOrDefault(r => string.Equals(r.RunId, _runId, StringComparison.Ordinal));
            return runs.Running ?? runs.Items.FirstOrDefault();
        }

        /// <summary>一次把本页所有只读值填好（进页面、点「重新读取」、导出后都走这里）。</summary>
        private void Fill()
        {
            var host = AppHost.Current;
            var cond = host.Cond;
            _run = ResolveRun();

            // ---- 实例身份条 ----
            KvRunId.Text = _run?.RunId ?? "—";
            KvRunState.Text = _run is null ? "—" : RunState.Zh(_run.State);
            KvRunStarted.Text = _run?.StartedText ?? "—";
            KvRunDuration.Text = _run is null || _run.State == RunState.New ? "—" : _run.DurationText;
            KvRunReport.Text = string.IsNullOrWhiteSpace(_run?.Report) ? "—" : Path.GetFileName(_run!.Report);

            // ---- 过程数据：raw.json 按段读一次（曲线/KPI 取样品段，原始数据区按段分块；导出也用这一份）----
            // 曲线卡：Header 的副标题说明用哪一段，数据没变就不重画（只有窗口尺寸变化时按内存数组重画一次）。
            CurveGrid.SizeChanged -= OnCurveGridResized;
            CurveGrid.SizeChanged += OnCurveGridResized;
            LoadSegments();
            RenderRaw();
            BuildCurves();
            DrawCurves();

            // ---- 四格关键值：只做展示统计，不改报告口径；全量行一遍遍历算完（热流平均 / 峰值 / 七路平均）----
            var rows = _rowsAll;
            var rateSum = 0.0;
            var rateCnt = 0;
            var peak = double.MinValue;
            var peakCh = "";
            var meanSum = 0.0;
            for (var k = 0; k < rows.Count; k++)
            {
                var r = rows[k];
                if (r.HeatRate > 0 && double.IsFinite(r.HeatRate)) { rateSum += r.HeatRate; rateCnt++; }
                var s7 = 0.0;
                for (var i = 0; i < Thermocouples.Count; i++)
                {
                    var v = TcOf(r, i);
                    if (!double.IsFinite(v)) continue;
                    if (v > peak) { peak = v; peakCh = $"T{i + 1}"; }
                    s7 += v;
                }
                meanSum += s7 / Thermocouples.Count;
            }
            KpiRate.Text = rateCnt == 0 ? "—" : (rateSum / rateCnt).ToString("F2");
            KpiRows.Text = rows.Count.ToString();
            KpiPeak.Text = peak == double.MinValue ? "—" : peak.ToString("F2");
            KpiPeakCh.Text = peakCh.Length == 0 ? "T1–T7" : peakCh;
            KpiMean.Text = rows.Count == 0 ? "—" : (meanSum / rows.Count).ToString("F2");

            // ---- 试验信息：优先这条实例自己的 basic 快照，没有实例才退回当前表单值 ----
            var b = host.BasicInfo;
            string Bv(string key, string? fallback)
                => _run is not null && _run.Basic.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v)
                    ? v.Trim()
                    : (fallback ?? "");

            KvSample.Text = Or(Bv("SCANSHUC1", b.SampleName));
            KvModel.Text = Or(Bv("SCANSHUC3", b.SpecModel));
            KvReportNo.Text = Or(Bv("SCANSHUC8", b.ReportNo));
            KvDevice.Text = Or(Bv("SCANSHUC6", b.DeviceNo));
            KvBasis.Text = Or(Bv("SCANSHUC2", b.TestBasis));
            KvFuel.Text = Or(Bv("SCANSHUC7", b.FuelType));
            KvAmbT.Text = AppendUnit(Bv("SCANSHUC4", b.AmbientTemp), "℃");
            KvAmbH.Text = AppendUnit(Bv("SCANSHUC5", b.AmbientHumidity), "%RH");
            KvDate.Text = Or(Bv("SCANSHUC9", b.TestDate));
            KvFire.Text = AppendUnit(Bv("SCANSHUC40", cond.SampleSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)), "s");
            KvStages.Text = $"{cond.PreheatSeconds} s / {cond.TempHoldSeconds} s";
            KvHeatStage.Text = $"{cond.HeatHoldSeconds} s";

            // ---- 边界条件（只读，当前 ini 值） ----
            Cond1.Text = AppendUnit(cond.BC1, "m/s");
            Cond2.Text = AppendUnit(cond.BC2, "寸");
            Cond3.Text = AppendUnit(cond.BC3, "Hz");
            Cond4.Text = AppendUnit(cond.BC4, "mm");
            Cond5.Text = AppendUnit(cond.BC5, "g");
            Cond6.Text = AppendUnit(cond.BC6, "kPa");
            Cond7.Text = AppendUnit(cond.BC7, "L/min");
            Cond8.Text = AppendUnit(cond.BC8, "℃");
            Cond9.Text = AppendUnit(cond.BC9, "L/min");

            ScanFiles();
            StartFileWatch();

            if (_run is not null)
            {
                var english = Localization.Lang.IsEnglish;
                var duration = _run.DurationText;
                HintText.Text = _run.State switch
                {
                    RunState.Running => english
                        ? "This test is still running: process data is appended every second and the report is generated when it ends."
                        : "这条试验仍在运行：过程数据每秒在追加，报告结束后自动生成。",
                    RunState.New => english
                        ? "This test has not started yet: the saved conditions and the (still empty) process data are listed below."
                        : "这条试验还没开始：下面是填好的信息和空的过程数据。",
                    RunState.Completed => english
                        ? $"This test is completed (duration {duration}); both the report and the raw data live in the instance folder."
                        : $"这条试验已完成（时长 {duration}），报告与原始数据都在实例目录里。",
                    RunState.Abnormal => english
                        ? $"This test ended abnormally (duration {duration}): something failed at the end (for example the report could not be written). Data is archived as it was at that moment."
                        : $"这条试验异常结束（时长 {duration}）：收口时有异常（例如报告没能生成）。数据按结束时的状态留档。",
                    RunState.Aborted => english
                        ? $"This test was aborted (duration {duration}); data up to the interruption is archived."
                        : $"这条试验已中止（时长 {duration}），按中断时的数据留档。",
                    _ => english
                        ? $"This test was interrupted (duration {duration}); this is the data left by a previous crash."
                        : $"这条试验已中断（时长 {duration}），是上次异常退出留下的数据。"
                };
                return;
            }

            var state = host.Engine.GetState("MAIN");
            var isEn = Localization.Lang.IsEnglish;
            HintText.Text = state.Phase switch
            {
                TestFlowPhase.Running or TestFlowPhase.Stopping => isEn
                    ? "This run is still going, values and files change every second; the report is written automatically when it ends."
                    : "本轮仍在运行，数值与文件每秒在变；结束后自动落报告。",
                TestFlowPhase.Done => isEn
                    ? "This run has finished; the report and the data sheet have been generated automatically."
                    : "本轮已结束，报告与数据表已自动生成。",
                TestFlowPhase.Stopped or TestFlowPhase.FatalStop => isEn
                    ? "This run was interrupted; the report uses the data at the moment of interruption (state recorded as interrupted)."
                    : "本轮已中断，按中断时的数据出报告（状态记为中断）。",
                _ => isEn
                    ? "There is no test instance yet: the currently saved conditions and historical files are listed below."
                    : "还没有任何试验实例：下面是当前保存的信息与历史文件。"
            };
        }

        /// <summary>
        /// 读一次本实例的过程数据并按段排好：
        ///   _segs    全部段（段行数 / 燃烧秒看这里，导出数据表也用它）；
        ///   _display 按段拼起来的行序列（分段表与导出用，段与段不混）；
        ///   _rowsAll 曲线与 KPI 用的那批 —— 优先「样品段」（报告口径），没有就用最后一段有数据的段。
        /// </summary>
        private void LoadSegments()
        {
            var live = _run is null ? AppHost.Current.Flows.SampleRows : null;
            _segs = live is null
                ? AppHost.Current.Runs.ReadRawSegments(_run!.RunId)
                : new List<RunService.RawSegment>();

            _display.Clear();
            if (live is not null)
            {
                // 还没建实例（第一次跑）：直接显示内存实时表，不造段。
                foreach (var r in live) _display.Add(r);
                _rowsAll = _display;
                _sampleSegmentRows = _display.ToList();
                _tempSegmentRows.Clear();
                _heatSegmentRows.Clear();
                return;
            }

            foreach (var s in _segs) _display.AddRange(s.Data);

            var report = _segs.FirstOrDefault(s => s.Name == "样品段" && s.Rows > 0);
            var last = _segs.LastOrDefault(s => s.Rows > 0);
            _rowsAll = report is not null ? report.Data
                      : last is not null ? last.Data
                      : _display;

            // 三段各自的取数行（用户 2026-12-30 口径）：
            //   温度段 = 七路热电偶，只取燃烧满 120 秒之后的行（跟报告里 B14~I14 / F15 同一批行）；
            //   热流段 = 热流速率 / 热通量，取整段；
            //   样品段 = 进出口水温 / 流体压力 / 流量，取整段（本段没有热电偶测点）。
            _tempSegmentRows = _segs.FirstOrDefault(s => s.Name == "温度段" && s.Rows > 0)?.Data?.ToList()
                               ?? new List<SampleRowModel>();
            _heatSegmentRows = _segs.FirstOrDefault(s => s.Name == "热流段" && s.Rows > 0)?.Data?.ToList()
                               ?? new List<SampleRowModel>();
            _sampleSegmentRows = (_segs.FirstOrDefault(s => s.Name == "样品段" && s.Rows > 0)?.Data?.ToList())
                                 ?? new List<SampleRowModel>();
        }

        /// <summary>按取数那一段的行生成两张图的线组（只在 Fill 里做一次，之后不再重算）。</summary>
        private void BuildCurves()
        {
            // 六张图各按自己那一批行生成线组：温度段七路、热流段速率 / 通量、样品段水温 / 压力 / 流量。
            _curveTemp = BuildThermocoupleSeries(_tempSegmentRows);
            _curveHeat = BuildSingleSeries(_heatSegmentRows, row => row.HeatRate, "热流速率", 3);
            _curveFlux = BuildSingleSeries(_heatSegmentRows, row => row.HeatFlux, "热通量", 4);
            _curveSampleTemp = BuildWaterSeries(_sampleSegmentRows);
            _curvePressure = BuildSingleSeries(_sampleSegmentRows, row => row.Pressure, "流体压力", 5);
            _curveFlow = BuildSingleSeries(_sampleSegmentRows, row => row.Flow, "流量", 6);
        }

        /// <summary>七路热电偶线组（1#~7#），行数不足 2 条就不画。</summary>
        private static IReadOnlyList<StageSeries> BuildThermocoupleSeries(List<SampleRowModel> segmentRows)
        {
            if (segmentRows.Count < 2) return Array.Empty<StageSeries>();
            var seriesList = new List<StageSeries>(Thermocouples.Count);
            for (int channel = 0; channel < Thermocouples.Count; channel++)
            {
                var points = new double[segmentRows.Count];
                for (int i = 0; i < segmentRows.Count; i++) points[i] = TcOf(segmentRows[i], channel);
                seriesList.Add(new StageSeries
                {
                    Name = (channel + 1) + "#",
                    Brush = StageBoardModel.SeriesBrush(channel),
                    Points = points
                });
            }
            return seriesList;
        }

        /// <summary>进口 / 出口水温两条线组（样品段用）。</summary>
        private static IReadOnlyList<StageSeries> BuildWaterSeries(List<SampleRowModel> segmentRows)
        {
            if (segmentRows.Count < 2) return Array.Empty<StageSeries>();
            var waterIn = new double[segmentRows.Count];
            var waterOut = new double[segmentRows.Count];
            for (int i = 0; i < segmentRows.Count; i++)
            {
                waterIn[i] = segmentRows[i].WaterIn;
                waterOut[i] = segmentRows[i].WaterOut;
            }
            return new[]
            {
                new StageSeries { Name = "进口水温", Brush = StageBoardModel.SeriesBrush(0), Points = waterIn },
                new StageSeries { Name = "出口水温", Brush = StageBoardModel.SeriesBrush(1), Points = waterOut }
            };
        }

        /// <summary>单条线组（热流速率 / 热通量 / 压力 / 流量这类一列读数的曲线）。</summary>
        private static IReadOnlyList<StageSeries> BuildSingleSeries(List<SampleRowModel> segmentRows,
                                                                   Func<SampleRowModel, double> selector,
                                                                   string seriesName, int brushIndex)
        {
            if (segmentRows.Count < 2) return Array.Empty<StageSeries>();
            var points = new double[segmentRows.Count];
            for (int i = 0; i < segmentRows.Count; i++) points[i] = selector(segmentRows[i]);
            return new[]
            {
                new StageSeries { Name = seriesName, Brush = StageBoardModel.SeriesBrush(brushIndex), Points = points }
            };
        }

        /// <summary>
        /// 画两张曲线：直接用页面上的画布画（与运行页同一套 StageChartControl，元素复用、只填顶点）。
        /// 数据只在 Fill 里读一次盘；窗口尺寸变了由 SizeChanged 调这里按内存数组重画，不读盘。
        /// 这一行数据都没有的段（比如温度段跑不到 120 秒）在图上直接给提示，不给一张空图。
        /// </summary>
        private void DrawCurves()
        {
            var english = Localization.Lang.IsEnglish;
            var minSeconds = Services.SegmentService.MinReportSeconds;   // 门槛只认 SegmentService 里那一个常量

            // 每张图按自己那一段的行判定有没有数据：某段没跑到就直说，不给一张空图。
            var tempTip = EmptyCurveTip(_tempSegmentRows, "温度段", english);
            var heatTip = EmptyCurveTip(_heatSegmentRows, "热流段", english);
            var sampleTip = EmptyCurveTip(_sampleSegmentRows, "样品段", english);

            CurveTemp.Render(_curveTemp, "℃", null, null, tempTip);
            CurveHeat.Render(_curveHeat, "W", null, null, heatTip);
            CurveFlux.Render(_curveFlux, "kW/m²", null, null, heatTip);
            CurveSampleTemp.Render(_curveSampleTemp, "℃", null, null, sampleTip);
            CurvePressure.Render(_curvePressure, "bar", null, null, sampleTip);
            CurveFlow.Render(_curveFlow, "L/min", null, null, sampleTip);

            // 平均值口径跟报告「分段曲线」页一模一样：三段都只取满 120 秒之后的行，
            // 不足 120 秒就是 0 行、平均值显示 --（曲线本身仍用整段，有数据就画）。
            // 热流速率与热通量的 0 当假值不参与平均。两位小数。
            var heatAverageRows = RowsAfterMinSeconds(_heatSegmentRows, minSeconds);
            var sampleAverageRows = RowsAfterMinSeconds(_sampleSegmentRows, minSeconds);
            var tempAverageRows = RowsAfterMinSeconds(_tempSegmentRows, minSeconds);

            // 副标题：三段各多少行，一眼看出图上这一段跟报告哪一节对得上
            CurveSub.Text = english
                ? $"temperature {_tempSegmentRows.Count} rows (mean over {tempAverageRows.Count} rows after {minSeconds} s) · heat flow {_heatSegmentRows.Count} rows · sample {_sampleSegmentRows.Count} rows"
                : $"温度段 {_tempSegmentRows.Count} 行（均值取满 {minSeconds} 秒后 {tempAverageRows.Count} 行）· 热流段 {_heatSegmentRows.Count} 行 · 样品段 {_sampleSegmentRows.Count} 行";

            var channelMeans = new double[Thermocouples.Count];
            for (int channel = 0; channel < Thermocouples.Count; channel++)
            {
                int channelIndex = channel;   // 闭包按值捕，别直接用循环变量
                channelMeans[channel] = MeanOf(tempAverageRows, row => TcOf(row, channelIndex), false);
            }
            double fiveChannelMean = (channelMeans[1] + channelMeans[2] + channelMeans[3] + channelMeans[4] + channelMeans[5]) / 5.0;
            var tempAverageParts = new List<string>(Thermocouples.Count);
            for (int channel = 0; channel < Thermocouples.Count; channel++)
                tempAverageParts.Add((channel + 1) + "#=" + Text2(channelMeans[channel]));
            CurveTempAvg.Text = (english ? "mean " : "平均值 ") + string.Join("  ", tempAverageParts) +
                                "  AVG=" + Text2(fiveChannelMean);

            CurveHeatAvg.Text = (english ? "mean " : "平均值 ") +
                                Text2(MeanOf(heatAverageRows, row => row.HeatRate, true)) + " W";
            CurveFluxAvg.Text = (english ? "mean " : "平均值 ") +
                                Text2(MeanOf(heatAverageRows, row => row.HeatFlux, true)) + " kW/m²";
            CurveSampleTempAvg.Text = (english ? "inlet " : "进口 ") +
                                      Text2(MeanOf(sampleAverageRows, row => row.WaterIn, false)) + " ℃ · " +
                                      (english ? "outlet " : "出口 ") +
                                      Text2(MeanOf(sampleAverageRows, row => row.WaterOut, false)) + " ℃";
            CurvePressureAvg.Text = (english ? "mean " : "平均值 ") +
                                    Text2(MeanOf(sampleAverageRows, row => row.Pressure, false)) + " bar" +
                                    (english ? " (outlet pressure not wired)" : "（出口压力本机未接）");
            CurveFlowAvg.Text = (english ? "mean " : "平均值 ") +
                                Text2(MeanOf(sampleAverageRows, row => row.Flow, false)) + " L/min";

            // 每格标题也跟着语言走（XAML 里是中文原文，切英文时在这里改）
            CurveTempTitle.Text = english ? "Temperature stage · 7 thermocouples" : "温度段 · 七路热电偶";
            CurveHeatTitle.Text = english ? "Heat-flow stage · heat rate" : "热流段 · 热流速率";
            CurveFluxTitle.Text = english ? "Heat-flow stage · heat flux" : "热流段 · 热通量";
            CurveSampleTempTitle.Text = english ? "Sample stage · inlet / outlet water" : "样品段 · 进出口水温";
            CurvePressureTitle.Text = english ? "Sample stage · fluid pressure" : "样品段 · 流体压力";
            CurveFlowTitle.Text = english ? "Sample stage · flow" : "样品段 · 流量";
        }

        /// <summary>某段一行都没有时给图的提示；有数据返回 null。
        /// 段没跑到（比如提前停在热流段）就是真没有这条数据，不拿"燃烧时间不足 120 秒"当解释。</summary>
        private static string? EmptyCurveTip(List<SampleRowModel> segmentRows, string segmentName, bool english)
        {
            if (segmentRows.Count > 0) return null;
            var translated = Localization.Lang.Translate(segmentName);
            return english
                ? $"{translated} has no data (this stage did not run)"
                : $"{segmentName} 没有数据（这一段没采到数据）";
        }

        /// <summary>取某段里燃烧满门槛秒数之后的行（按行的段内真实秒数筛，不数行）；
        /// 不足门槛给空集 —— 那一段就没有平均值，不要拿整段凑一个“平均值”出来。</summary>
        private static List<SampleRowModel> RowsAfterMinSeconds(List<SampleRowModel> segmentRows, int minSeconds)
            => segmentRows.Where(row => row.TestSeconds >= minSeconds).ToList();

        /// <summary>一批行的某个字段求均值；excludeZero=true 时把 0 当假值跳过。没有有效值给 NaN。</summary>
        private static double MeanOf(List<SampleRowModel> segmentRows, Func<SampleRowModel, double> selector, bool excludeZero)
        {
            double sum = 0;
            int count = 0;
            foreach (var row in segmentRows)
            {
                double value = selector(row);
                if (!double.IsFinite(value)) continue;
                if (excludeZero && Math.Abs(value) < 1e-9) continue;
                sum += value;
                count++;
            }
            return count == 0 ? double.NaN : sum / count;
        }

        /// <summary>平均值文字口径：两位小数，没有值给 --。</summary>
        private static string Text2(double value) =>
            double.IsFinite(value) ? value.ToString("F2", CultureInfo.InvariantCulture) : "--";

        /// <summary>窗口尺寸变了按内存数组重画一次（不读盘、不重算数据）。</summary>
        private void OnCurveGridResized(object? s, SizeChangedEventArgs e) => DrawCurves();

        /// <summary>
        /// 原始数据卡只做入口：写一行“raw.json · N 段 · M 行”，按有没有数据开关「导出原始数据」。
        /// 逐行数据不再铺在页面上（用户 2026-12-31 口径：有入口就行，别列），要看就去实例目录或导出。
        /// </summary>
        private void RenderRaw()
        {
            var total = _display.Count;
            var english = Localization.Lang.IsEnglish;
            RawSub.Text = _run is null
                ? (english
                    ? $"{(total > 0 ? "Live table" : "No data")} · {total} rows"
                    : $"{(total > 0 ? "实时表" : "无数据")} · {total} 行")
                : (english
                    ? $"runs\\{_run.RunId}\\raw.json · {_segs.Count} stages · {total} rows"
                    : $"runs\\{_run.RunId}\\raw.json · {_segs.Count} 段 · {total} 行");

            RawExportBtn.IsEnabled = total > 0 || _run is not null;
        }

        /// <summary>把这条实例的过程数据导出一份 xlsx（走既有数据表导出，不另起格式）。</summary>
        private void ExportRaw(object s, RoutedEventArgs e)
        {
            var english = Localization.Lang.IsEnglish;
            if (_run is null)
            {
                HintText.Text = english
                    ? "There is no test instance, so there is nothing to export."
                    : "没有试验实例，原始数据没有可导出的内容。";
                return;
            }
            var rows = _display;
            if (rows.Count == 0)
            {
                HintText.Text = english
                    ? "This instance has no process data yet, nothing to export."
                    : "这条实例还没有过程数据可导出。";
                return;
            }
            var (ok, path, error) = ReportService.ExportTable(rows, "data", "原始数据_" + _run.RunId);
            HintText.Text = ok
                ? (english
                    ? $"Raw data exported: {Path.GetFileName(path)} ({rows.Count} rows)"
                    : $"已导出原始数据：{Path.GetFileName(path)}（{rows.Count} 行）")
                : ((english ? "Export failed: " : "导出失败：") + error);
        }

        /// <summary>打开这条实例的目录（run.json + raw.json 都在这里）。</summary>
        private void OpenRunDir(object s, RoutedEventArgs e)
        {
            if (_run is null) return;
            var dir = RunService.RunDir(_run.RunId);
            try
            {
                if (!Directory.Exists(dir))
                {
                    HintText.Text = Localization.Lang.Pick("实例目录不存在：", "Instance folder not found: ") + dir;
                    return;
                }
                Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + RunService.JsonPath(_run.RunId) + "\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                HintText.Text = Localization.Lang.Pick("打开实例目录失败：", "Failed to open the instance folder: ") + ex.Message;
            }
        }

        /// <summary>文件区：只列这条实例自己的报告与过程数据（旧工程的 RYREPT2 / RYDATA 历史文件不再扫描）。</summary>
        private void ScanFiles()
        {
            _files.Clear();
            var found = new List<ResultFile>();

            if (_run is not null)
            {
                if (!string.IsNullOrWhiteSpace(_run.Report) && File.Exists(_run.Report))
                {
                    var info = new FileInfo(_run.Report!);
                    found.Add(new ResultFile
                    {
                        Name = info.Name, Kind = Localization.Lang.Pick("本实例报告", "Instance report"),
                        Time = info.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"), Path = info.FullName
                    });
                }
                var raw = RunService.RawPath(_run.RunId);
                if (File.Exists(raw))
                {
                    var info = new FileInfo(raw);
                    found.Add(new ResultFile
                    {
                        Name = info.Name, Kind = Localization.Lang.Pick("过程数据", "Process data"),
                        Time = info.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"), Path = info.FullName
                    });
                }
            }

            found.Sort((a, b) => string.CompareOrdinal(b.Time, a.Time));
            foreach (var f in found.Take(10)) _files.Add(f);

            FileEmpty.Visibility = _files.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            FileSub.Text = Localization.Lang.IsEnglish
                ? $"Files of this instance · {_files.Count} total"
                : $"本实例文件 · 共 {_files.Count} 个";
        }

        /// <summary>
        /// 自动跳到本页时报告还在异步生成（Excel COM 要一两秒到几分钟）：
        /// 每 2 秒刷一次文件区，等报告落盘就停，最多 2 分钟。之前只填一次，报告晚到页面永远是空的（2026-12-25 修复）。
        /// </summary>
        private void StartFileWatch()
        {
            if (_fileWatch is null)
            {
                _fileWatch = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                _fileWatch.Tick += OnFileTick;
            }
            _fileWatch.Stop();
            _fileWatchTicks = 0;

            if (_run is null) _run = ResolveRun();
            var waiting = _run is not null && string.IsNullOrWhiteSpace(_run.Report)
                          && (AppHost.Current.Saver.IsBusy || _run.State is RunState.Completed or RunState.Abnormal or RunState.Aborted);
            if (waiting) _fileWatch.Start();
        }

        private void OnFileTick(object? s, EventArgs e)
        {
            _fileWatchTicks++;
            if (_run is null) _run = ResolveRun();
            var run = _run;
            var has = run is not null && !string.IsNullOrWhiteSpace(run.Report) && File.Exists(run.Report);
            if (has)
            {
                KvRunReport.Text = Path.GetFileName(run!.Report!);
                HintText.Text = Localization.Lang.Pick("报告已生成：", "Report generated: ") + Path.GetFileName(run.Report);
            }
            ScanFiles();
            // 报告出来了、或者导出早已结束、或者等满 2 分钟：停表
            if (has || _fileWatchTicks >= 60 || !AppHost.Current.Saver.IsBusy) _fileWatch?.Stop();
        }

        private static string Or(string? v) => string.IsNullOrWhiteSpace(v) ? "—" : v!.Trim();

        private static string AppendUnit(string? v, string unit)
        {
            var t = (v ?? "").Trim();
            return t.Length == 0 ? "—" : t + " " + unit;
        }

        private void Refresh(object s, RoutedEventArgs e)
        {
            Fill();
        }

        /// <summary>
        /// 用本实例 raw.json + run.json 重新生成检测报告（报告被误删、或自动导出没跑成时的补救入口）。
        /// 行从 raw.json 取，结论值（七路定版均值 / 常温 / 热流速率 / 实测流体）直接从 run.json 的 results 段读，
        /// 不做任何重算——现场算过一次的那份就是唯一口径（用户 2026-12-31 口径）。
        /// 生成成功后挂回实例（Runs.AttachReport）；文件名带新时间戳，原来那份如果还在也不覆盖。
        /// </summary>
        private void RebuildReport(object s, RoutedEventArgs e)
        {
            var english = Localization.Lang.IsEnglish;
            if (_run is null)
            {
                HintText.Text = english ? "No test instance: nothing to rebuild." : "没有试验实例，不能重出报告。";
                return;
            }
            if (_run.State is RunState.Running or RunState.New)
            {
                HintText.Text = english
                    ? "This test is still running (or has not started): the report is written when it ends."
                    : "这条试验还在运行（或还没开始），结束后会自动出报告，现在不用重出。";
                return;
            }
            // 结论值没存过就没有可用的数（不为历史实例兜底、也不重算）
            if (_run.Results is null)
            {
                HintText.Text = english
                    ? "This instance has no stored results block in run.json: nothing to rebuild from."
                    : "这条实例的 run.json 里没有存结论值（results），重出不了报告。";
                return;
            }

            var run = _run;
            var results = run.Results;
            // 页面上的段就是刚读的 raw.json；还没读过就现读一次，不依赖界面缓存
            var segments = _segs.Count > 0 ? _segs : AppHost.Current.Runs.ReadRawSegments(run.RunId);
            if (segments.Sum(segment => segment.Rows) == 0)
            {
                HintText.Text = english
                    ? "This instance has no process data (raw.json is empty): the report cannot be rebuilt."
                    : "这条实例没有过程数据（raw.json 是空的），重出不了报告。";
                return;
            }

            var minSeconds = Services.SegmentService.MinReportSeconds;
            // 报告表格：样品段里燃烧满 120 秒之后的那些行；一行都没有就空着（报告照样出）
            var sampleRows = segments.FirstOrDefault(segment => segment.Name == "样品段")?.Data
                             ?? new List<SampleRowModel>();
            var reportRows = sampleRows.Where(row => row.TestSeconds >= minSeconds).ToList();
            // 曲线与「全量数据」页吃预热 ~ 样品段整段
            var fullRows = new List<SampleRowModel>();
            foreach (var segment in segments) fullRows.AddRange(segment.Data);
            if (fullRows.Count == 0)
            {
                HintText.Text = english
                    ? "This instance holds no rows at all: nothing to rebuild."
                    : "这条实例一行数据都没有，重出不了报告。";
                return;
            }

            var basic = ReadBasicSnapshot(run);
            var testInfo = BuildRebuildTestInfo(run);
            // 各段行数一起报出来：看着「没数据」时能立刻分出是这条实例本身只有几行，还是重建出错
            var stageSummary = string.Join(" / ", segments
                .Select(segment => segment.Name + " " + segment.Rows + " 行"));

            RebuildBtn.IsEnabled = false;
            HintText.Text = english
                ? $"Rebuilding the report from raw.json… (instance {run.RunId}, {fullRows.Count} rows: {stageSummary}; report table {reportRows.Count} rows)"
                : $"正在用 raw.json 重新生成报告…（实例 {run.RunId}，全程 {fullRows.Count} 行：{stageSummary}；报告表格 {reportRows.Count} 行）";
            var runId = run.RunId;
            // Excel COM 要一两秒起，放后台跑，界面不卡
            System.Threading.Tasks.Task.Run(() =>
                    ReportService.GenerateReport(reportRows, basic, testInfo, "sample", results, fullRows))
                .ContinueWith(task => Dispatcher.BeginInvoke(new Action(() =>
                {
                    RebuildBtn.IsEnabled = true;
                    if (task.IsFaulted || !task.Result.Ok)
                    {
                        var detail = task.IsFaulted
                            ? task.Exception?.GetBaseException().ToString()
                            : task.Result.Error;
                        // 界面只放第一行（异常类型 + 消息），完整调用栈已经由 ExcelReportService 写进 Ui\logs
                        var firstLine = (detail ?? "").Replace("\r", "").Split('\n')[0];
                        HintText.Text = (english ? "Rebuild failed: " : "重出报告失败：") + firstLine;
                        return;
                    }
                    var path = task.Result.Path;
                    AppHost.Current.Runs.AttachReport(path, runId);
                    Fill();
                    HintText.Text = (english
                        ? $"Report rebuilt: {Path.GetFileName(path)} (instance {runId}, {fullRows.Count} rows: {stageSummary}; report table {reportRows.Count} rows)"
                        : $"报告已重出：{Path.GetFileName(path)}（实例 {runId}，全程 {fullRows.Count} 行：{stageSummary}；报告表格 {reportRows.Count} 行）");
                })));
        }

        /// <summary>
        /// 报告要的基本信息：跟页面上 Kv* 同口径 —— 实例自己的 basic 快照（SCANSHUC1~9）优先，缺项退回当前表单值。
        /// </summary>
        private static BasicInfoModel ReadBasicSnapshot(TestRunModel run)
        {
            var fallback = AppHost.Current.BasicInfo;
            string Value(string key, string? other)
                => run.Basic.TryGetValue(key, out var text) && !string.IsNullOrWhiteSpace(text)
                    ? text.Trim()
                    : (other ?? "");
            return new BasicInfoModel
            {
                SampleName = Value("SCANSHUC1", fallback.SampleName),
                SpecModel = Value("SCANSHUC3", fallback.SpecModel),
                TestBasis = Value("SCANSHUC2", fallback.TestBasis),
                DeviceNo = Value("SCANSHUC6", fallback.DeviceNo),
                ReportNo = Value("SCANSHUC8", fallback.ReportNo),
                FuelType = Value("SCANSHUC7", fallback.FuelType),
                AmbientTemp = Value("SCANSHUC4", fallback.AmbientTemp),
                AmbientHumidity = Value("SCANSHUC5", fallback.AmbientHumidity),
                TestDate = Value("SCANSHUC9", fallback.TestDate)
            };
        }

        /// <summary>
        /// 重出报告时的边界条件（SCANSHUC21~29）：跟自动导出同一口径，全部取这条实例自己的存档——
        /// 设定值读 run.json 的 cond 快照，实测流体（压力 / 流量 / 温度）读 run.json 的 results.fluid。
        /// 进程早停了，不去碰实时曲线，也不从 raw 行里翻。
        /// </summary>
        private static Dictionary<string, string> BuildRebuildTestInfo(TestRunModel run)
        {
            // cond 是实例自己那份 16 项键值快照（SCANSHUC21..40），按键取值，不碰当前表单
            string Setting(string key)
                => run.Cond.TryGetValue(key, out var text) && !string.IsNullOrWhiteSpace(text) ? text.Trim() : "";
            var fluid = run.Results?.Fluid;
            static string Number(double value, string format)
                => double.IsFinite(value) ? value.ToString(format, CultureInfo.InvariantCulture) : "";
            // 实测流体：压力单位 kPa（raw 里存的是 MPa 两位），温度一位、流量两位
            return new Dictionary<string, string>
            {
                ["SCANSHUC21"] = Setting("SCANSHUC21"),                        // 气流速度 m/s
                ["SCANSHUC22"] = Setting("SCANSHUC22"),                        // 管道内径 mm
                ["SCANSHUC23"] = Setting("SCANSHUC23"),                        // 振动频率 Hz
                ["SCANSHUC24"] = Setting("SCANSHUC24"),                        // 振幅 mm
                ["SCANSHUC25"] = Setting("SCANSHUC25"),                        // 加速度 g
                ["SCANSHUC26"] = Number(fluid?.Pressure ?? double.NaN, "F0"),  // 流体压力 kPa
                ["SCANSHUC27"] = Number(fluid?.Flow ?? double.NaN, "F2"),      // 流量 L/min
                ["SCANSHUC28"] = Number(fluid?.Temp ?? double.NaN, "F1"),      // 流体温度 ℃
                ["SCANSHUC29"] = Setting("SCANSHUC29")                         // 水流速率（设定值）
            };
        }

        private void OpenReport(object s, RoutedEventArgs e)
            => ReportService.OpenFolder(ReportService.ReportDir, out _);

        private void OpenFile(object s, RoutedEventArgs e)
        {
            if ((s as Button)?.Tag is not string path || !File.Exists(path)) return;
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
    }
}
