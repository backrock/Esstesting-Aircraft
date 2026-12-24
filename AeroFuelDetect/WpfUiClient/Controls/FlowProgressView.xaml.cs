using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using WpfAppUI.Services;

namespace WpfAppUI.Controls
{
    /// <summary>
    /// 只读流程进度：流程状态由 WPF 的 TestFlowEngine 维护，这里不启动流程、不下发任何帧。
    /// 显示给设备操作员看，步骤名统一换成通俗说法（不带 0096 / DM0018 这类编号）。
    /// 设备迟迟不反馈到位时，等待这一步会显示“标记已到位”按钮人工放行；过步自动隐藏。
    /// </summary>
    public partial class FlowProgressView : UserControl
    {
        private sealed class StepItem
        {
            public string Index { get; init; } = "";
            public string Name { get; init; } = "";
            public string Status { get; init; } = "";
            public Brush Accent { get; init; } = Brushes.Gray;
            public Brush NameBrush { get; init; } = Brushes.DimGray;
            public FontWeight NameWeight { get; init; } = FontWeights.Normal;
        }

        /// <summary>
        /// 取主题令牌画刷（颜色全部由主题库的 Tokens 定义，代码里不再写死任何色值）。
        /// 每次刷新都取，切主题后下一帧就跟上；主题未加载时退为灰色，不会崩。
        /// </summary>
        private static Brush Token(string key)
        {
            if (Application.Current?.TryFindResource(key) is Brush b) return b;
            return Brushes.Gray;
        }

        // 步骤原名 → 现场能看懂的说法。查不到就用原名（去掉尾部的四位编号）。
        private static readonly Dictionary<string, string> Friendly = new(StringComparer.Ordinal)
        {
            ["开始试验"] = "开始试验",
            ["预热 300 s"] = "预热 5 分钟",
            ["温度校准 0096"] = "切到温度校准",
            ["温度校准定位 0096"] = "移动到温度校准位",
            ["热流校准 0097"] = "切到热流校准",
            ["热流校准定位 0097"] = "移动到热流校准位",
            ["样品测试 0098"] = "切到样品测试",
            ["回热流校准 0097"] = "回到热流校准位",
            ["回温度校准 0096"] = "回到温度校准位",
            ["停止 / 回原点 001F"] = "停止并回原点",
            ["温度段 300 s"] = "温度段保温 5 分钟",
            ["热流段 300 s"] = "热流段保温 5 分钟",
            ["样品段（按试验时长）"] = "样品段运行（按设定时长）",
            ["预燃等待（页面配置）"] = "预燃等待（按页面设定）",
            ["燃烧计时（页面配置）"] = "燃烧计时（按页面设定）",
            ["等 DM0018 十位（温度到位）"] = "等设备温度位到位",
            ["等 DM0018 百位（热流到位）"] = "等设备热流位到位",
            ["等 DM0018 千位（样品到位）"] = "等设备样品位到位",
            ["结算热电偶平均值"] = "结算热电偶平均值（定格 120 秒均值）"
        };

        private readonly DispatcherTimer _timer;
        private bool _refreshing;

        public static readonly DependencyProperty FlowIdProperty =
            DependencyProperty.Register(nameof(FlowId), typeof(string), typeof(FlowProgressView),
                new PropertyMetadata("", OnFlowIdChanged));

        public string FlowId
        {
            get => (string)GetValue(FlowIdProperty);
            set => SetValue(FlowIdProperty, value);
        }

        /// <summary>是否显示控件自己的卡头（标题 / 流程名 / 当前步骤 / 副行）。
        /// 原型 exp/run 的「段内步骤」卡头由页面画，页面传 False 只留步骤区。</summary>
        public static readonly DependencyProperty ShowHeaderProperty =
            DependencyProperty.Register(nameof(ShowHeader), typeof(bool), typeof(FlowProgressView),
                new PropertyMetadata(true, (d, _) => ((FlowProgressView)d).ApplyShowHeader()));

        public bool ShowHeader
        {
            get => (bool)GetValue(ShowHeaderProperty);
            set => SetValue(ShowHeaderProperty, value);
        }

