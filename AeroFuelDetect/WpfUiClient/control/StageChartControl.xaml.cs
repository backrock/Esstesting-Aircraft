// =============================================================================
// StageChartControl：样品测试页阶段卡里的小曲线（自绘画布，1 秒重画一次）
//   几条线各自一种颜色，颜色由 StageBoardModel 给，这里不定义业务色。
//   Y 轴按本段数据自动伸缩（只画同一单位的量，℃）；X 轴是本段第几秒。
//
// 绘制方式（2026-12-25 改）：画布里的图形元素只建一次，之后每秒只改数值 ——
//   网格线 / 刻度文字 / 红线 / 折线对象全部复用，只有折线顶点每帧重填。
//   这样每秒不再产生几十个 Line/TextBlock/Polyline 对象，也不再整块重建视觉树。
// =============================================================================
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using WpfAppUI.Model;

namespace WpfAppUI.Control
{
    public partial class StageChartControl : UserControl
    {
        private const double Left = 44, Right = 12, Top = 10, Bottom = 18;
        private const int GridRows = 4;      // 4 格 → 5 条横线
        private const int XTicks = 3;        // 底部 0 秒 / 中点 / 末点

        private readonly List<Line> _gridLines = new(GridRows + 1);
        private readonly List<TextBlock> _yLabels = new(GridRows + 1);
        private readonly List<TextBlock> _xLabels = new(XTicks);
        private readonly List<Polyline> _polys = new(8);
        private Line? _bandLoLine, _bandHiLine;
        private TextBlock? _bandLoText, _bandHiText;
        private TextBlock? _unitText, _waitText;

        /// <summary>当前这套元素是按什么尺寸/几条线建的；尺寸或条数一变就重搭一次。</summary>
        private string _layoutKey = "";

        public StageChartControl()
        {
            InitializeComponent();
        }

