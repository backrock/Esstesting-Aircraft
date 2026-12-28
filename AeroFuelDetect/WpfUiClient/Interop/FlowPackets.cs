// =============================================================================
// 流程线程 → UI 线程的唯一通道（2026-12-14 v5）
//
// 流程的“后台事务”（每个页面一个 CS）负责取帧、累加、1 秒结算、满 120 秒定版，
// 结算结果只打包成下面这几个纯数据包扔进队列；UI 线程按自己的节拍取走，
// 只做“插行 / 赋值 / 画曲线”，不做任何统计。两边不共享任何可变的业务对象。
// =============================================================================
using System;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Interop
{
    /// <summary>一秒一行：左侧时间 + 七个热电偶秒均值 + 该秒的瞬时通道值。</summary>
    internal readonly struct FlowRowPacket
    {
        public readonly DateTime Time;
        public readonly double T1, T2, T3, T4, T5, T6, T7;
        public readonly double WaterIn, WaterOut;   // 该秒瞬时 T8 / T9（表格列，不是顶部均值）
        public readonly double WaterRate;           // 水流速率
        public readonly double HeatRate;            // 该秒瞬时热流速率（ρ·C·V̇·(T9−T8)）
        public readonly double HeatFlux;
        public readonly double Pressure, FluidTemp, Flow;
        public readonly int TestSeconds;            // 表格“测试秒数”：报告行从 1 起，全过程行按段内秒数
        public readonly bool InReport;              // true = 进报告表格（只有样品段且燃烧满 120 秒之后的行）
        public readonly string Segment;             // 这一行属于哪一段（温度段 / 回温度段 …），空 = 不在段内

        public FlowRowPacket(DateTime time,
            double t1, double t2, double t3, double t4, double t5, double t6, double t7,
            double waterIn, double waterOut, double waterRate,
            double heatRate, double heatFlux, double pressure, double fluidTemp, double flow,
            int testSeconds, bool inReport, string segment)
        {
            Time = time;
            T1 = t1; T2 = t2; T3 = t3; T4 = t4; T5 = t5; T6 = t6; T7 = t7;
            WaterIn = waterIn; WaterOut = waterOut; WaterRate = waterRate;
            HeatRate = heatRate; HeatFlux = heatFlux;
            Pressure = pressure; FluidTemp = fluidTemp; Flow = flow;
            TestSeconds = testSeconds;
            InReport = inReport;
            Segment = segment;
        }

        /// <summary>七个热电偶打包成一份，喂平均值那块时只传一个参数。</summary>
        public Thermocouples Temps => new(T1, T2, T3, T4, T5, T6, T7);
    }

    /// <summary>七个热电偶的平均值（段满 120 秒或段末结算时都会有）。</summary>
    internal readonly struct FlowAvgPacket
    {
        public readonly double T1, T2, T3, T4, T5, T6, T7;
        public readonly int Frames;
        public readonly bool Freeze;   // 段末/满 120 秒定版：界面不再改动

        public FlowAvgPacket(double t1, double t2, double t3, double t4, double t5, double t6,
                             double t7, int frames, bool freeze)
        {
            T1 = t1; T2 = t2; T3 = t3; T4 = t4; T5 = t5; T6 = t6; T7 = t7;
            Frames = frames; Freeze = freeze;
        }

        /// <summary>七个热电偶打包成一份，喂平均值那块时只传一个参数。</summary>
        public Thermocouples Temps => new(T1, T2, T3, T4, T5, T6, T7);
    }

    /// <summary>表格里的分隔行（“—— 温度段 ——”）或需要写进界面日志的一行字。</summary>
    internal readonly struct FlowNotePacket
    {
        public readonly string Text;
        public readonly bool IsTableNote;

        public FlowNotePacket(string text, bool isTableNote)
        {
            Text = text; IsTableNote = isTableNote;
        }
    }
}
