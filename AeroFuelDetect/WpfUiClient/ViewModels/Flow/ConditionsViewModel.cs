// =============================================================================
// ConditionsViewModel：试验条件、时长与曲线轴范围（操作员可改的那些值）
//   基本信息页/样品页：SampleSeconds（样品段时长，统一按秒存 SCANSHUC40；TestMinutes 只是显示视图）
//   样品流程三段保温：PreheatSeconds / TempHoldSeconds / HeatHoldSeconds（秒）
//   校准流程：CalPreBurnSeconds / CalBurnSeconds / HeatBurnSeconds（秒）
//   边界条件：BC1..BC9（IniSetting.ini [Parameter] SCANSHUC21..29），
//             BC9 是水流速率设定值，同时驱动实时值那块 WaterRate（表格第 11 列同源）
//   曲线页轴范围：PressureMin/Max、TempMin/Max、FlowMin/Max、TimeWindowSec
//   仿真开关：Simulate（引擎跑仿真后端时为 true，以 DLL 回读为准）
//
// 关键口径：试验时长的唯一存储是 IniSetting.ini 的 SCANSHUC40（秒），
// 样品测试页与基本信息页“防火时间”都填秒，显示层才按需换算成分钟。
// =============================================================================
using System.Globalization;

namespace WpfAppUI.ViewModels
{
    public sealed class ConditionsViewModel : NotifyVm
    {
        private readonly LiveValuesViewModel _live;

        public ConditionsViewModel(LiveValuesViewModel live) => _live = live;

        /// <summary>样品段时长/分钟数变了：状态栏的倒计时文字要跟着重算。</summary>
        public event System.Action? DurationChanged;

        // 试验时长的分钟视图：只给状态栏倒计时文字用，由 SampleSeconds setter 自动同步，不落 ini。
        private int _testMinutes = 5;
        public int TestMinutes
        {
            get => _testMinutes;
            set
            {
                if (!Set(ref _testMinutes, value)) return;
                DurationChanged?.Invoke();
                // 分钟只是显示视图（状态栏倒计时），存储仍以 SampleSeconds（SCANSHUC40 秒）为准。
                if (_sampleSeconds != value * 60)
                {
                    _sampleSeconds = value * 60;
                    OnPropertyChanged(nameof(SampleSeconds));
                }
            }
        }

        // 样品段运行时长（秒）：页面直接填秒，流程按秒等待；ini 只存这一个键 SCANSHUC40。
        // TestMinutes 是同一数值的四舍五入分钟视图，两个 setter 互相保持同步（不落 ini）。
        private int _sampleSeconds = 300;
        public int SampleSeconds
        {
            get => _sampleSeconds;
            set
            {
                if (!Set(ref _sampleSeconds, value)) return;
                var minutes = Math.Max(0, (int)Math.Round(value / 60.0, MidpointRounding.AwayFromZero));
                if (_testMinutes != minutes)
                {
                    _testMinutes = minutes;                       // 直接改字段，避免走 TestMinutes setter 再算一遍
                    OnPropertyChanged(nameof(TestMinutes));
                }
                DurationChanged?.Invoke();
            }
        }

        // 校准页的两个可配置时间：点火后先等待，再移动到校准位；到位后开始计燃烧时间。
        // 校准测试（热电偶 + 热流合并后只有一套）：
        //   预燃等待 → SCANSHUC30；热电偶燃烧 → SCANSHUC31；热流燃烧 → SCANSHUC33。
        private int _calPreBurnSeconds = 60;
        public int CalPreBurnSeconds { get => _calPreBurnSeconds; set => Set(ref _calPreBurnSeconds, value); }
        private int _calBurnSeconds = 120;
        public int CalBurnSeconds { get => _calBurnSeconds; set => Set(ref _calBurnSeconds, value); }
        private int _heatBurnSeconds = 120;
        public int HeatBurnSeconds { get => _heatBurnSeconds; set => Set(ref _heatBurnSeconds, value); }

