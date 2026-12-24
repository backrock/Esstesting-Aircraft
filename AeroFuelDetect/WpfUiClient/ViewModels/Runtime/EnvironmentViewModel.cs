// =============================================================================
// EnvironmentViewModel：环境与整定值（不是采集值，来自 IniSetting.ini 或操作员手填）
//   SampleId / HoseModel / EnvTemp / EnvHumidity / TestDate —— 旧 Form1B 基本信息，报告直读
//   HeatCapacity —— 热容（计算热流速率用）
//   SafeMove —— 回原点的安全移动量
//   D_Data1..8 —— 旧 Form1C 定位坐标（十进制原值，50 单位 = 1 厘米；
//                十六进制帧由 C++ 的 HEX4W2 口径生成，界面不再换算）
//   ArRot / ArHeight / ArDist —— 定位页 A 区只读实时位置（旋转 ±4348↔±90°，高度/距离 1 坐标 = 10 脉冲）
// 这些值的写入方是 CoreBridge.ApplyIni（读 ini 后灌进来），页面只读。
// =============================================================================
using System.Globalization;

namespace WpfAppUI.ViewModels
{
    public sealed class EnvironmentViewModel : NotifyVm
    {
        // ---------------- IniSetting.ini, loaded once from the DLL ----------------
        public string SampleId { get; set; } = "";
        public string HoseModel { get; set; } = "";
        public double EnvTemp { get; set; }
        public double EnvHumidity { get; set; }
        public string TestDate { get; set; } = "";
        public double HeatCapacity { get; set; } = 227;
        public double SafeMove { get; set; } = 1800;

        // 旧 Form1B 十项基本信息：手填，只存内存，报告生成时直接读取。
        public BasicInfo BasicInfo { get; } = new()
        {
            TestDate = System.DateTime.Now.ToString("yyyy-MM-dd"),
            FireSeconds = "300"
        };

        // Form1C positioning coordinates. DECIMAL, exactly what the operator typed in
        // the old textboxes (50 units = 1 cm). The C++ engine turns them into 4 hex
        // digits for the FINS frame, the same way the old HEX4W2() did.
        private string _d1 = "";
        public string D_Data1 { get => _d1; set => Set(ref _d1, value); }
        private string _d2 = "";
        public string D_Data2 { get => _d2; set => Set(ref _d2, value); }
        private string _d3 = "";
        public string D_Data3 { get => _d3; set => Set(ref _d3, value); }
        private string _d4 = "";
        public string D_Data4 { get => _d4; set => Set(ref _d4, value); }
        private string _d5 = "";
        public string D_Data5 { get => _d5; set => Set(ref _d5, value); }
        private string _d6 = "";
        public string D_Data6 { get => _d6; set => Set(ref _d6, value); }
        private string _d7 = "";
        public string D_Data7 { get => _d7; set => Set(ref _d7, value); }
        private string _d8 = "";
        public string D_Data8 { get => _d8; set => Set(ref _d8, value); }

        // ---- 定位页实时位置（AR 区只读，A275~A278 / A322~A323）----
        // 旋转：±4348 ↔ ±90°，显示成角度；高度/距离：1 坐标 = 10 脉冲，÷10 显示。
        private int _arRot; public int ArRot { get => _arRot; set { if (Set(ref _arRot, value)) OnPropertyChanged(nameof(ArRotDisplay)); } }
        private int _arHeight; public int ArHeight { get => _arHeight; set { if (Set(ref _arHeight, value)) OnPropertyChanged(nameof(ArHeightDisplay)); } }
        private int _arDist; public int ArDist { get => _arDist; set { if (Set(ref _arDist, value)) { OnPropertyChanged(nameof(ArDistDisplay)); OnPropertyChanged(nameof(Dm0074GapDisplay)); OnPropertyChanged(nameof(TargetGapTip)); } } }
        private bool _arOk; public bool ArOk { get => _arOk; set { if (Set(ref _arOk, value)) { OnPropertyChanged(nameof(ArRotDisplay)); OnPropertyChanged(nameof(ArHeightDisplay)); OnPropertyChanged(nameof(ArDistDisplay)); OnPropertyChanged(nameof(Dm0074GapDisplay)); OnPropertyChanged(nameof(TargetGapTip)); } } }
        // AR 两帧原始报文（TX/RX/结束码），由 C++ 快照带上来，界面原样显示，不做二次解释。
        private string _arFrameText = ""; public string ArFrameText { get => _arFrameText; set => Set(ref _arFrameText, value); }
        public string ArRotDisplay => ArOk
            ? (ArRot / 4348.0 * 90.0).ToString("F1", CultureInfo.InvariantCulture) + "°"
            : "--";
        public string ArHeightDisplay => ArOk
            ? WpfAppUI.Interop.PlcCoord.ToCoord(ArHeight).ToString("F1", CultureInfo.InvariantCulture) : "--";
        public string ArDistDisplay => ArOk
            ? WpfAppUI.Interop.PlcCoord.ToCoord(ArDist).ToString("F1", CultureInfo.InvariantCulture) : "--";

