// =============================================================================
// BenchRunner：--bench 无人值守性能基线（纯诊断，不在产品路径上）
//   打开曲线页 → 灌 2000 / 12000 个点 → 连着重绘若干次，量三件事：
//     1) 单帧重绘耗时（ms）
//     2) 单帧分配字节（GC.GetAllocatedBytesForCurrentThread）
//     3) gen0 GC 次数
//   再把「纯取快照」的耗时与分配单独量一遍（曲线页每拍取两次，这是纯浪费）。
//   结果写 bin\bench.txt，每行一个指标，改前后可直接对比。
//
// 用法：关闭已运行实例 → 燃烧器检测上位机.exe --bench → 看 bin\bench.txt
// =============================================================================
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WpfAppUI.Model;
using WpfAppUI.Pages;

namespace WpfAppUI.Diagnostics
{
    public sealed class BenchRunner
    {
        private readonly Frame _frame;
        private const int Iterations = 40;

        public BenchRunner(Frame frame) => _frame = frame;

        public void Begin()
        {
            var report = new StringBuilder();
            AppHost.Current.Nav.Go(null, "PageTrend", "");
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                try { Run(report); }
                catch (Exception ex) { report.AppendLine("BENCH FAIL " + ex.GetType().Name + ": " + ex.Message); }
                finally
                {
                    report.AppendLine("BENCH DONE");
                    File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "bench.txt"), report.ToString());
                    Application.Current.Shutdown();
                }
            };
            timer.Start();
        }

        private void Run(StringBuilder sb)
        {
            var page = _frame.Content as PageTrend ?? throw new InvalidOperationException("曲线页没有打开");
            sb.AppendLine($"BENCH Pos={AppContext.BaseDirectory}");
            sb.AppendLine($"BENCH canvas={page.ChartWidth:0.#}x{page.ChartHeight:0.#} iterations={Iterations}");

            // 1) 2000 点：短窗口的常见规模
            Fill(2000);
            Measure(sb, page, "2000");

            // 2) 12000 点：缓冲上限，最坏情况
            Fill(12000);
            Measure(sb, page, "12000");

            // 3) 纯快照：曲线页每拍取两次，单独量它的成本
            var alloc0 = GC.GetAllocatedBytesForCurrentThread();
            var gc0 = GC.CollectionCount(0);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            IReadOnlyList<TrendPointModel> snap = Array.Empty<TrendPointModel>();
            for (var i = 0; i < Iterations; i++) snap = AppHost.Current.Trend.GetTrendSnapshot();
            sw.Stop();
            var alloc1 = GC.GetAllocatedBytesForCurrentThread();
            sb.AppendLine($"BENCH snapshot points={snap.Count} calls={Iterations} " +
                          $"avg={sw.Elapsed.TotalMilliseconds / Iterations:0.00}ms " +
                          $"alloc={((alloc1 - alloc0) / Iterations) / 1024.0:0.0}KB gc0={GC.CollectionCount(0) - gc0}");
        }

        private static void Measure(StringBuilder sb, PageTrend page, string tag)
        {
            var gc0 = GC.CollectionCount(0);
            var (ms, bytes) = page.BenchRedraw(Iterations);
            sb.AppendLine($"BENCH redraw points={tag} iterations={Iterations} " +
                          $"avg={ms:0.00}ms alloc={bytes / 1024.0:0.0}KB gc0={GC.CollectionCount(0) - gc0}");
        }

        /// <summary>把缓冲灌到 count 个点：300 ms 一帧的节拍，值做成有起伏的曲线。</summary>
        private static void Fill(int count)
        {
            var have = AppHost.Current.Trend.GetTrendSnapshot().Count;
            var now = Environment.TickCount64;
            for (var i = have; i < count; i++)
            {
                var t = i * 0.3;
                AppHost.Current.Trend.AddTrendPoint(
                    now + i * 300L,
                    0.6 + 0.05 * Math.Sin(t),
                    25.0 + 0.8 * Math.Sin(t * 0.7),
                    84.0 + 1.5 * Math.Sin(t * 0.3),
                    null);
            }
        }
    }
}
