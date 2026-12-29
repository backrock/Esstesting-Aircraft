// =============================================================================
// 流程线程 → UI 线程的唯一通道（2026-12-14 v5）
//
// 流程的“后台事务”（每个页面一个 CS）负责取帧、累加、1 秒结算、满 120 秒定版，
// 结算结果只打包成下面这几个纯数据包扔进队列；UI 线程按自己的节拍取走，
// 只做“插行 / 赋值 / 画曲线”，不做任何统计。两边不共享任何可变的业务对象。
// =============================================================================
using System;
using WpfAppUI.Model;

namespace WpfAppUI.Model
{
    /// <summary>一秒一行：左侧时间 + 七个热电偶秒均值 + 该秒的瞬时通道值。</summary>
    internal readonly struct FlowRowPacketModel
    {
        public readonly DateTime Time;
        // 七路热电偶打包成一份（2026-12-29 起不再存 7 个独立字段、再拼一次 Thermocouples）。
        public readonly Thermocouples Temps;
        public readonly double WaterIn, WaterOut;   // 该秒瞬时进水 / 出水（表格列，不是顶部实时格）
        public readonly double WaterRate;           // 水流速率
        public readonly double HeatRate;            // 该秒瞬时热流速率（ρ·C·V̇·(出水−进水)）
        public readonly double HeatFlux;
        public readonly double Pressure, FluidTemp, Flow;
        public readonly int TestSeconds;            // 表格“测试秒数”：报告行从 1 起，全过程行按段内秒数
        public readonly bool InReport;              // true = 进报告表格（只有样品段且燃烧满 120 秒之后的行）
        public readonly string Segment;             // 这一行属于哪一段（温度段 / 回温度段 …），空 = 不在段内

        public FlowRowPacketModel(DateTime time,
            Thermocouples temps,
            double waterIn, double waterOut, double waterRate,
            double heatRate, double heatFlux, double pressure, double fluidTemp, double flow,
            int testSeconds, bool inReport, string segment)
        {
            Time = time;
            Temps = temps;
            WaterIn = waterIn; WaterOut = waterOut; WaterRate = waterRate;
            HeatRate = heatRate; HeatFlux = heatFlux;
            Pressure = pressure; FluidTemp = fluidTemp; Flow = flow;
            TestSeconds = testSeconds;
            InReport = inReport;
            Segment = segment;
        }

        // 表格行与落盘仍按 T1..T7 单个读，这里只给只读访问器，调用方签名不用改。
        public double T1 => Temps[0];
        public double T2 => Temps[1];
        public double T3 => Temps[2];
        public double T4 => Temps[3];
        public double T5 => Temps[4];
        public double T6 => Temps[5];
        public double T7 => Temps[6];
    }

    /// <summary>七个热电偶的平均值（段满 120 秒或段末结算时都会有）。</summary>
    internal readonly struct FlowAvgPacketModel
    {
        public readonly Thermocouples Temps;   // 七路均值，同样打包一份
        public readonly int Frames;
        public readonly bool Freeze;   // 段末/满 120 秒定版：界面不再改动

        public FlowAvgPacketModel(Thermocouples temps, int frames, bool freeze)
        {
            Temps = temps;
            Frames = frames; Freeze = freeze;
        }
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
