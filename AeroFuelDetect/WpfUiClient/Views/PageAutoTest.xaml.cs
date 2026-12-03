using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WpfAppUI.Interop;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Views
{
    /// <summary>
    /// 自动化测试页：只负责"选流程 / 开始 / 停止 / 看进度"。
    /// 流程内容（步骤、等待、动作名）全在 C++ 侧 config\auto_flows.json，这里不认识任何寄存器。
    ///
    /// 停止按钮状态机（与 C++ 的 FlowRunner 对应）：
    ///   空闲 → 开始可用、停止灰
    ///   运行 → 开始灰、停止可用；按下立刻变灰并显示"停止中…"（请求已经发出去了，不会重发）
    ///   收尾完成（Done / Stopped / FatalStop）→ 停止灰、开始恢复可用
    /// </summary>
    public partial class PageAutoTest : Page
    {
        private sealed class FlowItem
        {
            public string Id { get; init; } = "";
            public string Title { get; init; } = "";
            public string Label => $"{Id}｜{Title}";
        }

        private readonly DispatcherTimer _timer;
        private bool _stopRequested;

        public PageAutoTest()
        {
            InitializeComponent();
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _timer.Tick += (_, _) => Refresh();
            Loaded += (_, _) =>
            {
                FillFlows();
                _timer.Start();
                Refresh();
            };
            Unloaded += (_, _) => _timer.Stop();
        }

        private MainViewModel? Vm => DataContext as MainViewModel;

        private void FillFlows()
        {
            if (CbFlows.Items.Count > 0) return;
            var state = CoreApi.AutoState();
            if (state is null)
            {
                TbDetail.Text = "引擎未启动：流程表读不到。";
                return;
            }
            var list = new List<FlowItem>();
            if (state.Value.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.False)
            {
                TbDetail.Text = "自动化未启用：config\\auto_flows.json 的 enabled 为 false。";
                return;
            }
            if (state.Value.TryGetProperty("flows", out var flows) && flows.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in flows.EnumerateArray())
                {
                    if (f.ValueKind != JsonValueKind.Object) continue;
                    var id = f.TryGetProperty("id", out var i) ? i.GetString() ?? "" : "";
                    if (id.Length == 0) continue;
                    var title = f.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
                    list.Add(new FlowItem { Id = id, Title = title });
                }
            }
            CbFlows.ItemsSource = list;
            if (list.Count > 0) CbFlows.SelectedIndex = 0;
        }

        private void Refresh()
        {
            // 引擎可能在页面打开之后才起来：流程表空就再试一次
            if (CbFlows.Items.Count == 0) FillFlows();
            var state = CoreApi.AutoState();
            if (state is null)
            {
                TbPhase.Text = "引擎未启动";
                BtnStart.IsEnabled = false;
                BtnStop.IsEnabled = false;
                return;
            }

            string phase = "";
            int step = 0, stepCount = 0;
            long elapsed = 0;
            string stepName = "", reason = "";
            if (state.Value.TryGetProperty("run", out var run) && run.ValueKind == JsonValueKind.Object)
            {
                phase = run.TryGetProperty("phase", out var p) ? p.GetString() ?? "" : "";
                step = run.TryGetProperty("step", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt32() : 0;
                stepCount = run.TryGetProperty("stepCount", out var sc) && sc.ValueKind == JsonValueKind.Number
                    ? sc.GetInt32() : 0;
                elapsed = run.TryGetProperty("elapsedMs", out var el) && el.ValueKind == JsonValueKind.Number
                    ? (long)el.GetDouble() : 0;
                stepName = run.TryGetProperty("stepName", out var sn) ? sn.GetString() ?? "" : "";
                reason = run.TryGetProperty("reason", out var rs) ? rs.GetString() ?? "" : "";
            }

            var running = phase == "Running" || phase == "Stopping";
            var stopped = phase == "Done" || phase == "Stopped" || phase == "FatalStop";

            TbPhase.Text = phase switch
            {
                "Running" => "运行中",
                "Stopping" => _stopRequested ? "停止中…" : "收尾中…",
                "Done" => "已完成",
                "Stopped" => "已停止",
                "FatalStop" => "强制停止（收尾未完成，请人工确认设备状态）",
                _ => "空闲"
            };
            if (phase == "FatalStop") TbPhase.Foreground = System.Windows.Media.Brushes.Red;

            // 进度：只显示当前步骤名与第几步，不显示具体报文
            TbStep.Text = running || stopped
                ? $"{step}/{stepCount}  {stepName}   已运行 {(elapsed / 1000.0):F1} s" + (reason.Length > 0 ? $"    {reason}" : "")
                : "";

            // 按钮三态：运行中停止可点；点过就灰到底；收尾完成再恢复开始
            BtnStart.IsEnabled = !running;
            BtnStop.IsEnabled = running && !_stopRequested;
            // 一次只跑一条：运行期间流程下拉锁住，避免"连点两条"
            CbFlows.IsEnabled = !running;
            if (stopped) _stopRequested = false;

            // 本次流程的数据与报告（C++ 侧在流程结束回调里生成，界面只显示路径）
            string dataCsv = state.Value.TryGetProperty("dataCsv", out var dc) ? dc.GetString() ?? "" : "";
            string rpt = state.Value.TryGetProperty("reportPath", out var rp) ? rp.GetString() ?? "" : "";
            string rptErr = state.Value.TryGetProperty("reportError", out var re) ? re.GetString() ?? "" : "";
            TbDataCsv.Text = dataCsv;
            TbReport.Text = rpt;
            TbReportErr.Text = rptErr.Length > 0 ? "报告未生成：" + rptErr : "";
        }

        private void BtnStart_Click(object sender, RoutedEventArgs e)
        {
            if (CbFlows.SelectedItem is not FlowItem item)
            {
                TbDetail.Text = "没有可运行的流程。";
                return;
            }
            _stopRequested = false;
            if (!CoreApi.AutoStart(item.Id, out var detail))
            {
                // 队列满/超时/已有流程在跑：只报"设备忙"，不给步数
                TbDetail.Text = detail;
                Vm?.AppendLog($"自动化启动失败：{detail}");
                Refresh();
                return;
            }
            TbDetail.Text = $"已启动 {item.Label}";
            Vm?.AppendLog($"自动化启动：{item.Label}");
            BtnStart.IsEnabled = false;
            BtnStop.IsEnabled = true;
            Refresh();
        }

        private void BtnStop_Click(object sender, RoutedEventArgs e)
        {
            // 点下即灰：请求只发一次，后面的收尾由 auto 线程负责
            BtnStop.IsEnabled = false;
            _stopRequested = true;
            TbPhase.Text = "停止中…";
            CoreApi.AutoStop();
            Vm?.AppendLog("自动化：已请求停止（收尾完成后按钮恢复）");
        }

        private void CbFlows_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CbFlows.SelectedItem is FlowItem item) TbDetail.Text = item.Label;
        }
    }
}
