using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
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
            public bool Enabled { get; init; }
            public string Label => $"{Id}｜{Title}（{(Enabled ? "流程已启用" : "流程已禁用")}）";
        }

        private sealed class StepProgressItem
        {
            public string Index { get; init; } = "";
            public string Name { get; init; } = "";
            public string Detail { get; init; } = "";
            public string StatusLabel { get; init; } = "";
            public bool IsCompleted { get; init; }
            public Brush Background { get; init; } = Brushes.Transparent;
            public Brush Border { get; init; } = Brushes.Transparent;
            public Brush Accent { get; init; } = Brushes.Gray;
        }

        private static readonly Brush CompletedBackground = new SolidColorBrush(Color.FromRgb(234, 246, 237));
        private static readonly Brush CompletedBorder = new SolidColorBrush(Color.FromRgb(165, 212, 174));
        private static readonly Brush CompletedAccent = new SolidColorBrush(Color.FromRgb(46, 125, 69));
        private static readonly Brush CurrentBackground = new SolidColorBrush(Color.FromRgb(234, 242, 255));
        private static readonly Brush CurrentBorder = new SolidColorBrush(Color.FromRgb(143, 183, 240));
        private static readonly Brush CurrentAccent = new SolidColorBrush(Color.FromRgb(35, 104, 178));
        private static readonly Brush StoppingBackground = new SolidColorBrush(Color.FromRgb(255, 244, 223));
        private static readonly Brush StoppingBorder = new SolidColorBrush(Color.FromRgb(232, 196, 122));
        private static readonly Brush StoppingAccent = new SolidColorBrush(Color.FromRgb(169, 101, 0));
        private static readonly Brush FailedBackground = new SolidColorBrush(Color.FromRgb(253, 236, 236));
        private static readonly Brush FailedBorder = new SolidColorBrush(Color.FromRgb(231, 161, 161));
        private static readonly Brush FailedAccent = new SolidColorBrush(Color.FromRgb(179, 38, 30));
        private static readonly Brush PendingBackground = new SolidColorBrush(Color.FromRgb(243, 244, 246));
        private static readonly Brush PendingBorder = new SolidColorBrush(Color.FromRgb(216, 221, 227));
        private static readonly Brush PendingAccent = new SolidColorBrush(Color.FromRgb(119, 131, 145));

        private readonly DispatcherTimer _timer;
        private bool _stopRequested;
        private bool _refreshing;
        private bool _running;

        public PageAutoTest()
        {
            InitializeComponent();
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            _timer.Tick += async (_, _) => await RefreshAsync();
            Loaded += async (_, _) =>
            {
                _timer.Start();
                await RefreshAsync();
            };
            Unloaded += (_, _) => _timer.Stop();
        }

        private MainViewModel? Vm => DataContext as MainViewModel;

        private void FillFlows(JsonElement state)
        {
            if (CbFlows.Items.Count > 0) return;
            var list = new List<FlowItem>();
            if (state.TryGetProperty("flows", out var flows) && flows.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in flows.EnumerateArray())
                {
                    if (f.ValueKind != JsonValueKind.Object) continue;
                    var id = f.TryGetProperty("id", out var i) ? i.GetString() ?? "" : "";
                    if (id.Length == 0) continue;
                    var title = f.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
                    var enabled = f.TryGetProperty("enabled", out var flowEnabled) &&
                                  flowEnabled.ValueKind == JsonValueKind.True;
                    list.Add(new FlowItem { Id = id, Title = title, Enabled = enabled });
                }
            }
            CbFlows.ItemsSource = list;
            if (list.Count > 0) CbFlows.SelectedIndex = 0;
            TbSafety.Text = "流程由操作员手动点“开始”才执行，本身不含点火/喷油等危险动作；设备忙时启动会被拒绝。";
        }

        private async Task RefreshAsync()
        {
            if (_refreshing) return;
            _refreshing = true;
            try
            {
                var state = await CoreApi.RunAsync(CoreApi.AutoState);
                if (!IsLoaded) return;
                if (state is null)
                {
                    TbPhase.Text = "引擎未启动（点启动会提示原因）";
                    return;
                }
                if (CbFlows.Items.Count == 0) FillFlows(state.Value);

                string phase = "";
                int step = 0, stepCount = 0;
                long elapsed = 0;
                string stepName = "", reason = "", runFlowId = "";
                if (state.Value.TryGetProperty("run", out var run) && run.ValueKind == JsonValueKind.Object)
                {
                    phase = run.TryGetProperty("phase", out var p) ? p.GetString() ?? "" : "";
                    runFlowId = run.TryGetProperty("flowId", out var flowId) ? flowId.GetString() ?? "" : "";
                    step = run.TryGetProperty("step", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt32() : 0;
                    stepCount = run.TryGetProperty("stepCount", out var sc) && sc.ValueKind == JsonValueKind.Number
                        ? sc.GetInt32() : 0;
                    elapsed = run.TryGetProperty("elapsedMs", out var el) && el.ValueKind == JsonValueKind.Number
                        ? (long)el.GetDouble() : 0;
                    stepName = run.TryGetProperty("stepName", out var sn) ? sn.GetString() ?? "" : "";
                    reason = run.TryGetProperty("reason", out var rs) ? rs.GetString() ?? "" : "";
                }

                var running = phase == "Running" || phase == "Stopping";
                _running = running;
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
                TbPhase.Foreground = phase switch
                {
                    "Running" => Brushes.DodgerBlue,
                    "Stopping" or "Stopped" => Brushes.DarkOrange,
                    "Done" => Brushes.ForestGreen,
                    "FatalStop" => Brushes.Red,
                    _ => Brushes.Gray
                };

                // Keep the header compact; the configured content for every step is listed below.
                TbStep.Text = running || stopped
                    ? $"{step}/{stepCount}  {stepName}   已运行 {(elapsed / 1000.0):F1} s" + (reason.Length > 0 ? $"    {reason}" : "")
                    : "";
                UpdateStepProgress(state.Value, phase, runFlowId, step);

                // 只禁"这条流程正在跑"的启动按钮；停止永远可点（空闲点了只是没反应）。
                // 流程禁用/设备忙这些情况，让用户点了由引擎回话，界面不替他判断。
                BtnStart.IsEnabled = !running;
                if (stopped) _stopRequested = false;


                // 本次流程的数据 CSV（报告不在这里出：由界面按钮手动生成）
                string dataCsv = state.Value.TryGetProperty("dataCsv", out var dc) ? dc.GetString() ?? "" : "";
                TbDataCsv.Text = dataCsv;
            }
            finally
            {
                _refreshing = false;
            }
        }

        private void UpdateStepProgress(JsonElement state, string phase, string runFlowId, int currentStep)
        {
            var running = phase == "Running" || phase == "Stopping";
            var terminal = phase == "Done" || phase == "Stopped" || phase == "FatalStop";
            var selectedId = (CbFlows.SelectedItem as FlowItem)?.Id ?? "";
            var useLastRun = (running || terminal) &&
                             (running || string.Equals(selectedId, runFlowId, StringComparison.Ordinal));
            var flowId = useLastRun ? runFlowId : selectedId;
            JsonElement flow = default;
            var found = false;
            if (state.TryGetProperty("flows", out var flows) && flows.ValueKind == JsonValueKind.Array)
            {
                foreach (var candidate in flows.EnumerateArray())
                {
                    if (candidate.ValueKind == JsonValueKind.Object &&
                        candidate.TryGetProperty("id", out var id) &&
                        string.Equals(id.GetString(), flowId, StringComparison.Ordinal))
                    {
                        flow = candidate;
                        found = true;
                        break;
                    }
                }
            }

            var rows = new List<StepProgressItem>();
            if (found && flow.TryGetProperty("stepDetails", out var details) &&
                details.ValueKind == JsonValueKind.Array)
            {
                var showRunState = useLastRun && string.Equals(flowId, runFlowId, StringComparison.Ordinal);
                var index = 0;
                foreach (var step in details.EnumerateArray())
                {
                    index++;
                    var completed = showRunState &&
                                    (phase == "Done" || (currentStep > 0 && index < currentStep));
                    var current = showRunState && currentStep == index &&
                                  (running || phase == "Stopped" || phase == "FatalStop");
                    var status = completed ? "Completed"
                        : current && phase == "Stopping" ? "Stopping"
                        : current && phase == "Stopped" ? "Stopped"
                        : current && phase == "FatalStop" ? "Failed"
                        : current ? "Current"
                        : "Pending";
                    rows.Add(CreateProgressItem(index, step, status));
                }
            }

            StepsProgress.ItemsSource = rows;
            StepsProgress.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            TbProgressEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            TbProgressEmpty.Text = found
                ? "当前流程尚未配置步骤，请先到“流程配置”添加步骤。"
                : "暂无流程步骤信息。";

            var max = Math.Max(1, rows.Count);
            PbStepProgress.Maximum = max;
            var completedCount = 0;
            foreach (var row in rows)
                if (row.IsCompleted) completedCount++;
            if (useLastRun && phase == "Done") completedCount = rows.Count;
            PbStepProgress.Value = Math.Min(completedCount, max);
        }

        private static StepProgressItem CreateProgressItem(int index, JsonElement step, string status)
        {
            var name = step.TryGetProperty("name", out var nameValue) ? nameValue.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(name)) name = $"步骤 {index}";
            var detailParts = new List<string>();
            var description = step.TryGetProperty("description", out var descriptionValue)
                ? descriptionValue.GetString() ?? "" : "";
            if (!string.IsNullOrWhiteSpace(description))
                detailParts.Add("说明：" + description);
            var waitMs = step.TryGetProperty("waitMs", out var waitValue) &&
                         waitValue.ValueKind == JsonValueKind.Number ? waitValue.GetInt32() : 0;
            var waitIni = step.TryGetProperty("waitIni", out var waitIniValue) ? waitIniValue.GetString() ?? "" : "";
            var waitScale = step.TryGetProperty("waitScale", out var scaleValue) &&
                            scaleValue.ValueKind == JsonValueKind.Number ? scaleValue.GetDouble() : 1.0;
            if (waitMs > 0)
            {
                var waitDescription = "等待 " + FormatDuration(waitMs);
                if (!string.IsNullOrWhiteSpace(waitIni))
                    waitDescription += $"（INI {waitIni} × {waitScale.ToString("0.##", CultureInfo.InvariantCulture)}）";
                detailParts.Add(waitDescription);
            }
            else if (!string.IsNullOrWhiteSpace(waitIni))
            {
                detailParts.Add($"INI 时长键 {waitIni} × {waitScale.ToString("0.##", CultureInfo.InvariantCulture)}（解析时长 0）");
            }
            else
            {
                detailParts.Add("不等待");
            }

            var action = step.TryGetProperty("act", out var actionValue) ? actionValue.GetString() ?? "" : "";
            if (!string.IsNullOrWhiteSpace(action))
                detailParts.Add("动作 " + DescribeAction(action));

            var hasValue = step.TryGetProperty("value", out var value);
            if (hasValue)
                detailParts.Add("数据值 " + FormatWord(value));

            var batch = step.TryGetProperty("batch", out var batchValue) &&
                        batchValue.ValueKind == JsonValueKind.True;
            var hasWords = false;
            if (step.TryGetProperty("words", out var words) && words.ValueKind == JsonValueKind.Array)
            {
                hasWords = words.GetArrayLength() > 0;
                var values = new List<string>();
                foreach (var word in words.EnumerateArray())
                {
                    if (values.Count == 8) break;
                    values.Add(FormatWord(word));
                }
                var suffix = words.GetArrayLength() > values.Count ? $"… 共 {words.GetArrayLength()} 项" : "";
                detailParts.Add("批量数据 [" + string.Join(", ", values) + suffix + "]");
            }
            else if (batch)
            {
                detailParts.Add("批量模式");
            }

            var hasCondition = step.TryGetProperty("expect", out var expect) &&
                               expect.ValueKind == JsonValueKind.Object;
            if (hasCondition)
            {
                var channel = expect.TryGetProperty("channel", out var channelValue) ? channelValue.GetString() ?? "" : "";
                var min = expect.TryGetProperty("min", out var minValue) ? minValue.GetDouble() : 0;
                var max = expect.TryGetProperty("max", out var maxValue) ? maxValue.GetDouble() : 0;
                var timeout = expect.TryGetProperty("timeoutMs", out var timeoutValue) ? timeoutValue.GetInt32() : 0;
                var condition = $"条件 {channel}：{min.ToString("0.##", CultureInfo.InvariantCulture)}～{max.ToString("0.##", CultureInfo.InvariantCulture)}";
                if (timeout > 0) condition += "，超时 " + FormatDuration(timeout);
                detailParts.Add(condition);
            }
            else
            {
                detailParts.Add("无条件");
            }
            if (string.IsNullOrWhiteSpace(action) && !hasValue && !hasWords && !batch)
                detailParts.Add("仅等待/条件判断，无设备动作");

            var (background, border, accent, label) = status switch
            {
                "Completed" => (CompletedBackground, CompletedBorder, CompletedAccent, "已完成"),
                "Current" => (CurrentBackground, CurrentBorder, CurrentAccent, "进行中"),
                "Stopping" => (StoppingBackground, StoppingBorder, StoppingAccent, "收尾中"),
                "Stopped" => (StoppingBackground, StoppingBorder, StoppingAccent, "已中止"),
                "Failed" => (FailedBackground, FailedBorder, FailedAccent, "异常"),
                _ => (PendingBackground, PendingBorder, PendingAccent, "待执行")
            };
            return new StepProgressItem
            {
                Index = index.ToString(CultureInfo.InvariantCulture),
                Name = name,
                Detail = string.Join("  ·  ", detailParts),
                StatusLabel = label,
                IsCompleted = status == "Completed",
                Background = background,
                Border = border,
                Accent = accent
            };
        }

        private static string FormatDuration(int milliseconds) =>
            milliseconds >= 1000
                ? (milliseconds / 1000.0).ToString("0.##", CultureInfo.InvariantCulture) + " 秒"
                : milliseconds.ToString(CultureInfo.InvariantCulture) + " 毫秒";

        private static string FormatWord(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Number &&
                value.TryGetUInt32(out var number) && number <= ushort.MaxValue)
                return number.ToString("X4", CultureInfo.InvariantCulture);
            if (value.ValueKind == JsonValueKind.String &&
                uint.TryParse(value.GetString(), NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture, out number) && number <= ushort.MaxValue)
                return number.ToString("X4", CultureInfo.InvariantCulture);
            return value.ToString();
        }

        private static string DescribeAction(string action)
        {
            var display = action.ToUpperInvariant() switch
            {
                "OUT1_ON" => "开启供气输出（OUT1_ON）",
                "OUT1_OFF" => "关闭供气输出（OUT1_OFF）",
                "OUT2_ON" => "点火（OUT2_ON）",
                "OUT2_OFF" => "熄火（OUT2_OFF）",
                "OUT3_ON" => "开启输出3（OUT3_ON）",
                "OUT3_OFF" => "关闭输出3（OUT3_OFF）",
                "START_TEST" => "开始测试会话（START_TEST）",
                "TEST_END" => "结束测试（TEST_END）",
                "STOP_TEST" => "停止测试并返回原点（STOP_TEST）",
                "SEND_POSITION" => "发送定位参数（SEND_POSITION）",
                "MODE_TEMP_CAL" => "切换到温度校准（MODE_TEMP_CAL）",
                "MODE_HEAT_CAL" => "切换到热流校准（MODE_HEAT_CAL）",
                "MODE_SAMPLE_TEST" => "切换到样品测试（MODE_SAMPLE_TEST）",
                _ => action
            };
            return display;
        }

        private async void BtnStart_Click(object sender, RoutedEventArgs e)
        {
            if (CbFlows.SelectedItem is not FlowItem item)
            {
                TbDetail.Text = "没有可运行的流程。";
                return;
            }
            if (!item.Enabled)
            {
                TbDetail.Text = "此流程已禁用，请先在“流程配置”中启用。";
                return;
            }
            _stopRequested = false;
            await UiCommandRunner.RunAsync(BtnStart, Vm, async () =>
            {
                var result = await CoreApi.RunAsync(() =>
                {
                    var ok = CoreApi.AutoStart(item.Id, out var detail);
                    return (ok, detail);
                });
                if (!IsLoaded) return;
                if (!result.ok)
                {
                    // Queue full/timeout/already running: report only the busy reason.
                    TbDetail.Text = result.detail;
                    Vm?.AppendLog($"自动化启动失败：{result.detail}");
                    return;
                }
                TbDetail.Text = $"已启动 {item.Label}";
                Vm?.AppendLog($"自动化启动：{item.Label}");
            });
            if (IsLoaded) await RefreshAsync();
        }

        private async void BtnStop_Click(object sender, RoutedEventArgs e)
        {
            // 停止永远可点，不灰：正在跑就真停；没在跑就什么也没发生。
            _stopRequested = true;
            TbPhase.Text = "停止中…";
            var accepted = await UiCommandRunner.RunAsync(BtnStop, Vm, async () =>
            {
                await CoreApi.RunAsync(() => { CoreApi.AutoStop(); return true; });
                Vm?.AppendLog("自动化：已请求停止（收尾完成后按钮恢复）");
            }, safetyCommand: true);
            if (!accepted)
            {
                _stopRequested = false;
                await RefreshAsync();
            }
        }

        private void CbFlows_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CbFlows.SelectedItem is FlowItem item)
            {
                TbDetail.Text = item.Label;
                BtnStart.IsEnabled = !_running;
            }
        }
    }
}
