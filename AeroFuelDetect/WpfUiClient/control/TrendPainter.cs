// =============================================================================
// 曲线绘制（原 PageTrend.xaml.cs 的绘图段，2026-12-14 拆出）
// 纯绘制：给定 Canvas、绘图区几何、数据序列与量程，画网格/刻度/折线/小看板。
// 不读页面状态、不碰导航、不保存布局——页面只负责“算窗口、选量程、把参数递进来”。
//
// 2026-12-25（性能）：每帧不再 Children.Clear() 后 new 一堆 Line/TextBlock/Polyline。
//   改成 BeginFrame(canvas) 先把上一帧的子元素按类型回收到该 canvas 自己的池里，
//   再按需要取出来复用（同一个 canvas 一套池，页面/迷你图各自独立）。
//   外观、绘制顺序、元素类型与老实现完全一致，只是不再产生垃圾。
// =============================================================================
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using WpfAppUI.Model;

namespace WpfAppUI.Controls
{
    /// <summary>一个 Canvas 的元素复用池：网格线、刻度文字、折线各自回收再用。</summary>
    internal sealed class TrendPaintPool
    {
        private readonly Canvas _canvas;
        private readonly Stack<Line> _lines = new();
        private readonly Stack<TextBlock> _labels = new();
        private readonly Stack<Polyline> _polys = new();
        private readonly Stack<PointCollection> _pts = new();

        public TrendPaintPool(Canvas canvas) => _canvas = canvas;

        /// <summary>把上一帧的子元素按类型收回池子，并清空画布（等价于原来的 Children.Clear()）。</summary>
        public void Recycle()
        {
            foreach (UIElement child in _canvas.Children)
            {
                switch (child)
                {
                    case Polyline p:
                        // 折线自己那份 PointCollection 一起收回：它容量已经长到本帧点数，
                        // 下帧 Clear 后还能用，稳态下不再为点数组分配内存。
                        var pts = p.Points;
                        p.Points = null;         // 先解引用，避免几何在回收状态下仍被引用
                        if (pts is not null) _pts.Push(pts);
                        _polys.Push(p);
                        break;
                    case Line l:
                        _lines.Push(l);
                        break;
                    case TextBlock t:
                        _labels.Push(t);
                        break;
                }
            }
            _canvas.Children.Clear();
        }

        /// <summary>取一份空的 PointCollection（可能来自上一帧回收，容量已经够用）。</summary>
        public PointCollection Points()
        {
            if (_pts.Count == 0) return new PointCollection();
            var pts = _pts.Pop();
            pts.Clear();                     // Clear 只把长度归零，内部容量保留
            return pts;
        }

        public Line Line()
        {
            if (_lines.Count > 0) return _lines.Pop();
            return new Line { StrokeThickness = 1, SnapsToDevicePixels = true };
        }

        public TextBlock Label()
        {
            if (_labels.Count > 0) return _labels.Pop();
            return new TextBlock { FontSize = 11 };
        }

        public Polyline Polyline()
        {
            if (_polys.Count > 0) return _polys.Pop();
            return new Polyline { StrokeThickness = 1.6, SnapsToDevicePixels = true };
        }
    }

    internal static class TrendPainter
    {
        private static readonly ConditionalWeakTable<Canvas, TrendPaintPool> Pools = new();

        private static TrendPaintPool Pool(Canvas c)
            => Pools.GetValue(c, canvas => new TrendPaintPool(canvas));

        /// <summary>开一帧：回收上一帧的绘制元素（页面原来在这里 Children.Clear()）。</summary>
        public static void BeginFrame(Canvas c) => Pool(c).Recycle();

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
            var pool = Pool(c);
            for (int i = 0; i <= 4; i++)
            {
                double y = top + plotH * i / 4.0;
                var line = pool.Line();
                line.X1 = left; line.X2 = left + plotW; line.Y1 = y; line.Y2 = y;
                line.Stroke = gridBrush;
                line.StrokeThickness = 1;
                c.Children.Add(line);
                if (!yLabels) continue;
                double v = mx - (mx - mn) * i / 4.0;
                var label = pool.Label();
                label.Text = v.ToString(fmt, CultureInfo.InvariantCulture);
                label.FontSize = 11;
                label.Foreground = axisBrush;
                label.Width = 58;
                label.TextAlignment = TextAlignment.Right;
                Canvas.SetLeft(label, 0);
                Canvas.SetTop(label, y - 8);
                c.Children.Add(label);
            }
            for (int i = 0; i <= 4; i++)
            {
                double x = left + plotW * i / 4.0;
                // 两端贴真实时刻（带日期看需要），中间只给「多久」——这是自绘画布，可以自由混排。
                bool leftEnd = i == 0, rightEnd = i == 4;
                var t = pool.Label();
                t.Text = TimeTickLabel(spanMs, i, startTs);
                t.FontSize = 11;
                t.Foreground = axisBrush;
                t.Width = leftEnd || rightEnd ? 84 : 54;
                t.TextAlignment = leftEnd ? TextAlignment.Left
                              : rightEnd ? TextAlignment.Right
                              : TextAlignment.Center;
                Canvas.SetLeft(t, leftEnd ? x
                                   : rightEnd ? x - 84
                                   : x - 27);
                Canvas.SetTop(t, top + plotH + 4);
                c.Children.Add(t);
            }
        }

