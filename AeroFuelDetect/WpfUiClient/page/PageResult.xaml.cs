// =============================================================================
// PageResult：结果页（按试验实例取数，2026-12-24 批 6-3）
//   口径（用户 2026-12-23 / 2026-12-24 定）：
//     - 全部只读，不改任何业务值，也不重算报告口径（报告里的数字仍由 ReportService 生成）；
//     - 有 run= 参数就按那条实例取数（run.json 元信息 + raw.json 过程数据），
//       没有就退回「进行中 / 最近一条」；
//     - 过程数据按段分块（raw.json 的 segments），原始数据区按段分块显示；
//       曲线与 KPI 只取「样品段」（报告口径），没有样品段才退回全部行；
//     - 试验信息取这条实例自己的 basic 快照，边界条件仍读 IniSetting.ini 的当前值；
//     - 原始数据就在本页看（首屏 200 行 + 「加载更多」），需要时再导出 xlsx。
// =============================================================================
using System;
using System.Collections.Generic;
using System.Diagnostics;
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
        private const int RawPageSize = 200;

        private string _item = "hose";
        private string _runId = "";
        private TestRunModel? _run;
        private ExpHeadService? _head;

        /// <summary>原始数据区当前显示多少行（首屏 200，点「加载更多」只加这个数，不再读盘）。</summary>
        private int _rawTake = RawPageSize;

        /// <summary>
        /// 曲线与 KPI 用的那批行：报告口径（样品段）。没有样品段（还在前面几段 / 老实例）才退回全部行。
        /// 进页面读一次盘，之后曲线、KPI、导出都用这一份。
        /// </summary>
        private IReadOnlyList<SampleRowModel> _rowsAll = Array.Empty<SampleRowModel>();

        /// <summary>本实例的全部段（原始数据区按段分块显示、导出一份）。</summary>
        private List<RunService.RawSegment> _segs = new();

        /// <summary>原始数据区按段拼好的展示顺序，以及每段标题插在第几行之前。</summary>
        private readonly List<SampleRowModel> _display = new();
        private readonly List<int> _markAt = new();
        private readonly List<string> _markText = new();

        /// <summary>结果页曲线的线组（只由取数那一段的行生成一次）。</summary>
        private IReadOnlyList<StageSeries> _curveTemp = Array.Empty<StageSeries>();
        private IReadOnlyList<StageSeries> _curveHeat = Array.Empty<StageSeries>();

        /// <summary>曲线用的是哪一段（样品段优先；没有样品段时用最后一段有数据的段）。</summary>
        private string _curveSegName = "";
        /// <summary>这段一行都没有时曲线区的提示（燃烧时间不足 120 秒）。</summary>
        private string? _curveEmptyTip;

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
                _rawTake = RawPageSize;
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
                var limitSec = Services.SegmentService.MinReportSeconds;   // 报告门槛：只认这一个常量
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
                        ? $"This test ended abnormally (duration {duration}): the temperature stage burned for less than {limitSec} s, so there is no thermocouple average and that block of the report is left blank."
                        : $"这条试验异常结束（时长 {duration}）：温度段燃烧不足 {limitSec} 秒，没有热电偶平均值，报告该块留空。",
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
        ///   _segs    原始数据区 / 导出用的全部段（一行都没有的段也留着，显示"燃烧时间不足 120 秒"提示）；
        ///   _display 按段拼起来的行序列（段标题插在每段第一行之前）；
        ///   _rowsAll 曲线与 KPI 用的那批 —— 优先「样品段」（报告口径）；没有样品段就用最后一段有数据的段；
        ///            全都没有才退回全部行（老实例只有一段「旧数据」就走这条）。
        /// </summary>
        private void LoadSegments()
        {
            var live = _run is null ? AppHost.Current.Flows.SampleRows : null;
            _segs = live is null
                ? AppHost.Current.Runs.ReadRawSegments(_run!.RunId)
                : new List<RunService.RawSegment>();

            _display.Clear();
            _markAt.Clear();
            _markText.Clear();
            _curveEmptyTip = null;
            if (live is not null)
            {
                // 还没建实例（第一次跑）：直接显示内存实时表，不造段。
                foreach (var r in live) _display.Add(r);
                _rowsAll = _display;
                _curveSegName = "实时";
                return;
            }

            var english = Localization.Lang.IsEnglish;
            var minSec = Services.SegmentService.MinReportSeconds;   // 门槛只认 SegmentService 里那一个常量，不再各处写 120
            foreach (var s in _segs)
            {
                _markAt.Add(_display.Count);
                var segName = Localization.Lang.Translate(s.Name);
                _markText.Add(s.Rows == 0
                    ? (english
                        ? $"—— {segName} 0 rows (burned less than {minSec} s; this stage has no data and is not reported) ——"
                        : $"—— {s.Name} 0 行（燃烧时间不足 {minSec} 秒，这段没有数据、不进报告） ——")
                    : s.Rows < minSec
                        ? (english
                            ? $"—— {segName} {s.Rows} rows ({s.From} ~ {s.To}) · burned less than {minSec} s, not reported ——"
                            : $"—— {s.Name} {s.Rows} 行（{s.From} ~ {s.To}）· 燃烧时间不足 {minSec} 秒，不进报告 ——")
                        : $"—— {s.Caption} ——");
                _display.AddRange(s.Data);
            }

            var report = _segs.FirstOrDefault(s => s.Name == "样品段" && s.Rows > 0);
            var last = _segs.LastOrDefault(s => s.Rows > 0);
            if (report is not null)
            {
                _rowsAll = report.Data;
                _curveSegName = report.Name;
            }
            else if (last is not null)
            {
                _rowsAll = last.Data;
                _curveSegName = last.Name;
            }
            else
            {
                _rowsAll = _display;
                _curveSegName = _segs.Count > 0 ? _segs[^1].Name : "";
            }
        }

        /// <summary>按取数那一段的行生成两张图的线组（只在 Fill 里做一次，之后不再重算）。</summary>
        private void BuildCurves()
        {
            var rows = _rowsAll;
            if (rows.Count < 2)
            {
                _curveTemp = Array.Empty<StageSeries>();
                _curveHeat = Array.Empty<StageSeries>();
                return;
            }

            var n = Thermocouples.Count;
            var temp = new List<StageSeries>(n);
            for (var i = 0; i < n; i++)
            {
                var pts = new double[rows.Count];
                for (var k = 0; k < rows.Count; k++) pts[k] = TcOf(rows[k], i);
                temp.Add(new StageSeries
                {
                    Name = $"{i + 1}#",
                    Brush = StageBoardModel.SeriesBrush(i),
                    Points = pts
                });
            }

            var heat = new double[rows.Count];
            for (var k = 0; k < rows.Count; k++) heat[k] = rows[k].HeatRate;
            _curveTemp = temp;
            _curveHeat = new[]
            {
                new StageSeries { Name = "热流速率", Brush = StageBoardModel.SeriesBrush(3), Points = heat }
            };
        }

        /// <summary>
        /// 画两张曲线：直接用页面上的画布画（与运行页同一套 StageChartControl，元素复用、只填顶点）。
        /// 数据只在 Fill 里读一次盘；窗口尺寸变了由 SizeChanged 调这里按内存数组重画，不读盘。
        /// 这一行数据都没有的段（比如温度段跑不到 120 秒）在图上直接给提示，不给一张空图。
        /// </summary>
        private void DrawCurves()
        {
            var rows = _rowsAll;
            var english = Localization.Lang.IsEnglish;
            // 段名是数据（温度段/热流段…），英文界面下也要跟着翻，查不到就原样留着。
            var segText = Localization.Lang.Translate(_curveSegName);
            var minSec = Services.SegmentService.MinReportSeconds;   // 曲线"没有数据"的判据同样用报告门槛常量
            CurveSub.Text = rows.Count == 0
                ? (english
                    ? $"{(_curveSegName.Length == 0 ? "This instance" : segText)} 0 rows · burned less than {minSec} s, no curve"
                    : $"{(_curveSegName.Length == 0 ? "本实例" : _curveSegName)} 0 行 · 燃烧时间不足 {minSec} 秒，无曲线")
                : (english
                    ? $"{rows.Count} rows · {segText} · 7 thermocouples / heat rate"
                    : $"{rows.Count} 行 · {_curveSegName} · 七路热电偶 / 热流速率");

            _curveEmptyTip = rows.Count == 0
                ? (string.IsNullOrEmpty(_curveSegName)
                    ? Localization.Lang.Pick("没有过程数据", "No process data")
                    : (english
                        ? $"{segText} has no data (burned less than {minSec} s)"
                        : $"{_curveSegName} 没有数据（燃烧时间不足 {minSec} 秒）"))
                : null;

            CurveTemp.Render(_curveTemp, "℃", null, null, _curveEmptyTip);
            CurveHeat.Render(_curveHeat, "W", null, null, _curveEmptyTip);
        }

        /// <summary>窗口尺寸变了按内存数组重画一次（不读盘、不重算数据）。</summary>
        private void OnCurveGridResized(object? s, SizeChangedEventArgs e) => DrawCurves();

        /// <summary>原始数据区：按段分块（每段先一行标题再列行），只显示前 _rawTake 行，不另存拷贝。</summary>
        private void RenderRaw()
        {
            var total = _display.Count;
            var shown = Math.Min(_rawTake, total);
            var english = Localization.Lang.IsEnglish;
            RawSub.Text = _run is null
                ? (english
                    ? $"{(total > 0 ? "Live table" : "No data")} · {total} rows"
                    : $"{(total > 0 ? "实时表" : "无数据")} · {total} 行")
                : (english
                    ? $"runs\\{_run.RunId}\\raw.json · {_segs.Count} stages · showing {shown} / {total} rows"
                    : $"runs\\{_run.RunId}\\raw.json · {_segs.Count} 段 · 显示 {shown} / {total} 行");

            if (shown == 0)
            {
                RawText.Text = "—";
                RawMoreBtn.Visibility = Visibility.Collapsed;
                RawExportBtn.IsEnabled = false;
                return;
            }

            var sb = new StringBuilder(shown * 96);
            var mark = 0;
            for (var k = 0; k < shown; k++)
            {
                while (mark < _markAt.Count && _markAt[mark] == k)
                {
                    if (k > 0) sb.AppendLine();
                    sb.AppendLine(_markText[mark]);
                    mark++;
                }
                var r = _display[k];
                // 紧凑一行（等宽字体）：s 测试秒 / t 时刻 / T 七路 / 水 进·出·速率 / 热 速率·通量 / 流 压力·温度·流量
                sb.Append("s=").Append(r.TestSeconds)
                  .Append(" t=").Append(r.Time)
                  .Append(" T=").Append(r.T1.ToString("F0")).Append('/').Append(r.T2.ToString("F0"))
                  .Append('/').Append(r.T3.ToString("F0")).Append('/').Append(r.T4.ToString("F0"))
                  .Append('/').Append(r.T5.ToString("F0")).Append('/').Append(r.T6.ToString("F0"))
                  .Append('/').Append(r.T7.ToString("F0"))
                  .Append(" 水=").Append(r.WaterIn.ToString("F1")).Append('/').Append(r.WaterOut.ToString("F1"))
                  .Append('/').Append(r.WaterRate.ToString("F2"))
                  .Append(" 热=").Append(r.HeatRate.ToString("F2")).Append('/').Append(r.HeatFlux.ToString("F2"))
                  .Append(" 流=").Append(r.Pressure.ToString("F2")).Append('/').Append(r.FluidTemp.ToString("F1"))
                  .Append('/').Append(r.Flow.ToString("F2"))
                  .AppendLine();
            }
            RawText.Text = sb.ToString();

            RawExportBtn.IsEnabled = true;
            RawMoreBtn.Visibility = shown < total ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>「加载更多」：只是把显示行数往上加，全量早就在内存里，不读盘。</summary>
        private void LoadMoreRaw(object s, RoutedEventArgs e)
        {
            if (_display.Count == 0) return;
            _rawTake += RawPageSize;
            RenderRaw();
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
            _rawTake = RawPageSize;
            Fill();
        }

        private void OpenReport(object s, RoutedEventArgs e)
            => ReportService.OpenFolder(ReportService.ReportDir, out _);

        private void OpenData(object s, RoutedEventArgs e)
            => ReportService.OpenFolder(ReportService.DataDir, out _);

        private void OpenFile(object s, RoutedEventArgs e)
        {
            if ((s as Button)?.Tag is not string path || !File.Exists(path)) return;
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
    }
}
