// =============================================================================
// SmokeRunner：--smoke 无人值守自检（纯诊断，不在产品路径上）
//   启动后按清单遍历所有页面，中英双语各切一次，再打开曲线页取两次快照，
//   把结果写到 bin\smoke.txt；任何异常都记进报告，不让进程崩掉。
//   删页 / 加页时同步改 Steps 清单（这是唯一需要维护的地方）。
// 从 MainWindow 拆出来的原因：它只读写 Frame/面包屑/语言框，和窗口生命周期无关。
// =============================================================================
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WpfAppUI.Localization;
using WpfAppUI.Navigation;
using WpfAppUI.ViewModels;
using WpfAppUI.Views;

namespace WpfAppUI.Diagnostics
{
    public sealed class SmokeRunner
    {
        private readonly Frame _frame;
        private readonly ComboBox _langBox;
        private readonly TextBlock _crumb;

        public SmokeRunner(Frame frame, ComboBox langBox, TextBlock crumb)
        {
            _frame = frame;
            _langBox = langBox;
            _crumb = crumb;
        }

        private static readonly (string View, string Query)[] Steps =
        {
            ("PageStatus", ""),
            ("PageAForm4", ""),
            ("PageForm6", ""),
            ("PageForm1A", "item=hose2"),
            ("PageForm1B", "item=hose2"),
            ("PageLocation", "item=hose2"),
            ("PageForm1D", "item=hose2"),
            ("PageForm1A", "item=insulation"),
            ("PageAcqParams", ""),
            ("PageTrend", ""),
            ("PageThermoCal", "item=hose2"),
            ("PageAForm4", "")
        };

        /// <summary>
        /// Internal navigation self-check (WpfAppUI.exe --smoke): walks every page,
        /// switches the language both ways and writes smoke.txt. Any exception is
        /// recorded instead of killing the process.
        /// </summary>
        public void Begin()
        {
            var report = new System.Text.StringBuilder();
            int i = 0;
            bool navigationPending = false;
            string expectedView = "";
            int waitTicks = 0;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
            timer.Tick += (_, _) =>
            {
                try
                {
                    if (navigationPending)
                    {
                        var content = _frame.Content;
                        // 页面实例由 Nav 缓存，重复打开同一页不再换实例；
                        // 这里以"Frame 里显示的页面类型 + 面包屑"为准，不再要求实例变化。
                        if (content?.GetType().Name == expectedView)
                        {
                            var completedStep = Steps[i];
                            report.AppendLine($"OK   {completedStep.View} {completedStep.Query} -> {expectedView} | {_crumb.Text}");
                            if (i is 9 or 11 or 12)
                            {
                                report.AppendLine("    " + Lang.Current + " texts: " + SampleTexts(content as DependencyObject));
                            }
                            i++;
                            navigationPending = false;
                        }
                        else if (++waitTicks >= 75)
                        {
                            var missedStep = Steps[i];
                            var shown = content?.GetType().Name ?? "null";
                            report.AppendLine($"MISS {missedStep.View} {missedStep.Query} -> {shown} | {_crumb.Text}");
                            i++;
                            navigationPending = false;
                        }
                        return;
                    }

                    if (i >= Steps.Length)
                    {
                        timer.Stop();
                        VerifyNavigation(report);
                        return;
                    }

                    if (i == 8)
                    {
                        _langBox.SelectedIndex = 1;
                        report.AppendLine("LANG En ok");
                    }
                    if (i == 10)
                    {
                        _langBox.SelectedIndex = 0;
                        report.AppendLine("LANG Zh ok");
                    }

                    var request = Steps[i];
                    expectedView = request.View;
                    waitTicks = 0;
                    navigationPending = true;
                    AppHost.Current.Nav.Go(null, request.View, request.Query);
                }
                catch (Exception ex)
                {
                    report.AppendLine("FAIL " + ex.GetType().Name + ": " + ex.Message);
                    navigationPending = false;
                    i++;
                }
            };
            timer.Start();
        }

