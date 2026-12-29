// =============================================================================
// 曲线视窗（缩放 / 平移 / 窗口选择）—— 原 PageTrend.xaml.cs 的一部分，2026-12-14 拆出
// 只管“看哪一段”：默认窗口、缩放后窗口、拖动后的落差、窗口夹取。
// 不碰画布、不碰数据源，滚轮/拖动的手势仍在页面里，这里只做算术。
// =============================================================================
using System;
using System.Collections.Generic;
using WpfAppUI.Model;

namespace WpfAppUI.Controls
{
    internal sealed class TrendViewport
    {
        /// <summary>true = 已被人为缩放/平移，窗口由下面两个值决定；false = 自动跟随。</summary>
        internal bool ZoomMode { get; set; }
        internal long ViewStartTs { get; set; }   // 人选定窗口的起点时间戳
        internal long ViewSpanMs { get; set; }    // 人选定窗口的跨度
        internal long ViewLagMs { get; set; }     // 窗口右端落后最新数据多少毫秒：拖完保持这个落差继续往前滑，不跳回
        internal long DragStartTs { get; set; }   // 本次拖动开始时的窗口起点

        internal long DataFirstTs { get; private set; }
        internal long DataLastTs { get; private set; }
        internal long CurStartTs { get; private set; }   // 本次绘制实际用的窗口（滚轮以它为基准）
        internal long CurSpanMs { get; private set; }

        /// <summary>未缩放时的默认窗口宽度（毫秒）：取窗口上限与数据全长里较小的那个。</summary>
        internal long DefaultSpanMs(int windowSec)
        {
            long dataSpan = Math.Max(1000L, DataLastTs - DataFirstTs);
            long cap = (long)Math.Max(10, windowSec) * 1000L;
            return Math.Min(cap, dataSpan);
        }

        /// <summary>复位：回到自动跟随最新数据。</summary>
        internal void Reset()
        {
            ZoomMode = false;
            ViewSpanMs = 0;
            ViewLagMs = 0;
        }

        internal void ClampView(ref long start, ref long span)
        {
            long maxSpan = Math.Max(2000L, DataLastTs - DataFirstTs);
            if (span < 2000L) span = 2000L;
            if (span > maxSpan) span = maxSpan;
            if (start + span > DataLastTs) start = DataLastTs - span;
            if (start < DataFirstTs) start = DataFirstTs;
        }

        /// <summary>
        /// 决定这一帧画哪一段：实时模式是弹性窗口（先从 0 长到上限，到顶后整体右移），
        /// 缩放只改窗口宽度，拖动改的是“落后最新多少秒”，松手后保持落差继续往前滑。
        /// ignoreZoom=true 只给底部小看板用（固定 120 秒窗口，不看主图缩放）。
        /// </summary>
        internal void SeriesWindow(IReadOnlyList<TrendPointModel> series, bool live, int windowSec,
                                   out long startTs, out long spanMs, bool ignoreZoom = false)
        {
            long firstTs = series[0].Ts;
            long lastTs = series[series.Count - 1].Ts;
            spanMs = Math.Max(1, lastTs - firstTs);
            if (live)
            {
                long cap = (long)Math.Max(10, windowSec) * 1000L;
                spanMs = Math.Min(cap, Math.Max(spanMs, 1000L));
            }
            startTs = live ? lastTs - spanMs : firstTs;

            if (!ignoreZoom && ZoomMode && ViewSpanMs > 0)
            {
                spanMs = Math.Min(ViewSpanMs, Math.Max(1000L, lastTs - firstTs));
                startTs = IsDragActive ? ViewStartTs : lastTs - ViewLagMs - spanMs;
                if (startTs < firstTs) startTs = firstTs;
                if (startTs + spanMs > lastTs) startTs = Math.Max(firstTs, lastTs - spanMs);
            }

            if (ignoreZoom) return;   // 小看板用不到主图的窗口基准
            DataFirstTs = firstTs;
            DataLastTs = lastTs;
            CurStartTs = startTs;
            CurSpanMs = spanMs;
        }

        /// <summary>拖动进行中：窗口以拖动起点为准，不跟最新数据滑。</summary>
        internal bool IsDragActive { get; set; }

        /// <summary>滚轮缩放一步：以鼠标所在比例 frac 为锚点缩放，返回新窗口。</summary>
        internal (long Start, long Span) ZoomStep(double frac, int wheelDelta, int windowSec)
        {
            long span = ViewSpanMs > 0 ? ViewSpanMs : DefaultSpanMs(windowSec);
            long start = ViewSpanMs > 0 ? DataLastTs - ViewLagMs - ViewSpanMs : DataFirstTs;
            if (start < DataFirstTs) start = DataFirstTs;
            long anchor = start + (long)(span * frac);

            double factor = wheelDelta > 0 ? 0.8 : 1.25;    // 上滚放大，下滚缩小
            long newSpan = (long)Math.Round(span * factor);
            long newStart = anchor - (long)(newSpan * frac);
            ClampView(ref newStart, ref newSpan);
            return (newStart, newSpan);
        }

        /// <summary>拖动一步：往右拖 = 看更早的数据，位移按像素比例换算成时间。</summary>
        internal (long Start, long Span) DragStep(double dx, double plotW)
        {
            long span = DragStartSpanMs;
            long start = DragStartTs - (long)(dx / plotW * span);
            ClampView(ref start, ref span);
            return (start, span);
        }

        internal long DragStartSpanMs { get; set; }
    }
}
