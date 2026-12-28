// =============================================================================
// SampleRow：两条流程页表格（旧 Form1D 的 17 列）里的一行。
//   数据行：按秒一行，T1..T7 为这一秒内各热电偶的均值（由 CoreBridge 每秒结算）。
//   分隔行已取消：段名提示只进状态日志，表格只有真实数据行（Note 仅作 CSV 列留空）。
// 表格里的算术（AvgT2T6、kPa 换算、-- 占位）都放在这里，XAML 只做绑定。
// =============================================================================
using System.Globalization;

namespace WpfAppUI.ViewModels
{
    /// <summary>One row of the 17 column table on the old Form1D.</summary>
    public sealed class SampleRow
    {
        public int No { get; set; }
        public string Date { get; set; } = "";
        public string Time { get; set; } = "";
        public int TestSeconds { get; set; }            // 测试时间 S
        public double T1 { get; set; }
        public double T2 { get; set; }
        public double T3 { get; set; }
        public double T4 { get; set; }
        public double T5 { get; set; }
        public double T6 { get; set; }
        public double T7 { get; set; }
        public double AvgT2T6 => (T2 + T3 + T4 + T5 + T6) / 5.0;
        public double WaterIn { get; set; }
        public double WaterOut { get; set; }
        // 表列“水流量 L/min”：现场没有水流量计，取 IniSetting.ini 的 SCANSHUC29
        // 水流速率设定值（旧 Form1D 第 11 列同样是 TextBox9 设定值），不是实测。
        public double WaterRate { get; set; }          // 水流量 L/min（设定值）
        public double HeatRate { get; set; }           // 热流速率 W = ρ·C·V̇·(出水 − 进水)，见 Interop\HeatCalc.cs
        public double HeatFlux { get; set; }           // 热通量 kW/m2
        public double Pressure { get; set; }           // 流体压力 bar
        public double PressureKpa => Pressure * 100.0; // 表格按 kPa 显示（旧 Form1D 列名）
        public double FluidTemp { get; set; }          // 流体温度 ℃
        public double Flow { get; set; }               // 流体流量 L/min
        public string PressureKpaDisplay => double.IsFinite(PressureKpa)
            ? PressureKpa.ToString("F0", CultureInfo.InvariantCulture) : "--";
        public string FluidTempDisplay => double.IsFinite(FluidTemp)
            ? FluidTemp.ToString("F1", CultureInfo.InvariantCulture) : "--";
        public string FlowDisplay => double.IsFinite(Flow)
            ? Flow.ToString("F2", CultureInfo.InvariantCulture) : "--";
        public string State { get; set; } = "";

        /// <summary>这一行属于哪一段（温度段 / 热流段 / 样品段 / 回热流段 / 回温度段）；空 = 不在段内。
        /// 全过程数据按这个字段分段落盘、分段读取（结果页只画样品段曲线，报告只取样品段）。</summary>
        public string Segment { get; set; } = "";

        // 段分隔行已取消（CoreBridge 不再往表格插“—— 热流段 ——”行），Note 只作 CSV 第 20 列留空占位。
        public string Note { get; set; } = "";
        /// <summary>表格第一列：数据行显示这一行的采集时刻（hh:mm:ss.fff），
        /// 秒数只留在导出表（测试秒列）。</summary>
        public string TimeCell => string.IsNullOrWhiteSpace(Time)
            ? TestSeconds.ToString(CultureInfo.InvariantCulture)
            : Time;
    }
}
