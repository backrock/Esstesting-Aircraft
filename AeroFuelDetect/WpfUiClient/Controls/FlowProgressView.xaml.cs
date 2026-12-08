using System;
using System.Collections.Generic;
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
    /// DM0024 一直为 0 时，等待到位的这一步会显示“到位”按钮，人工放行；过步自动隐藏。
    /// </summary>
    public partial class FlowProgressView : UserControl
    {
        private sealed class StepItem
        {
            public string Index { get; init; } = "";
            public string Name { get; init; } = "";
            public string Status { get; init; } = "";
            public double LineHeight { get; init; }
            public Brush Accent { get; init; } = Brushes.Gray;
        }

        private static readonly Brush Green = new SolidColorBrush(Color.FromRgb(46, 125, 69));
        private static readonly Brush Blue = new SolidColorBrush(Color.FromRgb(35, 104, 178));
        private static readonly Brush Gray = new SolidColorBrush(Color.FromRgb(119, 131, 145));
        private static readonly Brush Orange = new SolidColorBrush(Color.FromRgb(169, 101, 0));
        private static readonly Brush Red = new SolidColorBrush(Color.FromRgb(179, 38, 30));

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

        public FlowProgressView()
        {
            InitializeComponent();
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

        private Task RefreshAsync()
        {
            if (_refreshing) return Task.CompletedTask;
            _refreshing = true;
            try
            {
                var state = TestFlowEngine.Instance.GetState(FlowId);
                if (!IsLoaded) return Task.CompletedTask;
                if (state.StepCount == 0)
                {
                    RenderMissing("流程未接入：" + FlowId);
                    return Task.CompletedTask;
                }

                var names = new List<string>(state.StepNames);
                var running = state.Phase == TestFlowPhase.Running || state.Phase == TestFlowPhase.Stopping;
                var done = state.Phase == TestFlowPhase.Done;
                var stopped = state.Phase == TestFlowPhase.Stopped || state.Phase == TestFlowPhase.FatalStop;

                var rows = new List<StepItem>();
                for (var i = 0; i < names.Count; i++)
                {
                    var idx = i + 1;
                    var completed = done || (state.Step > 0 && idx < state.Step);
                    var isCurrent = !done && idx == state.Step && (running || stopped);
                    var status = completed ? "已完成"
                        : isCurrent && state.Phase == TestFlowPhase.Stopping ? "收尾中"
                        : isCurrent && state.Phase == TestFlowPhase.Stopped ? "已停止"
                        : isCurrent && state.Phase == TestFlowPhase.FatalStop ? "收尾失败"
                        : isCurrent ? "进行中"
                        : "待执行";
                    var accent = completed ? Green
                        : isCurrent && state.Phase == TestFlowPhase.Stopping ? Orange
                        : isCurrent && state.Phase == TestFlowPhase.FatalStop ? Red
                        : isCurrent ? Blue
                        : Gray;
                    rows.Add(new StepItem
                    {
                        Index = idx.ToString(),
                        Name = names[i],
                        Status = status,
                        LineHeight = idx == names.Count ? 0 : 12,
                        Accent = accent
                    });
                }

                Steps.ItemsSource = rows;
                Empty.Visibility = Visibility.Collapsed;

                var max = Math.Max(1, rows.Count);
                StepBar.Maximum = max;
                var completedCount = done ? rows.Count : Math.Max(0, state.Step - 1);
                StepBar.Value = Math.Min(completedCount, max);

                BtnArrived.Visibility = state.ManualGate ? Visibility.Visible : Visibility.Collapsed;

                if (running)
                {
                    var suffix = state.ManualGate ? " · 等 DM0024 到位" : "";
                    Headline.Text = $"第 {state.Step}/{rows.Count} 步 · {state.StepName}{suffix}";
                }
                else if (done)
                {
                    Headline.Text = $"已完成 · 共 {rows.Count} 步";
                }
                else if (stopped)
                {
                    Headline.Text = state.Phase == TestFlowPhase.FatalStop
                        ? "收尾失败，请人工确认设备"
                        : "已停止";
                }
                else
                {
                    Headline.Text = $"未开始 · 共 {rows.Count} 步";
                }
                Headline.Foreground = Gray;
            }
            finally
            {
                _refreshing = false;
            }
            return Task.CompletedTask;
        }

        private async void BtnArrived_Click(object sender, RoutedEventArgs e)
        {
            if (!TestFlowEngine.Instance.ConfirmArrival()) return;
            BtnArrived.Visibility = Visibility.Collapsed;
            await RefreshAsync();
        }

        private void RenderMissing(string text)
        {
            Steps.ItemsSource = null;
            Empty.Visibility = Visibility.Visible;
            Empty.Text = text;
            Headline.Text = "未开始";
            Headline.Foreground = Gray;
            StepBar.Value = 0;
            BtnArrived.Visibility = Visibility.Collapsed;
        }
    }
}
