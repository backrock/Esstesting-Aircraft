// =============================================================================
// StageChartView：样品测试页阶段卡里的小曲线（自绘画布，1 秒重画一次）
//   几条线各自一种颜色，颜色由 StageBoardViewModel 给，这里不定义业务色。
//   Y 轴按本段数据自动伸缩（只画同一单位的量，℃）；X 轴是本段第几秒。
// =============================================================================
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Controls
{
    public partial class StageChartView : UserControl
    {
        private const double Left = 44, Right = 12, Top = 10, Bottom = 18;

        public StageChartView()
        {
            InitializeComponent();
        }

        private static Brush Token(string key, Brush fallback)
            => Application.Current?.TryFindResource(key) as Brush ?? fallback;

        /// <summary>
        /// 重画：数据不足两个点时画一行“等待本段数据”。
        /// bandLow / bandHigh：合格窗口的两条红线（温度段 900 / 1200 ℃）。
        /// 给了窗口就保证这两条线一定落在绘图区内，曲线跑出去一眼能看出来。
        /// </summary>
        public void Render(IReadOnlyList<StageSeries> series, string unit,
                           double? bandLow = null, double? bandHigh = null)
        {
            Cv.Children.Clear();
            var w = Cv.ActualWidth;
            var h = Cv.ActualHeight;
            if (w < 60 || h < 40) return;

            var plotW = w - Left - Right;
            var plotH = h - Top - Bottom;
            var grid = Token("Divider.Line.Brush", Brushes.LightGray);
            var text = Token("Gray.Text.Brush", Brushes.Gray);
            var red = Token("Error.State.Brush", Brushes.Firebrick);

            var points = 0;
            var mn = double.MaxValue;
            var mx = double.MinValue;
            foreach (var s in series)
            {
                points = Math.Max(points, s.Points.Length);
                foreach (var v in s.Points)
                {
                    if (!double.IsFinite(v)) continue;
                    if (v < mn) mn = v;
                    if (v > mx) mx = v;
                }
            }

            if (points < 2 || mn > mx)
            {
                AddText("等待本段数据…", Left, Top + plotH / 2, text, 12);
                return;
            }

            if (mx - mn < 1e-6)
            {
                mn -= 1;
                mx += 1;
            }

            // 合格窗口段（温度段）：Y 轴锁在 0 ~ 上限+100（常态 0~1300 ℃），
            // 两条红线位置不动，曲线进窗口 / 出窗口一眼就能判；只有数据真超出才跟着扩，
            // 超限的部分也不会被裁到画外。没有窗口的段（热流段）照旧按数据自动伸缩。
            if (bandLow.HasValue || bandHigh.HasValue)
            {
                if (mn > 0.0) mn = 0.0;
                if (bandHigh.HasValue && mx < bandHigh.Value + 100.0) mx = bandHigh.Value + 100.0;
            }
            else
            {
                var pad = (mx - mn) * 0.1;
                mn -= pad;
                mx += pad;
            }

            double Yof(double v) => Top + plotH * (mx - v) / (mx - mn);

            // 两条红线的画布位置先算出来：Y 轴刻度若正好落在红线附近就让位给红字，避免叠字。
            var bands = new List<(double Y, string Label)>();
            if (bandLow.HasValue)
                bands.Add((Yof(bandLow.Value), bandLow.Value.ToString("F0", CultureInfo.InvariantCulture)));
            if (bandHigh.HasValue)
                bands.Add((Yof(bandHigh.Value), bandHigh.Value.ToString("F0", CultureInfo.InvariantCulture)));

            // 刻度小数位按“每格量程”定：步长 0.016 → 2 位，0.65 → 1 位，最多 2 位，避免出现
            // 0.6/0.6/0.6 这种重复刻度，也不至于全变成 0.660 三位。
            var step = (mx - mn) / 4.0;
            var dec = step > 0 ? (int)Math.Ceiling(-Math.Log10(step)) : 1;
            if (dec < 0) dec = 0;
            if (dec > 2) dec = 2;
            var fmt = "F" + dec;

            // 横向网格 + 左侧刻度（4 格）
            for (var i = 0; i <= 4; i++)
            {
                var y = Top + plotH * i / 4.0;
                Cv.Children.Add(new Line
                {
                    X1 = Left, X2 = Left + plotW, Y1 = y, Y2 = y,
                    Stroke = grid, StrokeThickness = 1, Opacity = 0.6
                });
                var collide = false;
                foreach (var b in bands) if (Math.Abs(b.Y - y) < 9) { collide = true; break; }
                if (collide) continue;
                var v = mx - (mx - mn) * i / 4.0;
                AddText(v.ToString(fmt, CultureInfo.InvariantCulture), 4, y - 8, text, 10);
            }

            // 底部时间刻度：0 秒 / 中点 / 末点
            foreach (var tick in new[] { 0, points / 2, points - 1 })
            {
                var x = Left + plotW * (points <= 1 ? 0 : tick / (double)(points - 1));
                AddText(tick.ToString(CultureInfo.InvariantCulture) + "s", x - 10, Top + plotH + 3, text, 10);
            }

            // 单位（左上角）
            AddText("单位：" + unit, Left + 4, 2, text, 10);

            foreach (var s in series)
            {
                if (s.Points.Length < 2) continue;
                var line = new Polyline { Stroke = s.Brush, StrokeThickness = 1.6 };
                for (var i = 0; i < s.Points.Length; i++)
                {
                    var v = s.Points[i];
                    if (!double.IsFinite(v)) continue;
                    var x = Left + plotW * (i / (double)(points - 1));
                    line.Points.Add(new Point(x, Yof(v)));
                }
                Cv.Children.Add(line);
            }

            // 合格窗口：两条红线 + 轴上的红字（900 / 1200）。曲线全部落在两线之间才算合格。
            foreach (var b in bands)
            {
                // 红线做参考用：颜色调淡 + 虚线，不跟数据曲线抢视觉
                Cv.Children.Add(new Line
                {
                    X1 = Left, X2 = Left + plotW, Y1 = b.Y, Y2 = b.Y,
                    Stroke = red, StrokeThickness = 1.2, Opacity = 0.5,
                    StrokeDashArray = new DoubleCollection(new[] { 4.0, 3.0 })
                });
                AddText(b.Label, 4, b.Y - 8, red, 10);
            }
        }

        private void AddText(string s, double x, double y, Brush brush, double size)
        {
            var t = new TextBlock
            {
                Text = s,
                FontSize = size,
                Foreground = brush,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(t, x);
            Canvas.SetTop(t, y);
            Cv.Children.Add(t);
        }
    }
}
