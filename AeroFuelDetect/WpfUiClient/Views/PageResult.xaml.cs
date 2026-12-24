// =============================================================================
// PageResult：结果页（按试验实例取数，2026-12-24 批 6-3）
//   口径（用户 2026-12-23 / 2026-12-24 定）：
//     - 全部只读，不改任何业务值，也不重算报告口径（报告里的数字仍由 ReportService 生成）；
//     - 有 run= 参数就按那条实例取数（run.json 元信息 + raw.jsonl 过程数据），
//       没有就退回「进行中 / 最近一条」；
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
using WpfAppUI.Controls.Ui;
using WpfAppUI.Services;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Views
{
    public partial class PageResult : Page
    {
        private const int RawPageSize = 200;

        private string _item = "hose";
        private string _runId = "";
        private TestRun? _run;
        private ExpHeadBinder? _head;

        /// <summary>本页已读进来的过程数据行（原始数据区与 KPI 共用一份）。</summary>
        private List<SampleRow> _rawRows = new();
        private int _rawTotal;
        private int _rawTake = RawPageSize;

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
            Loaded += (_, _) =>
            {
                var it = AppHost.Current.Nav.Get("item");
                _item = string.IsNullOrEmpty(it) ? "hose" : it;
                _runId = AppHost.Current.Nav.Get("run");
                ExpHead.TabClicked += OnExpTab;
                _head?.Dispose();
                _head = ExpHeadBinder.Attach(ExpHead, _item, "result");
                _rawTake = RawPageSize;
                Fill();
                // 启动时直达本页可能早于 CoreBridge 从 IniSetting.ini 载入基本信息，
                // 第一次填充会看到空值；ini 载入完成后再补一次，保证进页面看到的就是已载入的值。
                AppHost.Current.Bridge.IniLoaded -= OnIniLoaded;
                AppHost.Current.Bridge.IniLoaded += OnIniLoaded;
            };
            Unloaded += (_, _) =>
            {
                ExpHead.TabClicked -= OnExpTab;
                _head?.Dispose();
                _head = null;
                AppHost.Current.Bridge.IniLoaded -= OnIniLoaded;
            };
        }

        private void OnIniLoaded() => Fill();

        private void OnExpTab(object? sender, string tab)
            => ExpHeadBinder.Navigate(this, tab, _item, "PageResult", _runId);

        /// <summary>当前这条实例：导航带了 run= 就按编号找，否则取进行中/最近一条。</summary>
        private TestRun? ResolveRun()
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

            // ---- 过程数据：有实例就读它自己的 raw.jsonl，没有就退回实时表 ----
            _rawRows = _run is null
                ? host.Flows.SampleRows.ToList()
                : host.Runs.ReadRawRows(_run.RunId, _rawTake, out _rawTotal);
            if (_run is null) _rawTotal = _rawRows.Count;
            RenderRaw();

            // ---- 四格关键值：只做展示统计，不改报告口径 ----
            var rows = _rawRows;
            var valid = rows.Where(r => r.HeatRate > 0 && double.IsFinite(r.HeatRate)).ToList();
            KpiRate.Text = valid.Count == 0 ? "—" : valid.Average(r => r.HeatRate).ToString("F2");
            KpiRows.Text = _rawTotal.ToString();

            var peak = double.MinValue;
            var peakCh = "";
            foreach (var r in rows)
            {
                var vals = new[] { r.T1, r.T2, r.T3, r.T4, r.T5, r.T6, r.T7 };
                for (var i = 0; i < vals.Length; i++)
                {
                    if (!double.IsFinite(vals[i]) || vals[i] <= peak) continue;
                    peak = vals[i];
                    peakCh = $"T{i + 1}";
                }
            }
            KpiPeak.Text = peak == double.MinValue ? "—" : peak.ToString("F2");
            KpiPeakCh.Text = peakCh.Length == 0 ? "T1–T7" : peakCh;

            KpiMean.Text = rows.Count == 0
                ? "—"
                : rows.Average(r => (r.T1 + r.T2 + r.T3 + r.T4 + r.T5 + r.T6 + r.T7) / 7.0).ToString("F2");

            // ---- 试验信息：优先这条实例自己的 basic 快照，没有实例才退回当前表单值 ----
            var b = host.Env.BasicInfo;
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
            KvFire.Text = AppendUnit(Bv("SCANSHUC40", b.FireSeconds), "s");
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

            ScanFiles(KvSample.Text);

            if (_run is not null)
            {
                HintText.Text = _run.State switch
                {
                    RunState.Running => "这条试验仍在运行：过程数据每秒在追加，报告结束后自动生成。",
                    RunState.New => "这条试验还没开始：下面是填好的信息和空的过程数据。",
                    RunState.Completed => $"这条试验已完成（时长 {_run.DurationText}），报告与原始数据都在实例目录里。",
                    RunState.Aborted => $"这条试验已中止（时长 {_run.DurationText}），按中断时的数据留档。",
                    _ => $"这条试验已中断（时长 {_run.DurationText}），是上次异常退出留下的数据。"
                };
                return;
            }

            var state = host.Engine.GetState("MAIN");
            HintText.Text = state.Phase switch
            {
                TestFlowPhase.Running or TestFlowPhase.Stopping => "本轮仍在运行，数值与文件每秒在变；结束后自动落报告。",
                TestFlowPhase.Done => "本轮已结束，报告与数据表已自动生成。",
                TestFlowPhase.Stopped or TestFlowPhase.FatalStop => "本轮已中断，按中断时的数据出报告（状态记为中断）。",
                _ => "还没有任何试验实例：下面是当前保存的信息与历史文件。"
            };
        }

        /// <summary>原始数据区：一秒一行、等宽字体，只展示已读进来的行。</summary>
        private void RenderRaw()
        {
            RawSub.Text = _run is null
                ? $"{(_rawTotal > 0 ? "实时表" : "无数据")} · {_rawTotal} 行"
                : $"runs\\{_run.RunId}\\raw.jsonl · 已读 {_rawRows.Count} / {_rawTotal} 行";

            if (_rawRows.Count == 0)
            {
                RawText.Text = "—";
                RawMoreBtn.Visibility = Visibility.Collapsed;
                RawExportBtn.IsEnabled = false;
                return;
            }

            var sb = new StringBuilder();
            foreach (var r in _rawRows)
            {
                // 紧凑一行（等宽字体）：s 测试秒 / t 时刻 / T 七路 / 水 进·出·速率 / 热 速率·通量 / 流 压力·温度·流量
                var line = string.Join(" ", new[]
                {
                    $"s={r.TestSeconds}",
                    $"t={r.Time}",
                    $"T={r.T1:F0}/{r.T2:F0}/{r.T3:F0}/{r.T4:F0}/{r.T5:F0}/{r.T6:F0}/{r.T7:F0}",
                    $"水={r.WaterIn:F1}/{r.WaterOut:F1}/{r.WaterRate:F2}",
                    $"热={r.HeatRate:F2}/{r.HeatFlux:F2}",
                    $"流={r.Pressure:F2}/{r.FluidTemp:F1}/{r.Flow:F2}"
                });
                sb.AppendLine(line);
            }
            RawText.Text = sb.ToString();

            RawExportBtn.IsEnabled = true;
            RawMoreBtn.Visibility = _rawRows.Count < _rawTotal ? Visibility.Visible : Visibility.Collapsed;
        }

        private void LoadMoreRaw(object s, RoutedEventArgs e)
        {
            if (_run is null) return;
            _rawTake += RawPageSize;
            _rawRows = AppHost.Current.Runs.ReadRawRows(_run.RunId, _rawTake, out _rawTotal);
            RenderRaw();
        }

        /// <summary>把这条实例的过程数据导出一份 xlsx（走既有数据表导出，不另起格式）。</summary>
        private void ExportRaw(object s, RoutedEventArgs e)
        {
            if (_run is null)
            {
                HintText.Text = "没有试验实例，原始数据没有可导出的内容。";
                return;
            }
            var rows = AppHost.Current.Runs.ReadRawRows(_run.RunId, int.MaxValue, out var total);
            if (rows.Count == 0)
            {
                HintText.Text = "这条实例还没有过程数据可导出。";
                return;
            }
            var (ok, path, error) = ReportService.ExportTable(rows, "data", "原始数据_" + _run.RunId);
            HintText.Text = ok
                ? $"已导出原始数据：{Path.GetFileName(path)}（{total} 行）"
                : "导出失败：" + error;
        }

        /// <summary>打开这条实例的目录（run.json + raw.jsonl 都在这里）。</summary>
        private void OpenRunDir(object s, RoutedEventArgs e)
        {
            if (_run is null) return;
            var dir = RunStore.RunDir(_run.RunId);
            try
            {
                if (!Directory.Exists(dir)) { HintText.Text = "实例目录不存在：" + dir; return; }
                Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + RunStore.JsonPath(_run.RunId) + "\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                HintText.Text = "打开实例目录失败：" + ex.Message;
            }
        }

        /// <summary>文件区：先列这条实例的报告与过程数据，再按样品名补 RYREPT2 / RYDATA 的历史文件。</summary>
        private void ScanFiles(string? sampleName)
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
                        Name = info.Name, Kind = "本实例报告",
                        Time = info.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"), Path = info.FullName
                    });
                }
                var raw = RunStore.RawPath(_run.RunId);
                if (File.Exists(raw))
                {
                    var info = new FileInfo(raw);
                    found.Add(new ResultFile
                    {
                        Name = info.Name, Kind = "过程数据",
                        Time = info.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"), Path = info.FullName
                    });
                }
            }

            var key = (sampleName ?? "").Trim();
            Collect(ReportService.ReportDir, "报告", key, found);
            Collect(ReportService.DataDir, "数据表", key, found);

            // 没匹配到就用最近文件兜底，避免页面空白（旧数据用户会自己删，这里只做兜底）。
            if (found.Count == 0)
            {
                Collect(ReportService.ReportDir, "报告", "", found);
                Collect(ReportService.DataDir, "数据表", "", found);
            }

            found.Sort((a, b) => string.CompareOrdinal(b.Time, a.Time));
            foreach (var f in found.Take(10)) _files.Add(f);

            FileEmpty.Visibility = _files.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            FileSub.Text = $"RYREPT2 / RYDATA · 共 {_files.Count} 个";
        }

        private static void Collect(string dir, string kind, string key, List<ResultFile> into)
        {
            try
            {
                if (!Directory.Exists(dir)) return;
                foreach (var path in Directory.GetFiles(dir, "*.xlsx"))
                {
                    var name = Path.GetFileName(path);
                    if (key.Length > 0 && !name.Contains(key, StringComparison.OrdinalIgnoreCase)) continue;
                    var info = new FileInfo(path);
                    into.Add(new ResultFile
                    {
                        Name = name,
                        Kind = kind,
                        Time = info.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"),
                        Path = path
                    });
                }
            }
            catch (Exception)
            {
                // 目录读不到（权限/占用）时只是少几行文件，不影响页面其余部分。
            }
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