        private async void VerifyNavigation(System.Text.StringBuilder report)
        {
            try
            {
                var axisTicks = string.Join("|", new[]
                {
                    PageTrend.TimeTickLabel(6240, 1, 0),
                    PageTrend.TimeTickLabel(6240, 2, 0),
                    PageTrend.TimeTickLabel(6240, 3, 0),
                    PageTrend.TimeTickLabel(6240, 4, 0)
                });
                report.AppendLine(axisTicks == "1.6s|3.1s|4.7s|6.2s"
                    ? "OK   X axis tick formatter handles fractional seconds"
                    : "FAIL X axis tick spacing: " + axisTicks);
                report.AppendLine(PageTrend.TimeTickLabel(6240, 0, 0).Length == 8
                    ? "OK   X axis left tick shows start clock (HH:mm:ss)"
                    : "FAIL X axis start clock: " + PageTrend.TimeTickLabel(6240, 0, 0));

                var historyFile = FindHistoryFile();
                string expectedLastTick = "";
                if (!string.IsNullOrEmpty(historyFile))
                {
                    // 曲线文件解析全在 WPF（TrendCsvStore），不再调 C++。
                    var histPoints = new List<TrendPoint>();
                    var histSource = "";
                    var histError = "";
                    await System.Threading.Tasks.Task.Run(() =>
                    {
                        if (AppHost.Current.Curves.TryLoadAny(historyFile, out var pts, out var src, out var err))
                        {
                            histPoints.AddRange(pts);
                            histSource = src;
                        }
                        else
                        {
                            histError = err;
                        }
                    });

                    if (histPoints.Count >= 2)
                    {
                        var spanSeconds = (histPoints[histPoints.Count - 1].Ts - histPoints[0].Ts) / 1000.0;
                        expectedLastTick = PageTrend.TimeTickLabel((long)Math.Round(spanSeconds * 1000), 4, histPoints[0].Ts);
                        report.AppendLine(string.Format(
                            System.Globalization.CultureInfo.InvariantCulture,
                            "HISTORY FILE source={0} points={1} span={2:0.##}s file={3}",
                            histSource, histPoints.Count, spanSeconds, System.IO.Path.GetFileName(historyFile)));
                    }
                    else
                    {
                        report.AppendLine("FAIL selected history CSV could not be parsed" +
                                          (string.IsNullOrEmpty(histError) ? "" : "：" + histError));
                    }
                }
                else
                {
                    report.AppendLine("SKIP history-file smoke: no complete report CSV fixture");
                }

                await VerifyTrend(report, historyFile, expectedLastTick);
            }
            catch (Exception ex)
            {
                report.AppendLine("FAIL navigation smoke " + ex.GetType().Name + ": " + ex.Message);
                await VerifyTrend(report, "", "");
            }
        }

        private static string FindHistoryFile()
        {
            // 曲线历史归 WPF：读自己每秒落一行的 curve_*.csv（C++ 不再产任何 CSV）。
            var dataDir = System.IO.Path.Combine(AppContext.BaseDirectory, "Ui", "data", "RYCURVE");
            if (!System.IO.Directory.Exists(dataDir)) return "";
            var files = System.IO.Directory.GetFiles(dataDir, "curve_*.csv");
            Array.Sort(files, (a, b) =>
                System.IO.File.GetLastWriteTimeUtc(b).CompareTo(System.IO.File.GetLastWriteTimeUtc(a)));
            foreach (var file in files)
            {
                int lines = 0;
                // 曲线 CSV 由 WPF 自己边写边追加；用共享读，不能把写入方顶掉。
                using (var fs = new System.IO.FileStream(file, System.IO.FileMode.Open,
                           System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite))
                using (var reader = new System.IO.StreamReader(fs))
                {
                    while (reader.ReadLine() is not null)
                        if (++lines >= 31) break;
                }
                if (lines >= 31) return file;
            }
            return "";
        }

