using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using WpfAppUI.Controls.Ui;
using WpfAppUI.Services;

namespace WpfAppUI.Views
{
    /// <summary>
    /// 结果页（原型 exp/result 的骨架，2026-12-24 批 2-B-4）。
    ///
    /// 口径（用户 2026-12-23 定）：结果页“哪个简单用哪个，把报告信息简单列出来就行只读，
    /// 或者直接贴报告也行”。所以本页：
    ///   - 全部只读，不改任何业务值，也不重算报告口径（报告里的数字仍由 ReportService 生成）；
    ///   - 四格关键值取本轮样品数据（平均热流速率 / 峰值温度 / 七路平均 / 行数）；
    ///   - 试验信息与边界条件读 BasicInfo / Cond 的当前值；
    ///   - 文件区扫 Ui\data\RYREPT2 与 RYDATA，列与样品名相关的文件（没匹配就列最近的），点「打开」直接开文件。
    /// </summary>
    public partial class PageResult : Page
    {
        private string _item = "hose";
        private ExpHeadBinder? _head;
        private readonly ObservableCollection<ResultFile> _files = new();

        /// <summary>文件区的一行：文件名、类别、时间、绝对路径。</summary>
        public sealed class ResultFile
        {
            public string Name { get; init; } = "";
            public string Kind { get; init; } = "";
            public string Time { get; init; } = "";
            public string Path { get; init; } = "";
        }

        public PageResult()
        {
            InitializeComponent();
            FileList.ItemsSource = _files;
            Loaded += (_, _) =>
            {
                var it = AppHost.Current.Nav.Get("item");
                _item = string.IsNullOrEmpty(it) ? "hose" : it;
                ExpHead.TabClicked += OnExpTab;
                _head?.Dispose();
                _head = ExpHeadBinder.Attach(ExpHead, _item, "result");
                Fill();
                // 启动时直达本页可能早于 CoreBridge 从 IniSetting.ini 载入基本信息，
                // 第一次填充会看到空值；1 秒后再补一次，保证进页面看到的就是已载入的值。
                var once = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                once.Tick += (_, _) => { once.Stop(); if (IsLoaded) Fill(); };
                once.Start();
            };
            Unloaded += (_, _) =>
            {
                ExpHead.TabClicked -= OnExpTab;
                _head?.Dispose();
                _head = null;
            };
        }

        private void OnExpTab(object? sender, string tab)
            => ExpHeadBinder.Navigate(this, tab, _item, "PageResult");

        /// <summary>一次把本页所有只读值填好（进页面与点“重新读取”都走这里）。</summary>
        private void Fill()
        {
            var host = AppHost.Current;
            var basic = host.Env.BasicInfo;
            var cond = host.Cond;
            var rows = host.Flows.SampleRows;

            // ---- 四格关键值：只做展示统计，不改报告口径 ----
            var valid = rows.Where(r => r.HeatRate > 0 && double.IsFinite(r.HeatRate)).ToList();
            KpiRate.Text = valid.Count == 0 ? "—" : valid.Average(r => r.HeatRate).ToString("F2");
            KpiRows.Text = rows.Count.ToString();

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

            // ---- 试验信息（只读） ----
            KvSample.Text = Or(basic.SampleName);
            KvModel.Text = Or(basic.SpecModel);
            KvReportNo.Text = Or(basic.ReportNo);
            KvDevice.Text = Or(basic.DeviceNo);
            KvBasis.Text = Or(basic.TestBasis);
            KvFuel.Text = Or(basic.FuelType);
            KvAmbT.Text = AppendUnit(basic.AmbientTemp, "℃");
            KvAmbH.Text = AppendUnit(basic.AmbientHumidity, "%RH");
            KvDate.Text = Or(basic.TestDate);
            KvFire.Text = AppendUnit(basic.FireSeconds, "s");
            KvStages.Text = $"{cond.PreheatSeconds} s / {cond.TempHoldSeconds} s";
            KvHeatStage.Text = $"{cond.HeatHoldSeconds} s";

            // ---- 边界条件（只读） ----
            Cond1.Text = AppendUnit(cond.BC1, "m/s");
            Cond2.Text = AppendUnit(cond.BC2, "寸");
            Cond3.Text = AppendUnit(cond.BC3, "Hz");
            Cond4.Text = AppendUnit(cond.BC4, "mm");
            Cond5.Text = AppendUnit(cond.BC5, "g");
            Cond6.Text = AppendUnit(cond.BC6, "kPa");
            Cond7.Text = AppendUnit(cond.BC7, "L/min");
            Cond8.Text = AppendUnit(cond.BC8, "℃");
            Cond9.Text = AppendUnit(cond.BC9, "L/min");

            ScanFiles(basic.SampleName);

            var state = host.Engine.GetState("MAIN");
            HintText.Text = state.Phase switch
            {
                TestFlowPhase.Running or TestFlowPhase.Stopping => "本轮仍在运行，数值与文件每秒在变；结束后自动落报告。",
                TestFlowPhase.Done => "本轮已结束，报告与数据表已自动生成。",
                TestFlowPhase.Stopped or TestFlowPhase.FatalStop => "本轮已中断，按中断时的数据出报告（状态记为中断）。",
                _ => "尚未开始试验：下面是当前保存的信息与历史文件。"
            };
        }

        /// <summary>扫两处目录：优先列文件名里带样品名的，没有就列最近的 8 个。</summary>
        private void ScanFiles(string? sampleName)
        {
            _files.Clear();
            var key = (sampleName ?? "").Trim();
            var found = new List<ResultFile>();

            Collect(ReportService.ReportDir, "报告", key, found);
            Collect(ReportService.DataDir, "数据表", key, found);

            // 没匹配到就用最近文件兜底，避免页面空白。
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

        private void Refresh(object s, RoutedEventArgs e) => Fill();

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