        // 样品测试（MAIN 流程）的三段保温时长，单位“秒”（用户口径：流程时间是按秒走的）。
        //   预热（第 2 步）、温度段保温（第 5 / 17 步）、热流段保温（第 8 / 14 步，前后两段共用本值）；
        //   ini 键 SCANSHUC37/38/39（旧 34/35/36 是分钟口径，已弃用不再读）；
        //   样品段时长不在这里，走 SampleSeconds（= IniSetting.ini SCANSHUC40，单位秒）。
        private int _preheatSeconds = 300;
        public int PreheatSeconds { get => _preheatSeconds; set => Set(ref _preheatSeconds, value); }
        private int _tempHoldSeconds = 300;
        public int TempHoldSeconds { get => _tempHoldSeconds; set => Set(ref _tempHoldSeconds, value); }
        private int _heatHoldSeconds = 300;
        public int HeatHoldSeconds { get => _heatHoldSeconds; set => Set(ref _heatHoldSeconds, value); }

        // 旧 Form1D 上半区「试验边界条件」九项 → IniSetting.ini [Parameter] SCANSHUC21..29
        // 顺序与旧窗体一致（按 X 坐标）：试件位置气流速度 / 软管内径 / 振动频率 / 振幅 /
        // 加速度 / 流体压力 / 流量 / 温度 / 水流速率。三个试验页共用这一份，读写统一走
        // Services.TestConditions。
        private string _bc1 = ""; public string BC1 { get => _bc1; set => Set(ref _bc1, value); }
        private string _bc2 = ""; public string BC2 { get => _bc2; set => Set(ref _bc2, value); }
        private string _bc3 = ""; public string BC3 { get => _bc3; set => Set(ref _bc3, value); }
        private string _bc4 = ""; public string BC4 { get => _bc4; set => Set(ref _bc4, value); }
        private string _bc5 = ""; public string BC5 { get => _bc5; set => Set(ref _bc5, value); }
        private string _bc6 = ""; public string BC6 { get => _bc6; set => Set(ref _bc6, value); }
        private string _bc7 = ""; public string BC7 { get => _bc7; set => Set(ref _bc7, value); }
        private string _bc8 = ""; public string BC8 { get => _bc8; set => Set(ref _bc8, value); }
        private string _bc9 = "";
        public string BC9
        {
            get => _bc9;
            set
            {
                if (!Set(ref _bc9, value)) return;
                // 表格「水流量 L/min」列和中段显示都用 WaterRate，必须跟着手填框走。
                _live.WaterRate = double.TryParse((_bc9 ?? "").Trim(), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var d) ? d : 0;
            }
        }

        // ---------------- trend page configuration ----------------
        private double _pressureMin = 0;
        public double PressureMin { get => _pressureMin; set => Set(ref _pressureMin, value); }

        private double _pressureMax = 1.0;
        public double PressureMax { get => _pressureMax; set => Set(ref _pressureMax, value); }

        private double _tempMin = 0;
        public double TempMin { get => _tempMin; set => Set(ref _tempMin, value); }

        private double _tempMax = 120;
        public double TempMax { get => _tempMax; set => Set(ref _tempMax, value); }

        private double _flowMin = 0;
        public double FlowMin { get => _flowMin; set => Set(ref _flowMin, value); }

        private double _flowMax = 200;
        public double FlowMax { get => _flowMax; set => Set(ref _flowMax, value); }

        private int _timeWindowSec = 120;
        public int TimeWindowSec { get => _timeWindowSec; set => Set(ref _timeWindowSec, value); }

        // True while the engine is running its simulation backend (no hardware).
        // Stays true until the DLL reports otherwise, so the chart never flips to
        // "live" just because a snapshot arrived.
        private bool _simulate = true;
        public bool Simulate { get => _simulate; set => Set(ref _simulate, value); }
    }
}
