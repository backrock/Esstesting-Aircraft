using System;
using System.Globalization;

namespace WpfAppUI.Common
{
    /// <summary>
    /// 界面数值格式化的唯一入口：小数位与“--”占位都收在这里。
    /// 以前每个 ViewModel 各写一遍 <c>double.IsFinite(x) ? x.ToString("F1") : "--"</c>，
    /// 同一个物理量在几处出现就会有几种小数位，改口径要动十几处；现在只改这一个文件。
    /// 口径（用户定）：温度 / 流量 / 角度 / 坐标一位，热流速率与热通量两位，寄存器这类整数不带小数。
    /// </summary>
    public static class Nums
    {
        /// <summary>没数时界面显示的占位。</summary>
        public const string Empty = "--";

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        /// <summary>温度类：一位小数；NaN / 无穷出占位（热电偶开路是 7FFF，上层已转 NaN）。</summary>
        public static string Temp(double value) => Finite(value) ? value.ToString("F1", Inv) : Empty;

        /// <summary>温度类，只认正值：进水、出水温度 0 视为没采到，显示占位。</summary>
        public static string TempPositive(double value)
            => Finite(value) && value > 0 ? value.ToString("F1", Inv) : Empty;

        /// <summary>热流速率、热通量：两位小数。</summary>
        public static string Heat(double value) => Finite(value) ? value.ToString("F2", Inv) : Empty;

        /// <summary>流量、角度、坐标：一位小数（坐标是 plc::PlcCoordService 换算完的工程量，不带单位后缀）。</summary>
        public static string Flow(double value) => Finite(value) ? value.ToString("F1", Inv) : Empty;

        private static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
    }
}
