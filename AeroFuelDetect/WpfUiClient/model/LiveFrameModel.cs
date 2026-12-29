// =============================================================================
// 两个「一次喂一整帧」的小数据包（替代 13 个 / 7 个平铺参数）
//   Thermocouples：七个热电偶的一次读数，带下标与 T2..T6 平均（报告口径 AVG）。
//   LiveFrameModel    ：看板每秒要的全部现场值 —— PLC 是否在线 + 七路热电偶 + 样品段五路。
//
// 都做成 readonly struct：栈上复制（不到 100 字节），不产生 GC 压力，
// 也不跟任何 ViewModel / Packet 类型绑死，谁有数据谁 new 一份传进来就行。
// =============================================================================
using System;

namespace WpfAppUI.Model
{
    /// <summary>七个热电偶读数（T1~T7），NaN 表示该路没有值。</summary>
    public readonly struct Thermocouples
    {
        public const int Count = 7;

        public readonly double T1, T2, T3, T4, T5, T6, T7;

        public Thermocouples(double t1, double t2, double t3, double t4, double t5, double t6, double t7)
        {
            T1 = t1; T2 = t2; T3 = t3; T4 = t4; T5 = t5; T6 = t6; T7 = t7;
        }

        /// <summary>按 0..6 取，越界按 NaN 处理，方便按通道循环。</summary>
        public double this[int i] => i switch
        {
            0 => T1, 1 => T2, 2 => T3, 3 => T4, 4 => T5, 5 => T6, 6 => T7,
            _ => double.NaN
        };

        /// <summary>报告口径的 AVG：T2~T6 五个的平均（旧 LabelW8）。</summary>
        public double Mean2To6 => (T2 + T3 + T4 + T5 + T6) / 5.0;
    }

    /// <summary>看板每秒吃的一整帧现场值。</summary>
    public readonly struct LiveFrameModel
    {
        public readonly bool PlcOk;
        public readonly Thermocouples Temps;
        public readonly double PIn, POut, TIn, TOut, Flow;

        public LiveFrameModel(bool plcOk, in Thermocouples temps,
                         double pIn, double pOut, double tIn, double tOut, double flow)
        {
            PlcOk = plcOk;
            Temps = temps;
            PIn = pIn; POut = pOut; TIn = tIn; TOut = tOut; Flow = flow;
        }
    }
}
