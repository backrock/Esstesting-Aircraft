// PLC 口径的唯一一份实现（C# 侧）。改这里，界面所有显示/判定一起变。
//   · 坐标 <-> 脉冲：1 坐标 = 10 脉冲（与 C++ plc::CoordToPulse 同口径）
//   · 8 字坐标批 D006E~D0075 里三轴距离字下标（0 基）
//   · DM0018 / DM001A 的十进制取位（不能当二进制位掩码：2222 是四路全"断"）
//   · 进/出水温度的有效性（0 是假值/没值，不参与换算、显示留空）
using System;

namespace WpfAppUI.Interop
{
    public static class PlcCoord
    {
        public const int PulsePerCoord = 10;                 // 1 坐标 = 10 脉冲
        public const int WordTemp = 1;                       // D006E 起第 2 字 = 温度距离
        public const int WordHeat = 3;                       // 第 4 字 = 热流距离
        public const int WordSample = 5;                     // 第 6 字 = 样品距离

        /// <summary>脉冲 -> 坐标（显示口径）。</summary>
        public static double ToCoord(double pulses) => pulses / PulsePerCoord;

        /// <summary>4 位十进制串（千位在前），先把负数/超 4 位归一。</summary>
        public static string Digits(int raw) => ((raw % 10000 + 10000) % 10000).ToString("D4");

        /// <summary>第 place 位是否为 1：1=个位、2=十位、3=百位、4=千位。</summary>
        public static bool IsOne(int raw, int place)
        {
            if (place < 1 || place > 4) return false;
            var digits = Digits(raw);            // 千 百 十 个
            return digits[4 - place] == '1';
        }
    }

    public static class WaterRule
    {
        /// <summary>进/出水温度有效：0 或非有限值都是假值（断偶/没读到），不算。</summary>
        public static bool Valid(double t) => double.IsFinite(t) && t > 0;
    }
}