        /// <summary>
        /// 重画：数据不足两个点时画一行“等待本段数据”。
        /// bandLow / bandHigh：合格窗口的两条红线（温度段 900 / 1200 ℃）。
        /// 给了窗口就保证这两条线一定落在绘图区内，曲线跑出去一眼能看出来。
        /// </summary>
        public void Render(IReadOnlyList<StageSeries> series, string unit,
                           double? bandLow = null, double? bandHigh = null, string? emptyTip = null)
        {
            var w = Cv.ActualWidth;
            var h = Cv.ActualHeight;
            if (w < 60 || h < 40) return;

            var plotW = w - Left - Right;
            var plotH = h - Top - Bottom;
            var grid = UiResControl.Brush("Ui.Line.Border", Brushes.LightGray);
            var text = UiResControl.Brush("Ui.Text.Tertiary", Brushes.Gray);
            var red = UiResControl.Brush("Ui.State.Err", Brushes.Firebrick);

            var points = 0;
            var mn = double.MaxValue;
            var mx = double.MinValue;
            foreach (var s in series)
            {
                points = Math.Max(points, s.Points.Count);
                foreach (var v in s.Points)
                {
                    if (!double.IsFinite(v)) continue;
                    if (v < mn) mn = v;
                    if (v > mx) mx = v;
                }
            }

            if (points < 2 || mn > mx)
            {
                ShowWaiting(w, text, emptyTip);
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

            // 刻度小数位按“每格量程”定：步长 0.016 → 2 位，0.65 → 1 位，最多 2 位。
            var step = (mx - mn) / GridRows;
            var dec = step > 0 ? (int)Math.Ceiling(-Math.Log10(step)) : 1;
            if (dec < 0) dec = 0;
            if (dec > 2) dec = 2;
            var fmt = "F" + dec;

            // 两条红线的画布位置：Y 轴刻度若正好落在红线附近就让位给红字，避免叠字。
            var bandYs = new List<double>(2);
            if (bandLow.HasValue) bandYs.Add(Yof(bandLow.Value));
            if (bandHigh.HasValue) bandYs.Add(Yof(bandHigh.Value));

            EnsureLayout(w, h, series.Count, bandYs.Count, grid, text, red, unit);
            HideWaiting();

            // ---- 网格 + 左侧刻度（元素复用，只改坐标/文字/可见性）----
            for (var i = 0; i <= GridRows; i++)
            {
                var y = Top + plotH * i / GridRows;
                var line = _gridLines[i];
                line.X1 = Left; line.X2 = Left + plotW; line.Y1 = y; line.Y2 = y;

                var lbl = _yLabels[i];
                var collide = false;
                foreach (var by in bandYs) if (Math.Abs(by - y) < 9) { collide = true; break; }
                lbl.Visibility = collide ? Visibility.Collapsed : Visibility.Visible;
                if (collide) continue;
                var v = mx - (mx - mn) * i / GridRows;
                lbl.Text = v.ToString(fmt, CultureInfo.InvariantCulture);
                Canvas.SetTop(lbl, y - 8);
            }

            // ---- 底部时间刻度：0 秒 / 中点 / 末点 ----
            var ticks = new[] { 0, points / 2, points - 1 };
            for (var i = 0; i < XTicks; i++)
            {
                var tick = ticks[i];
                var x = Left + plotW * (points <= 1 ? 0 : tick / (double)(points - 1));
                var lbl = _xLabels[i];
                lbl.Text = tick.ToString(CultureInfo.InvariantCulture) + "s";
                Canvas.SetLeft(lbl, x - 10);
                Canvas.SetTop(lbl, Top + plotH + 3);
            }

            // ---- 单位（左上角）----
            if (_unitText is not null)
                _unitText.Text = Localization.Lang.IsEnglish ? "Unit: " + unit : "单位：" + unit;

            // ---- 折线：复用 Polyline，只重填顶点（不再 new Line/PointCollection）----
            for (var i = 0; i < _polys.Count; i++)
            {
                var poly = _polys[i];
                if (i >= series.Count || series[i].Points.Count < 2)
                {
                    poly.Visibility = Visibility.Collapsed;
                    continue;
                }
                var s = series[i];
                poly.Visibility = Visibility.Visible;
                poly.Stroke = s.Brush;
                var pts = poly.Points;
                if (pts.Count != s.Points.Count) pts = new PointCollection(s.Points.Count);
                else pts.Clear();
                for (var k = 0; k < s.Points.Count; k++)
                {
                    var v = s.Points[k];
                    if (!double.IsFinite(v)) continue;
                    pts.Add(new Point(Left + plotW * (k / (double)(points - 1)), Yof(v)));
                }
                poly.Points = pts;
            }

            // ---- 合格窗口：两条红线 + 轴上的红字（900 / 1200）----
            UpdateBand(_bandLoLine, _bandLoText, bandLow, bandYs.Count > 0 ? bandYs[0] : 0, Left, plotW, red);
            UpdateBand(_bandHiLine, _bandHiText, bandHigh,
                       bandYs.Count > (bandLow.HasValue ? 1 : 0) ? bandYs[bandYs.Count - 1] : 0,
                       Left, plotW, red);
        }

        private void ShowWaiting(double w, Brush text, string? emptyTip = null)
        {
            EnsureLayout(w, Cv.ActualHeight, 0, 0, text, text, text, "");
            foreach (var g in _gridLines) g.Visibility = Visibility.Collapsed;
            foreach (var l in _yLabels) l.Visibility = Visibility.Collapsed;
            foreach (var l in _xLabels) l.Visibility = Visibility.Collapsed;
            foreach (var p in _polys) p.Visibility = Visibility.Collapsed;
            UpdateBand(_bandLoLine, _bandLoText, null, 0, Left, w - Left - Right, text);
            UpdateBand(_bandHiLine, _bandHiText, null, 0, Left, w - Left - Right, text);
            if (_unitText is not null) _unitText.Visibility = Visibility.Collapsed;
            if (_waitText is null) return;
            _waitText.Text = string.IsNullOrEmpty(emptyTip)
                ? Localization.Lang.Pick("等待本段数据…", "Waiting for this stage…")
                : emptyTip!;
            _waitText.Visibility = Visibility.Visible;
            Canvas.SetLeft(_waitText, Left);
            Canvas.SetTop(_waitText, Top + (Cv.ActualHeight - Top - Bottom) / 2);
        }

        private void HideWaiting()
        {
            if (_waitText is not null) _waitText.Visibility = Visibility.Collapsed;
            if (_unitText is not null) _unitText.Visibility = Visibility.Visible;
            foreach (var g in _gridLines) g.Visibility = Visibility.Visible;
            foreach (var l in _yLabels) l.Visibility = Visibility.Visible;
            foreach (var l in _xLabels) l.Visibility = Visibility.Visible;
        }

        private static void UpdateBand(Line? line, TextBlock? txt, double? value, double y,
                                       double left, double plotW, Brush brush)
        {
            if (line is null || txt is null) return;
            if (!value.HasValue)
            {
                line.Visibility = Visibility.Collapsed;
                txt.Visibility = Visibility.Collapsed;
                return;
            }
            line.Visibility = Visibility.Visible;
            line.X1 = left; line.X2 = left + plotW; line.Y1 = y; line.Y2 = y;
            line.Stroke = brush;
            txt.Visibility = Visibility.Visible;
            txt.Text = value.Value.ToString("F0", CultureInfo.InvariantCulture);
            txt.Foreground = brush;
            Canvas.SetLeft(txt, 4);
            Canvas.SetTop(txt, y - 8);
        }

        /// <summary>尺寸 / 线条数 / 红线数变了才重搭元素；平常每秒只更新数值。</summary>
        private void EnsureLayout(double w, double h, int seriesCount, int bandCount,
                                  Brush grid, Brush text, Brush red, string unit)
        {
            var key = $"{w:0.#}x{h:0.#}|{seriesCount}|{bandCount}";
            if (key == _layoutKey) return;
            _layoutKey = key;

            Cv.Children.Clear();
            _gridLines.Clear();
            _yLabels.Clear();
            _xLabels.Clear();
            _polys.Clear();
            _bandLoLine = _bandHiLine = null;
            _bandLoText = _bandHiText = null;

            var plotW = w - Left - Right;
            var plotH = h - Top - Bottom;

            for (var i = 0; i <= GridRows; i++)
            {
                var y = Top + plotH * i / GridRows;
                var line = new Line
                {
                    Stroke = grid, StrokeThickness = 1, Opacity = 0.6,
                    X1 = Left, X2 = Left + plotW, Y1 = y, Y2 = y
                };
                _gridLines.Add(line);
                Cv.Children.Add(line);

                var lbl = new TextBlock
                {
                    FontSize = 10, Foreground = text, IsHitTestVisible = false,
                    Width = Left - 6, TextAlignment = TextAlignment.Right
                };
                Canvas.SetLeft(lbl, 4);
                Canvas.SetTop(lbl, y - 8);
                _yLabels.Add(lbl);
                Cv.Children.Add(lbl);
            }

            for (var i = 0; i < XTicks; i++)
            {
                var lbl = new TextBlock { FontSize = 10, Foreground = text, IsHitTestVisible = false, Width = 40 };
                _xLabels.Add(lbl);
                Cv.Children.Add(lbl);
            }

            _unitText = new TextBlock
            {
                Text = Localization.Lang.IsEnglish ? "Unit: " + unit : "单位：" + unit,
                FontSize = 10, Foreground = text, IsHitTestVisible = false
            };
            Canvas.SetLeft(_unitText, Left + 4);
            Canvas.SetTop(_unitText, 2);
            Cv.Children.Add(_unitText);

            _waitText = new TextBlock
            {
                Text = Localization.Lang.Pick("等待本段数据…", "Waiting for this stage…"),
                FontSize = 12, Foreground = text,
                IsHitTestVisible = false, Visibility = Visibility.Collapsed
            };
            Cv.Children.Add(_waitText);

            for (var i = 0; i < seriesCount; i++)
            {
                var poly = new Polyline { StrokeThickness = 1.6, SnapsToDevicePixels = true };
                _polys.Add(poly);
                Cv.Children.Add(poly);
            }

            if (bandCount > 0)
            {
                _bandLoLine = new Line
                {
                    Stroke = red, StrokeThickness = 1.2, Opacity = 0.5,
                    StrokeDashArray = new DoubleCollection(new[] { 4.0, 3.0 }),
                    Visibility = Visibility.Collapsed
                };
                _bandLoText = new TextBlock { FontSize = 10, Foreground = red, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
                Cv.Children.Add(_bandLoLine);
                Cv.Children.Add(_bandLoText);
            }
            if (bandCount > 1)
            {
                _bandHiLine = new Line
                {
                    Stroke = red, StrokeThickness = 1.2, Opacity = 0.5,
                    StrokeDashArray = new DoubleCollection(new[] { 4.0, 3.0 }),
                    Visibility = Visibility.Collapsed
                };
                _bandHiText = new TextBlock { FontSize = 10, Foreground = red, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
                Cv.Children.Add(_bandHiLine);
                Cv.Children.Add(_bandHiText);
            }
        }
    }
}
