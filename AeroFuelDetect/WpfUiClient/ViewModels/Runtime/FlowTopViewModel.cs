// =============================================================================
// FlowTopViewModel：一个流程自己的“顶部读数”（水流速率 / 进水温 / 出水温 / 平均热流速率 / 平均热通量）
//
// 两条流程的数据完全独立：样品测试页看 MAIN 自己的，热电偶校准页看 CAL 自己的。
// 数值来源是那条流程的后台事务在段内按秒推过来的行包（进/出水取段内 120 秒窗口均值），
// 只有该流程“开始试验”时才归零，切页、跑完停止都不清。
// =============================================================================
using System.Globalization;

namespace WpfAppUI.ViewModels
{
    public sealed class FlowTopViewModel : NotifyVm
    {
        private double _waterRate = double.NaN;
        private double _waterIn = double.NaN;
        private double _waterOut = double.NaN;
        private double _heatRate = double.NaN;
        private double _heatFlux = double.NaN;

        private static string F(double v, string fmt) =>
            double.IsFinite(v) ? v.ToString(fmt, CultureInfo.InvariantCulture) : "--";

        public string WaterRateDisplay => F(_waterRate, "F1");
        public string WaterInDisplay => F(_waterIn, "F2");
        public string WaterOutDisplay => F(_waterOut, "F2");
        public string HeatRateDisplay => F(_heatRate, "F2");
        public string HeatFluxDisplay => F(_heatFlux, "F2");

        /// <summary>
        /// 本流程自己的一行数据到了：顶部五格一起更新。
        /// 段末补行 / 等待段可能只有部分字段（其余是 NaN），这几格保持上一次的数，不跟着变 "--"。
        /// </summary>
        internal void Set(double waterRate, double waterIn, double waterOut, double heatRate, double heatFlux)
        {
            if (double.IsFinite(waterRate)) _waterRate = waterRate;
            if (double.IsFinite(waterIn)) _waterIn = waterIn;
            if (double.IsFinite(waterOut)) _waterOut = waterOut;
            if (double.IsFinite(heatRate)) _heatRate = heatRate;
            if (double.IsFinite(heatFlux)) _heatFlux = heatFlux;
            NotifyDisplays();
        }

        /// <summary>只在本流程“开始试验”时调用：全部回到 "--"。</summary>
        internal void Reset()
        {
            _waterRate = _waterIn = _waterOut = _heatRate = _heatFlux = double.NaN;
            NotifyDisplays();
        }

        private void NotifyDisplays()
        {
            OnPropertyChanged(nameof(WaterRateDisplay));
            OnPropertyChanged(nameof(WaterInDisplay));
            OnPropertyChanged(nameof(WaterOutDisplay));
            OnPropertyChanged(nameof(HeatRateDisplay));
            OnPropertyChanged(nameof(HeatFluxDisplay));
        }
    }
}
