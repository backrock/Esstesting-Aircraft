// PLC 口径的唯一一份实现（C# 侧）。改这里，界面所有显示/判定一起变。
//   · 坐标 <-> 脉冲：1 坐标 = 10 脉冲（与 C++ plc::CoordToPulse 同口径）
//   · 8 字坐标批 D006E~D0075 里三轴距离字下标（0 基）
//   · DM0018 / DM001A 的十进制取位（不能当二进制位掩码：2222 是四路全"断"）
//   · 进/出水温度的有效性（0 是假值/没值，不参与换算、显示留空）
using System;

namespace WpfAppUI.Services
{
    public static class PlcCoordService
    {
        public const int PulsePerCoord = 10;                 // 1 坐标 = 10 脉冲
        // 2026-12-29：删掉 WordTemp/WordHeat/WordSample 三个常量（零引用）。
        // 坐标按 8 个字整块下发（D006E..D0075），各段第几个字由下发顺序决定，不靠这三个索引。

        /// <summary>脉冲 -> 坐标（显示口径）。</summary>
        public static double ToCoord(double pulses) => pulses / PulsePerCoord;

        /// <summary>4 位十进制串（千位在前），先把负数/超 4 位归一。</summary>
        public static string Digits(int raw) => ((raw % 10000 + 10000) % 10000).ToString("D4");
    }

    public static class WaterRule
    {
        /// <summary>进/出水温度有效：0 或非有限值都是假值（断偶/没读到），不算。</summary>
        public static bool Valid(double t) => double.IsFinite(t) && t > 0;
    }
}