        /// <summary>分段显示标签（「1 / 3」）。只有多段流程才非空，页面卡头右上角用它。</summary>
        public static readonly DependencyProperty SegmentLabelProperty =
            DependencyProperty.Register(nameof(SegmentLabel), typeof(string), typeof(FlowProgressView),
                new PropertyMetadata(""));

        public string SegmentLabel
        {
            get => (string)GetValue(SegmentLabelProperty);
            set => SetValue(SegmentLabelProperty, value);
        }

        private void ApplyShowHeader()
            => HeaderHost.Visibility = ShowHeader ? Visibility.Visible : Visibility.Collapsed;

        public FlowProgressView()
        {
            InitializeComponent();
            ApplyShowHeader();
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += async (_, _) => await RefreshAsync();
            Loaded += async (_, _) => { _timer.Start(); await RefreshAsync(); };
            Unloaded += (_, _) => _timer.Stop();
        }

        private static void OnFlowIdChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is FlowProgressView view && view.IsLoaded)
                _ = view.RefreshAsync();
        }

        private static string ShownName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return raw;
            if (Friendly.TryGetValue(raw, out var friendly)) return friendly;

            // 兜底：去掉结尾的四位十六进制指令号（如 “温度校准 0096” → “温度校准”）。
            var trimmed = raw.TrimEnd();
            var space = trimmed.LastIndexOf(' ');
            if (space > 0)
            {
                var tail = trimmed.Substring(space + 1);
                if (tail.Length == 4 && int.TryParse(tail, System.Globalization.NumberStyles.HexNumber, null, out _))
                    return trimmed.Substring(0, space);
            }
            return raw;
        }

        private static string Elapsed(long ms)
        {
            if (ms <= 0) return "00:00";
            var t = TimeSpan.FromMilliseconds(ms);
            return t.TotalHours >= 1
                ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}"
                : $"{t.Minutes:00}:{t.Seconds:00}";
        }

        // 流程步骤的英文说法（只在英文模式用；中文模式一律返回原串）。
        private static readonly Dictionary<string, string> EnSteps = new(StringComparer.Ordinal)
        {
            ["开始试验"] = "Start test",
            ["预热 5 分钟"] = "Preheat 5 min",
            ["切到温度校准"] = "Switch to temp calibration",
            ["移动到温度校准位"] = "Move to temp-cal position",
            ["切到热流校准"] = "Switch to heat-flux calibration",
            ["移动到热流校准位"] = "Move to heat-flux position",
            ["切到样品测试"] = "Switch to sample test",
            ["回到热流校准位"] = "Back to heat-flux position",
            ["回到温度校准位"] = "Back to temp-cal position",
            ["停止并回原点"] = "Stop and return to origin",
            ["温度段保温 5 分钟"] = "Temp phase 5 min",
            ["热流段保温 5 分钟"] = "Heat-flux phase 5 min",
            ["样品段运行（按设定时长）"] = "Sample phase (configured duration)",
            ["等设备温度位到位"] = "Wait for the temp position",
            ["等设备热流位到位"] = "Wait for the heat-flux position",
            ["等设备样品位到位"] = "Wait for the sample position",
        };

        private string StepNameText(string zh)
        {
            var en = Localization.Lang.IsEnglish;
            int pre = 0, burnThermo = 0, burnHeat = 0;
            if (DataContext is ViewModels.Pages.FlowPageVm page)
            {
                pre = Math.Max(0, page.Cond.CalPreBurnSeconds);
                burnThermo = Math.Max(0, page.Cond.CalBurnSeconds);
                burnHeat = Math.Max(0, page.Cond.HeatBurnSeconds);
            }

            // 未开始时引擎拿不到页面秒数，这里按当前页面配置补成真实数字。
            if (zh == "预燃等待（按页面设定）") return en ? $"Pre-burn wait {pre} s" : $"预燃等待 {pre} 秒";
            if (zh == "燃烧计时（按页面设定）") return en ? $"Thermo burn {burnThermo} s" : $"热电偶燃烧计时 {burnThermo} 秒";
            if (zh == "热流燃烧计时（按页面设定）") return en ? $"Heat-flux burn {burnHeat} s" : $"热流燃烧计时 {burnHeat} 秒";
            // CAL 合并子流程的两段燃烧：引擎已经把秒数拼进名字，这里只翻前缀。
            if (zh == "等待选择：继续热流校准 / 回原点 / 停止")
                return en ? "Choice: continue heat-flux / return to origin / stop" : zh;
            var mBurn = Regex.Match(zh, "^(热电偶燃烧计时|热流燃烧计时) (\\d+) 秒$");
            if (mBurn.Success)
                return en
                    ? (mBurn.Groups[1].Value == "热电偶燃烧计时" ? "Thermo burn " : "Heat-flux burn ") + mBurn.Groups[2].Value + " s"
                    : zh;

            // 样品测试三段保温：输入与 ini 是秒，面板显示“X 分 Y 秒”；样品段仍是分钟。
            if (en)
            {
                var label = (string s) => s switch
                {
                    "预热" => "Preheat",
                    "温度段保温" => "Temp phase",
                    "热流段保温" => "Heat-flux phase",
                    _ => "Sample phase"
                };
                var m1 = Regex.Match(zh, "^(预热|温度段保温|热流段保温|样品段) (\\d+) 分 (\\d+) 秒$");
                if (m1.Success)
                    return $"{label(m1.Groups[1].Value)} {m1.Groups[2].Value} min {m1.Groups[3].Value} s";
                var m2 = Regex.Match(zh, "^(预热|温度段保温|热流段保温|样品段) (\\d+) (秒|分|分钟)$");
                if (m2.Success)
                {
                    var unit = m2.Groups[3].Value == "秒" ? "s" : "min";
                    return $"{label(m2.Groups[1].Value)} {m2.Groups[2].Value} {unit}";
                }
            }

            if (!en) return zh;
            if (EnSteps.TryGetValue(zh, out var mapped)) return mapped;
            var m = Regex.Match(zh, "^预燃等待 (\\d+) 秒$");
            if (m.Success) return "Pre-burn wait " + m.Groups[1].Value + " s";
            m = Regex.Match(zh, "^燃烧计时 (\\d+) 秒$");
            if (m.Success) return "Burn timing " + m.Groups[1].Value + " s";
            m = Regex.Match(zh, "^样品段 (\\d+) 分钟$");
            if (m.Success) return "Sample phase " + m.Groups[1].Value + " min";
            return zh;
        }

        private static string FlowTitleText(string zh)
        {
            if (!Localization.Lang.IsEnglish) return zh;
            return zh switch
            {
                "样品测试（旧 Form1D）" => "Sample test (legacy Form1D)",
                "热电偶校准（新增子流程）" => "Thermocouple calibration (sub-flow)",
                "热流校准（新增子流程）" => "Heat-flux calibration (sub-flow)",
                "热电偶校准 + 热流校准（合并子流程）" => "Thermocouple + heat-flux calibration (merged sub-flow)",
                _ => Localization.Lang.Translate(zh)
            };
        }

        private Task RefreshAsync()
        {
            if (_refreshing) return Task.CompletedTask;
            _refreshing = true;
            try
            {
                var state = AppHost.Current.Engine.GetState(FlowId);
                if (!IsLoaded) return Task.CompletedTask;
                if (state.StepCount == 0)
                {
                    RenderMissing(Localization.Lang.IsEnglish ? "Flow not available: " + FlowId : "流程未接入：" + FlowId);
                    return Task.CompletedTask;
                }

                var names = new List<string>(state.StepNames);
                var running = state.Phase == TestFlowPhase.Running || state.Phase == TestFlowPhase.Stopping;
                var done = state.Phase == TestFlowPhase.Done;
                var stopped = state.Phase == TestFlowPhase.Stopped || state.Phase == TestFlowPhase.FatalStop;
                var failed = state.Phase == TestFlowPhase.FatalStop;
                var en = Localization.Lang.IsEnglish;

                // 一次性取本主题的颜色（深色下用亮一档的令牌，避免深绿/深棕压在深底上看不清）
                var cOk = Token("Ok.State.Brush");
                var cAccent = Token("Primary.Accent.Brush");
                var cGray = Token("Gray.Text.Brush");
                var cWarn = Token("Warn.State.Brush");
                var cError = Token("Error.State.Brush");
                var cText = Token("Primary.Text.Brush");

                var rows = new List<StepItem>();

                // 分段显示（2026-12-24 用户口径）：后台仍是一条完整流程，界面一次只画当前段。
                // 段边界在 Services\FlowDefinitions 的 Segments 里，没定义分段的流程照旧整条显示。
                var def = FlowDefinitions.Find(FlowId);
                var (segIndex, seg) = FlowDefinitions.SegmentOf(def, state.Step);
                var multi = def is not null && def.Segments.Count > 1;
                var fromStep = multi && seg is not null ? seg.FromStep : 1;
                var toStep = multi && seg is not null ? Math.Min(seg.ToStep, names.Count) : names.Count;
                if (fromStep < 1) fromStep = 1;
                if (toStep < fromStep) toStep = fromStep;
                SegmentLabel = multi && seg is not null ? $"{segIndex} / {def!.Segments.Count}" : "";

                for (var i = fromStep - 1; i < toStep && i < names.Count; i++)
                {
                    var idx = i + 1;                       // 全程步号（判状态用）
                    var local = idx - fromStep + 1;        // 段内序号（显示用，和原型一样从 1 数）
                    var completed = done || (state.Step > 0 && idx < state.Step);
                    var isCurrent = !done && idx == state.Step && (running || stopped);

                    string status;
                    Brush accent;
                    if (completed)
                    {
                        status = en ? "Completed" : "已完成";
                        accent = cOk;
                    }
                    else if (isCurrent && state.Phase == TestFlowPhase.Stopping)
                    {
                        status = en ? "Finishing up" : "收尾中";
                        accent = cWarn;
                    }
                    else if (isCurrent && state.Phase == TestFlowPhase.Stopped)
                    {
                        status = en ? "Stopped before done" : "已停止，未做完";
                        accent = cWarn;
                    }
                    else if (isCurrent && state.Phase == TestFlowPhase.FatalStop)
                    {
                        status = en ? "Shutdown failed" : "收尾失败";
                        accent = cError;
                    }
                    else if (isCurrent && state.ManualGate)
                    {
                        status = en ? "Waiting for arrival (manual release allowed)" : "等待设备到位（可人工放行）";
                        accent = cWarn;
                    }
                    else if (isCurrent)
                    {
                        // 固定等待步（预热/预燃/燃烧/样品段）给剩余时间，别让人干等着猜。
                        if (state.StepWaitMs > 0)
                        {
                            var remain = Math.Max(0, state.StepWaitMs - state.StepElapsedMs);
                            status = en
                                ? (remain > 0 ? $"Running · {Elapsed(remain)} left" : "Running · finishing")
                                : (remain > 0 ? $"进行中 · 剩余 {Elapsed(remain)}" : "进行中 · 即将结束");
                        }
                        else
                        {
                            status = en ? "Running" : "进行中";
                        }
                        accent = cAccent;
                    }
                    else if (stopped && idx > state.Step)
                    {
                        status = en ? "Not run" : "未执行";
                        accent = cGray;
                    }
                    else
                    {
                        // 还没轮到的步不写状态字：和原型一样只留「序号 + 步骤名」一行，少一片“待执行”噪声。
                        status = "";
                        accent = cGray;
                    }

                    rows.Add(new StepItem
                    {
                        Index = local.ToString(),
                        Name = StepNameText(ShownName(names[i])),
                        Status = status,
                        Accent = accent,
                        NameBrush = isCurrent ? cText : cGray,
                        NameWeight = isCurrent ? FontWeights.SemiBold : FontWeights.Normal
                    });
                }

                Steps.ItemsSource = rows;
                Empty.Visibility = Visibility.Collapsed;
                Body.Visibility = Visibility.Visible;

                FlowTitle.Visibility = string.IsNullOrWhiteSpace(state.Title) ? Visibility.Collapsed : Visibility.Visible;
                FlowTitle.Text = FlowTitleText(state.Title);

                // 进度条与「第 x/y 步」都按段内算：一次只演示当前这一段走了多少。
                var max = Math.Max(1, rows.Count);
                var completedCount = done ? rows.Count : Math.Max(0, Math.Min(rows.Count, state.Step - fromStep));
                StepBar.Maximum = max;
                StepBar.Value = Math.Min(completedCount, max);
                var localStep = Math.Min(rows.Count, Math.Max(1, state.Step - fromStep + 1));

                BtnArrived.Visibility = state.ManualGate ? Visibility.Visible : Visibility.Collapsed;

                if (running)
                {
                    var percent = (int)Math.Round(completedCount * 100.0 / max);
                    Headline.Text = en
                        ? $"Step {localStep}/{rows.Count} · {StepNameText(ShownName(state.StepName))}"
                        : $"第 {localStep}/{rows.Count} 步 · {ShownName(state.StepName)}";
                    Headline.Foreground = state.ManualGate ? cWarn : cAccent;
                    Subline.Text = en
                        ? $"Elapsed {Elapsed(state.ElapsedMs)} · {completedCount}/{rows.Count} steps done ({percent}%)"
                        : $"已用 {Elapsed(state.ElapsedMs)} · 已完成 {completedCount}/{rows.Count} 步（{percent}%）";
                }
                else if (done)
                {
                    Headline.Text = en ? $"All done · {rows.Count} steps" : $"全部完成 · 本段 {rows.Count} 步";
                    Headline.Foreground = cOk;
                    Subline.Text = en ? $"Elapsed {Elapsed(state.ElapsedMs)}" : $"已用 {Elapsed(state.ElapsedMs)}";
                }
                else if (stopped)
                {
                    Headline.Text = failed
                        ? (en ? "Shutdown failed - check the equipment" : "收尾失败，请人工确认设备")
                        : (en ? "Stopped" : "已停止");
                    Headline.Foreground = failed ? cError : cWarn;
                    if (string.IsNullOrWhiteSpace(state.Reason))
                    {
                        Subline.Text = en
                            ? $"Stopped at step {localStep}/{rows.Count} · elapsed {Elapsed(state.ElapsedMs)}"
                            : $"停在第 {localStep}/{rows.Count} 步 · 已用 {Elapsed(state.ElapsedMs)}";
                    }
                    else
                    {
                        Subline.Text = en
                            ? $"Stopped at step {localStep}/{rows.Count} · {Localization.Lang.Translate(state.Reason)}"
                            : $"停在第 {localStep}/{rows.Count} 步 · {state.Reason}";
                    }
                }
                else
                {
                    Headline.Text = en ? $"Not started · {rows.Count} steps" : $"未开始 · 本段 {rows.Count} 步";
                    Headline.Foreground = cGray;
                    Subline.Text = en
                        ? "Press “Start test” to run the steps automatically"
                        : "点“开始试验”后按步骤自动推进";
                }
            }
            finally
            {
                _refreshing = false;
            }
            return Task.CompletedTask;
        }

        private async void BtnArrived_Click(object sender, RoutedEventArgs e)
        {
            if (!AppHost.Current.Engine.ConfirmArrival()) return;
            BtnArrived.Visibility = Visibility.Collapsed;
            await RefreshAsync();
        }

        private void RenderMissing(string text)
        {
            Steps.ItemsSource = null;
            SegmentLabel = "";
            Body.Visibility = Visibility.Collapsed;
            Empty.Visibility = Visibility.Visible;
            Empty.Text = text;
            FlowTitle.Visibility = Visibility.Collapsed;
            Headline.Text = Localization.Lang.IsEnglish ? "Not started" : "未开始";
            Headline.Foreground = Token("Gray.Text.Brush");
            Subline.Text = "";
            StepBar.Value = 0;
            BtnArrived.Visibility = Visibility.Collapsed;
        }
    }
}