        private static string SampleTexts(DependencyObject? root)
        {
            var list = new List<string>();
            void Walk(DependencyObject? node)
            {
                if (node == null || list.Count >= 7) return;
                if (node is TextBlock tb && !string.IsNullOrWhiteSpace(tb.Text)) list.Add(tb.Text.Trim());
                if (node is Button b && b.Content is string s && !string.IsNullOrWhiteSpace(s)) list.Add("/" + s);
                foreach (var child in LogicalTreeHelper.GetChildren(node))
                    if (child is DependencyObject d) Walk(d);
            }
            Walk(root);
            return string.Join(" | ", list);
        }

        /// <summary>
        /// Opens the trend page a second time and waits for it to render, so the
        /// smoke report proves the DLL chart series (source=sim/history, point count)
        /// actually reached the WPF view, not just that the page could be created.
        /// </summary>
        private async System.Threading.Tasks.Task VerifyTrend(System.Text.StringBuilder report, string historyFile, string expectedLastTick)
        {
            AppHost.Current.Nav.Go(null, "PageTrend", "");

            void SamplePage(string tag)
            {
                try
                {
                    var page = _frame.Content as DependencyObject;
                    var texts = new List<string>();
                    void Walk(DependencyObject? node)
                    {
                        if (node == null || texts.Count >= 40) return;
                        if (node is TextBlock tb && !string.IsNullOrWhiteSpace(tb.Text)) texts.Add(tb.Text.Trim());
                        if (node is RadioButton rb && rb.Content is string s) texts.Add("(" + (rb.IsChecked == true ? "*" : " ") + s + ")");
                        if (node is Button button && button.Content is string buttonText) texts.Add("/" + buttonText);
                        foreach (var child in LogicalTreeHelper.GetChildren(node))
                            if (child is DependencyObject d) Walk(d);
                    }
                    Walk(page);
                    if (!string.IsNullOrEmpty(expectedLastTick))
                    {
                        report.AppendLine(texts.Contains(expectedLastTick)
                            ? "OK   rendered X axis matches the loaded history duration (" + expectedLastTick + ")"
                            : "FAIL rendered X axis does not show loaded history duration (" + expectedLastTick + ")");
                    }
                    report.AppendLine(texts.Contains("/选择历史文件…")
                        ? "OK   manual history file picker is visible"
                        : "FAIL manual history file picker is missing");
                    // 曲线页 DataContext 是自己那页的 VM（TrendPageViewModel），
                    // 运行时数据统一从 AppHost 的窄模型取，不再经过任何"外壳 VM"。
                    var ctx = (page as FrameworkElement)?.DataContext;
                    var ctxName = ctx is TrendPageViewModel ? "pagevm"
                        : ctx is null ? "null" : "model";
                    report.AppendLine(tag + " " + (page?.GetType().Name ?? "null") +
                                      " ctx=" + ctxName +
                                      " sim=" + AppHost.Current.Cond.Simulate +
                                      " livePts=" + AppHost.Current.Trend.GetTrendSnapshot().Length +
                                      " -> " + string.Join(" | ", texts));
                }
                catch (Exception ex)
                {
                    report.AppendLine(tag + " FAIL " + ex.GetType().Name + ": " + ex.Message);
                }
            }

            void Finish()
            {
                report.AppendLine("SMOKE DONE");
                System.IO.File.WriteAllText(
                    System.IO.Path.Combine(AppContext.BaseDirectory, "smoke.txt"), report.ToString());
                Application.Current.Shutdown();
            }

            // First sample: the page as it opens (history/session or synthetic curve).
            // Second sample: after the state poll has reported simulate=false, the page
            // must have followed the live acquisition on its own.
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
            t.Tick += async (_, _) =>
            {
                t.Stop();
                if (!string.IsNullOrEmpty(historyFile))
                {
                    if (_frame.Content is PageTrend page)
                        await page.SelectHistoryFileAsync(historyFile);
                    else
                        report.AppendLine("FAIL selected history file could not reach the trend page");
                }
                SamplePage("TREND");
                var t2 = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(3300) };
                t2.Tick += (_, _) =>
                {
                    t2.Stop();
                    SamplePage("TRENDLIVE");
                    Finish();
                };
                t2.Start();
            };
            t.Start();
        }
    }
}
