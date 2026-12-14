// =============================================================================
// 曲线绘制（原 PageTrend.xaml.cs 的绘图段，2026-12-14 拆出）
// 纯绘制：给定 Canvas、绘图区几何、数据序列与量程，画网格/刻度/折线/小看板。
// 不读页面状态、不碰导航、不保存布局——页面只负责“算窗口、选量程、把参数递进来”。
// =============================================================================
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Views
{
    internal static class TrendPainter
    {
        /// <summary>与 DrawSingle / DrawStacked 的左边距、右边距一致。</summary>
        public const double PlotLeft = 64, PlotRight = 14;

        /// <summary>不带起点时间的重载：只用于自检等场景，等价于起点为 1970 基准。</summary>
        public static string TimeTickLabel(long spanMs, int index) => TimeTickLabel(spanMs, index, 0);

        /// <summary>
        /// 时间轴刻度（自绘画布，允许混排）：两端贴真实时刻，中间只给「从开始过了多久」。
        /// 跨度 ≤150 秒：全秒数，左端给起点钟点；
        /// ≤10 分钟：中间 分:秒；≤24 小时：中间 时:分（跨整点自然显示几点）；
        /// >24 小时：两端带日期。
        /// </summary>
        public static string TimeTickLabel(long spanMs, int index, long startTs)
        {
            double elapsedMs = spanMs * index / 4.0;
            double seconds = elapsedMs / 1000.0;
            if (spanMs <= 150_000L)
            {
                if (index == 0)
                {
                    var start = DateTimeOffset.FromUnixTimeMilliseconds(startTs).ToLocalTime();
                    return start.ToString("HH:mm:ss");
                }
                string format = spanMs % 4000 == 0 ? "0" : "0.#";
                return seconds.ToString(format, CultureInfo.InvariantCulture) + "s";
            }

            long absMs = startTs + (long)Math.Round(elapsedMs);
            var when = DateTimeOffset.FromUnixTimeMilliseconds(absMs).ToLocalTime();
            bool atEnd = index == 0 || index == 4;
            if (spanMs > 24L * 3600 * 1000) return when.ToString(atEnd ? "MM-dd HH:mm" : "HH:mm");
            if (atEnd) return when.ToString("HH:mm:ss");
            if (spanMs <= 600_000L)
                return string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}", (int)(seconds / 60), (int)(seconds % 60));
            return when.ToString("HH:mm");
        }

        /// <summary>画网格 + 左侧刻度 + 底部时间刻度。</summary>
        public static void DrawFrame(Canvas c, Brush gridBrush, Brush axisBrush,
                                     double left, double top, double plotW, double plotH,
                                     double mn, double mx, string fmt, long spanMs, bool yLabels, long startTs)
        {
            for (int i = 0; i <= 4; i++)
            {
                double y = top + plotH * i / 4.0;
                c.Children.Add(new Line
                {
                    X1 = left, X2 = left + plotW, Y1 = y, Y2 = y,
                    Stroke = gridBrush, StrokeThickness = 1
                });
                if (!yLabels) continue;
                double v = mx - (mx - mn) * i / 4.0;
                var label = new TextBlock
                {
                    Text = v.ToString(fmt, CultureInfo.InvariantCulture),
                    FontSize = 11,
                    Foreground = axisBrush,
                    Width = 58,
                    TextAlignment = TextAlignment.Right
                };
                Canvas.SetLeft(label, 0);
                Canvas.SetTop(label, y - 8);
                c.Children.Add(label);
            }
            for (int i = 0; i <= 4; i++)
            {
                double x = left + plotW * i / 4.0;
                // 两端贴真实时刻（带日期看需要），中间只给「多久」——这是自绘画布，可以自由混排。
                bool leftEnd = i == 0, rightEnd = i == 4;
                var t = new TextBlock
                {
                    Text = TimeTickLabel(spanMs, i, startTs),
                    FontSize = 11,
                    Foreground = axisBrush,
                    Width = leftEnd || rightEnd ? 84 : 54,
                    TextAlignment = leftEnd ? TextAlignment.Left
                                  : rightEnd ? TextAlignment.Right
                                  : TextAlignment.Center
                };
                Canvas.SetLeft(t, leftEnd ? x
                                   : rightEnd ? x - 84
                                   : x - 27);
                Canvas.SetTop(t, top + plotH + 4);
                c.Children.Add(t);
            }
        }

        public static void PlotLine(Canvas c, List<TrendPoint> series, Func<TrendPoint, double> sel, Brush brush,
                                    double left, double top, double plotW, double plotH,
                                    double mn, double mx, long startTs, long spanMs)
        {
            double span = (mx - mn) == 0 ? 1.0 : (mx - mn);
            var segs = new List<List<Point>>();
            var cur = new List<Point>();
            foreach (var p in series)
            {
                if (p.Ts < startTs || p.Ts > startTs + spanMs) continue;   // 只画窗口内的点
                double v = sel(p);
                if (!double.IsFinite(v))
                {
                    if (cur.Count >= 2) segs.Add(cur);
                    cur = new List<Point>();
                    continue;
                }
                double nx = (p.Ts - startTs) / (double)spanMs;
                // 超出量程的读数不夹在边框上：让它按真实比例跑出画布，由 ClipToBounds 裁掉，
                // 这样"读数超出量程"一眼就能看出来，而不是变成一条贴着顶边的直线。
                double ny = (v - mn) / span;
                cur.Add(new Point(left + nx * plotW, top + plotH * (1 - ny)));
            }
            if (cur.Count >= 2) segs.Add(cur);
            foreach (var pts in segs)
            {
                var poly = new Polyline { Stroke = brush, StrokeThickness = 1.6, SnapsToDevicePixels = true };
                poly.Points = new PointCollection(pts);
                c.Children.Add(poly);
            }
        }

        /// <summary>取某一通道在数据里的实际范围（自适应用）。</summary>
        public static bool DataRange(List<TrendPoint> series, Func<TrendPoint, double> sel,
                                     out double mn, out double mx)
        {
            mn = double.MaxValue; mx = double.MinValue;
            foreach (var p in series)
            {
                double v = sel(p);
                if (!double.IsFinite(v)) continue;
                if (v < mn) mn = v;
                if (v > mx) mx = v;
            }
            if (mn > mx) { mn = 0; mx = 1; return false; }
            if (mx - mn < 1e-9) { mx += 0.5; mn -= 0.5; }
            double pad = (mx - mn) * 0.08;
            mn -= pad; mx += pad;
            return true;
        }

        /// <summary>小看板：一块独立小曲线，按自身数据范围画。</summary>
        public static void DrawMini(Canvas c, List<TrendPoint> series, Func<TrendPoint, double> sel, Brush brush,
                                    Brush gridBrush, Brush axisBrush, int chan, long startTs, long spanMs)
        {
            c.Children.Clear();
            double w = c.ActualWidth, h = c.ActualHeight;
            if (w < 20 || h < 20 || series.Count < 2) return;

            double mn, mx;
            // 小看板永远按数据自适应：它的作用是"看这三路现在长什么样"，不是量程尺。
            if (!DataRange(series, sel, out mn, out mx)) { mn = 0; mx = 1; }

            const double pad = 4;
            double plotW = w - pad * 2, plotH = h - pad * 2;
            for (int i = 0; i <= 2; i++)
            {
                double y = pad + plotH * i / 2.0;
                c.Children.Add(new Line
                {
                    X1 = pad, X2 = pad + plotW, Y1 = y, Y2 = y,
                    Stroke = gridBrush, StrokeThickness = 1
                });
            }
            PlotLine(c, series, sel, brush, pad, pad, plotW, plotH, mn, mx, startTs, spanMs);

            var lo = new TextBlock
            {
                Text = mn.ToString(chan == 1 ? "0" : "0.##", CultureInfo.InvariantCulture),
                FontSize = 9, Foreground = axisBrush
            };
            Canvas.SetLeft(lo, pad + 2);
            Canvas.SetTop(lo, pad + plotH - 12);
            c.Children.Add(lo);

            var hi = new TextBlock
            {
                Text = mx.ToString(chan == 1 ? "0" : "0.##", CultureInfo.InvariantCulture),
                FontSize = 9, Foreground = axisBrush
            };
            Canvas.SetLeft(hi, pad + 2);
            Canvas.SetTop(hi, pad);
            c.Children.Add(hi);
        }
    }
}