        // ---- 目标距离（只读，定位页一行显示）----
        // 由 C++ 在定位窗口期按需读回来的目标值；平时不读就是 0（显示 --）。
        // 界面按十进制显示（操作员看的是坐标数字，不是寄存器里的十六进制字样）。
        private int _dm0074;
        public int Dm0074
        {
            get => _dm0074;
            set
            {
                if (Set(ref _dm0074, value))
                {
                    OnPropertyChanged(nameof(Dm0074Display));
                    OnPropertyChanged(nameof(Dm0074GapDisplay));
                }
            }
        }
        public string Dm0074Display => Dm0074 == 0
            ? "--"
            : Dm0074.ToString(CultureInfo.InvariantCulture);
        public string Dm0074GapDisplay
        {
            get
            {
                if (Dm0074 == 0) return "--";
                if (!ArOk) return "--";
                var gap = Dm0074 - ArDist;       // 同为脉冲原值（1 坐标 = 10 脉冲），直接相减
                return gap.ToString(CultureInfo.InvariantCulture);
            }
        }

        // ---- 目标位置（界面回填）----
        // 点左侧某行的「定位」后，把该行的高度/距离写进这两格，跟原型 lc.target.h / lc.target.d 一致：
        // 目标位置只有高度、距离两个坐标（用户 2026-12-24「点击定位后 坐标要显示到目标坐标」）。
        // PLC 回读的 0074（Dm0074）不再占这两格，只在距离格的 ToolTip 里给出与实到之差。
        private string _targetHeight = "--";
        public string TargetHeightText { get => _targetHeight; set => Set(ref _targetHeight, value); }
        private string _targetDist = "--";
        public string TargetDistText
        {
            get => _targetDist;
            set { if (Set(ref _targetDist, value)) OnPropertyChanged(nameof(TargetGapTip)); }
        }

        /// <summary>定位按钮点下后回填目标位置；空值显示 --。</summary>
        public void SetTarget(string? heightWord, string? distWord)
        {
            TargetHeightText = string.IsNullOrWhiteSpace(heightWord) ? "--" : heightWord.Trim();
            TargetDistText = string.IsNullOrWhiteSpace(distWord) ? "--" : distWord.Trim();
            OnPropertyChanged(nameof(TargetGapTip));
        }

        /// <summary>距离格的 ToolTip：目标距离与实到距离之差（同为脉冲原值，直接相减）。</summary>
        public string TargetGapTip
        {
            get
            {
                if (!int.TryParse(_targetDist, NumberStyles.Integer, CultureInfo.InvariantCulture, out var target))
                    return "目标距离与实到距离之差：还没选目标（点左侧行的「定位」）";
                if (!ArOk) return "目标距离与实到距离之差：实到值还没读回来";
                return $"目标 {target} − 实到 {ArDist} = {target - ArDist}（0 表示已经走到）";
            }
        }

        // ---- 最后一次实际下发的 8 字坐标（D006E..D0075 原文，定位页下发成功后写这里）----
        // 顺序：字1/2 温度位高度/距离、字3/4 热流位高度/距离、字5/6 样品位高度/距离、字7 安全移动、字8 恒 0。
        // 用途：判到位之后那段"续读 2 秒"要拿它当目标，跟 A 区读回来的显示值直接比，
        // 不做单位换算（下发多少就跟读数比多少）。没下发过就是 null。
        public string[]? LastPosWords { get; set; }
    }
}