        public static void PlotLine(Canvas c, IReadOnlyList<TrendPointModel> series, Func<TrendPointModel, double> sel, Brush brush,
                                    double left, double top, double plotW, double plotH,
                                    double mn, double mx, long startTs, long spanMs)
        {
            double span = (mx - mn) == 0 ? 1.0 : (mx - mn);
            double endTs = startTs + spanMs;
            var pool = Pool(c);
            // 点直接攒进 PointCollection，凑满一段就当场加一条折线，不再先攒 List<Point> 再拷一份。
            // 集合本身从池里取（上一帧同一画布的那份），稳态下这套流程不再分配点数组。
            var pts = pool.Points();
            void Flush()
            {
                if (pts.Count < 2) { pts.Clear(); return; }
                var poly = pool.Polyline();
                poly.Stroke = brush;
                poly.StrokeThickness = 1.6;
                poly.Points = pts;                 // 集合交出去，下一段再从池里取
                c.Children.Add(poly);
                pts = pool.Points();
            }

            // 窗口外的点不用画：实时模式数据是整段给过来的，窗口通常只占最后一小段。
            // 序列按时间递增时先用二分定窗口起点、碰到窗口右端就收工，不必从头扫到尾；
            // 万一序列不是递增（历史文件个别乱序），退回逐点判断，结果与老实现一致。
            bool ordered = IsTimeOrdered(series);
            int from = ordered ? LowerBound(series, startTs) : 0;
            for (int i = from; i < series.Count; i++)
            {
                var p = series[i];
                if (p.Ts > endTs) { if (ordered) break; else continue; }   // 只画窗口内的点
                if (p.Ts < startTs) continue;
                double v = sel(p);
                if (!double.IsFinite(v))
                {
                    Flush();
                    continue;
                }
                double nx = (p.Ts - startTs) / (double)spanMs;
                // 超出量程的读数不夹在边框上：让它按真实比例跑出画布，由 ClipToBounds 裁掉，
                // 这样"读数超出量程"一眼就能看出来，而不是变成一条贴着顶边的直线。
                double ny = (v - mn) / span;
                pts.Add(new Point(left + nx * plotW, top + plotH * (1 - ny)));
            }
            Flush();
        }

        /// <summary>时间戳是否单调（只抽首尾与中段三个点判断，代价 O(1)）。</summary>
        private static bool IsTimeOrdered(IReadOnlyList<TrendPointModel> series)
        {
            if (series.Count < 3) return true;
            return series[0].Ts <= series[series.Count / 2].Ts && series[series.Count / 2].Ts <= series[series.Count - 1].Ts;
        }

        /// <summary>二分找第一个 Ts &gt;= ts 的下标（前提：序列递增）。</summary>
        private static int LowerBound(IReadOnlyList<TrendPointModel> series, long ts)
        {
            int lo = 0, hi = series.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (series[mid].Ts < ts) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }

        /// <summary>取某一通道在数据里的实际范围（自适应用）。</summary>
        public static bool DataRange(IReadOnlyList<TrendPointModel> series, Func<TrendPointModel, double> sel,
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
        public static void DrawMini(Canvas c, IReadOnlyList<TrendPointModel> series, Func<TrendPointModel, double> sel, Brush brush,
                                    Brush gridBrush, Brush axisBrush, int chan, long startTs, long spanMs)
        {
            var pool = Pool(c);
            BeginFrame(c);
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
                var line = pool.Line();
                line.X1 = pad; line.X2 = pad + plotW; line.Y1 = y; line.Y2 = y;
                line.Stroke = gridBrush;
                line.StrokeThickness = 1;
                c.Children.Add(line);
            }
            PlotLine(c, series, sel, brush, pad, pad, plotW, plotH, mn, mx, startTs, spanMs);

            var lo = pool.Label();
            lo.Text = mn.ToString(chan == 1 ? "0" : "0.##", CultureInfo.InvariantCulture);
            lo.FontSize = 9;
            lo.Foreground = axisBrush;
            lo.Width = double.NaN;
            lo.TextAlignment = TextAlignment.Left;
            Canvas.SetLeft(lo, pad + 2);
            Canvas.SetTop(lo, pad + plotH - 12);
            c.Children.Add(lo);

            var hi = pool.Label();
            hi.Text = mx.ToString(chan == 1 ? "0" : "0.##", CultureInfo.InvariantCulture);
            hi.FontSize = 9;
            hi.Foreground = axisBrush;
            hi.Width = double.NaN;
            hi.TextAlignment = TextAlignment.Left;
            Canvas.SetLeft(hi, pad + 2);
            Canvas.SetTop(hi, pad);
            c.Children.Add(hi);
        }
    }
}
