// 热流速率 Q 的唯一一份计算（2026-12-18 定：一律用真实水流量，不再用固定热容 227）。
//
//   Q[W] = ṁ·C·ΔT = ρ·C·V̇·(T9 − T8)
//   流量给的是 L/min（水流速率），换成 m³/s 要 ÷60000（1 L/min = 1/60000 m³/s）：
//   Q = 998.98 × 4189 / 60000 × V̇[L/min] × ΔT ≈ 69.745 × V̇ × ΔT
//
//   3.6 L/min 时 ≈ 251.1 W/℃；旧工程那个固定 227 W/℃ 相当于 3.25 L/min，
//   两套口径差 10.7%，现在统一按真实流量走，流量变 Q 就跟着变。
//
// 热通量 q[kW/m²] = Q / A / 1000，A = 0.0151613 m²（铜管外表面）。
using System;

namespace WpfAppUI.Services
{
    public static class HeatCalcService
    {
        public const double kWaterRho = 998.98;         // kg/m³
        public const double kWaterCp = 4189.0;          // J/(kg·℃)，4.189 kJ/(kg·℃)
        public const double kWattsPerLpmPerC = kWaterRho * kWaterCp / 60000.0;  // ≈69.745
        public const double kHeatAreaM2 = 0.0151613;    // 受热面积 A（铜管外表面）

        /// <summary>热流速率（W）。流量或进/出水任一无效（0/断偶/没读到）就给 NaN（界面/表格留空）。</summary>
        public static double Watts(double flowLpm, double tIn, double tOut)
        {
            if (!double.IsFinite(flowLpm) || flowLpm <= 0) return double.NaN;
            if (!WaterRule.Valid(tIn) || !WaterRule.Valid(tOut)) return double.NaN;
            return kWattsPerLpmPerC * flowLpm * (tOut - tIn);
        }

        /// <summary>热通量（kW/m²）= 热流速率 ÷ A ÷ 1000。</summary>
        public static double FluxKwM2(double watts) =>
            double.IsFinite(watts) ? watts / (kHeatAreaM2 * 1000.0) : double.NaN;
    }
}
