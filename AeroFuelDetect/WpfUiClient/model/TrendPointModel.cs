// =============================================================================
// TrendPointModel：曲线页的一帧采样点（内存缓冲，最多 TrendCapacity 个）。
//   串口/仿真那一份是最多 3 个通道（压力/温度/流量）；
//   网口模块那一份把全部通道塞进 Modules，曲线页可任选支路。
//   从 CSV 读回来的历史点没有多通道，Modules 为空，退回单值字段。
// =============================================================================
using System.Collections.Generic;

namespace WpfAppUI.Model
{
    /// <summary>One acquisition sample, kept for the trend chart.</summary>
    public sealed class TrendPointModel
    {
        public long Ts { get; init; }
        public double Pressure { get; init; }
        public double Temperature { get; init; }
        public double Flow { get; init; }

        // 网口模块的全部通道（pressure / pressure2..8 / flow.. / pt1..8）。
        // 一条支路一个压力、一个流量，曲线页要能把 2#、3# 支路和 1# 画在同一张图上；
        // 从 CSV 读回来的历史曲线没有多通道，Modules 为空，退回上面的单值字段。
        public IReadOnlyDictionary<string, double> Modules { get; init; }
            = EmptyModules;

        /// <summary>没有多通道数据时共用的空字典（原来每点 new 一个，一秒 3~4 个垃圾）。</summary>
        public static readonly IReadOnlyDictionary<string, double> EmptyModules
            = new Dictionary<string, double>();
    }
}
