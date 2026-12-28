// =============================================================================
// LiveValuesViewModel：界面上“实时值”这一块（页面只读，写的人只有 CoreBridge）
//   T1..T9 / WaterIn / WaterOut / WaterRate / HeatRate / HeatFlux /
//   Pressure / FluidTemp / Flow，以及全部 *Display 占位逻辑（无值显示 "--"）。
// 三条曲线页顶部的网口 I/O 数值（TrendP/T/F）及其文字也在这里，
// 因为它们的 *Display 与流程页共用同一套“没有值就 --”的口径。
//
// 显示规则（与旧工程一致，改之前先看注释）：
//   T1..T7 / WaterRate / HeatRate / HeatFlux → PlcOk 为假时 "--"
//   WaterIn / WaterOut → 不跟 PlcOk 联动，非 0 就显示（定位换段时串口忙会瞬断）
//   Pressure/FluidTemp/Flow → 只认网口模块那一份，NaN 就 "--"，绝不回退串口
//   PlcOk / CaptureActive 变化会连带重算上面这些显示。
// =============================================================================
using System.Globalization;

namespace WpfAppUI.ViewModels
{
    public sealed class LiveValuesViewModel : NotifyVm
    {
        private double _t1;
        public double T1 { get => _t1; set { if (Set(ref _t1, value)) OnPropertyChanged(nameof(T1Display)); } }

        private double _t2;
        public double T2 { get => _t2; set { if (Set(ref _t2, value)) OnPropertyChanged(nameof(T2Display)); } }

        private double _t3; public double T3 { get => _t3; set { if (Set(ref _t3, value)) OnPropertyChanged(nameof(T3Display)); } }
        private double _t4; public double T4 { get => _t4; set { if (Set(ref _t4, value)) OnPropertyChanged(nameof(T4Display)); } }
        private double _t5; public double T5 { get => _t5; set { if (Set(ref _t5, value)) OnPropertyChanged(nameof(T5Display)); } }
        private double _t6; public double T6 { get => _t6; set { if (Set(ref _t6, value)) OnPropertyChanged(nameof(T6Display)); } }
        private double _t7; public double T7 { get => _t7; set { if (Set(ref _t7, value)) OnPropertyChanged(nameof(T7Display)); } }
        // T8 / T9 = PLC 的 DM0007 / DM0008（×0.1），就是进水 / 出水那两路传感器。
        // 这两个字段只给“帧环”（每秒结算的原始帧）用；界面上那两格走下面的
        // WaterIn / WaterOut —— 由每秒行写、1 Hz 刷新，与设备侧“每秒一个字”对齐。
        private double _t8;
        public double T8 { get => _t8; set => Set(ref _t8, value); }
        private double _t9;
        public double T9 { get => _t9; set => Set(ref _t9, value); }

        // 进水口 / 出水口温度：唯一来源是 CoreBridge 每秒推一次的采样行
        // （FlowRowPacket.WaterIn / WaterOut，数值就是那一秒的 T8 / T9）。
        // 不跟 PlcOk 联动：换段、定位时串口忙会瞬时断，保持上一个值比刷成 “--” 有用。
        private double _waterIn = double.NaN;
        public double WaterIn
        {
            get => _waterIn;
            set { if (Set(ref _waterIn, value)) OnPropertyChanged(nameof(WaterInDisplay)); }
        }
        private double _waterOut = double.NaN;
        public double WaterOut
        {
            get => _waterOut;
            set { if (Set(ref _waterOut, value)) OnPropertyChanged(nameof(WaterOutDisplay)); }
        }

        private double _pressure; public double Pressure { get => _pressure; set => Set(ref _pressure, value); }
        private double _flow; public double Flow { get => _flow; set => Set(ref _flow, value); }
        private double _fluidTemp; public double FluidTemp { get => _fluidTemp; set => Set(ref _fluidTemp, value); }
        public double PressureKpa => Pressure * 100.0;

        // 中段“水流速率 L/min”与表格第 11 列共用这一个值，由 BC9（SCANSHUC29）驱动：
        // 手填框是唯一来源，报告第 29 号字段也取 BC9，三处不会各说各话。
        private double _waterRate; public double WaterRate { get => _waterRate; set { if (Set(ref _waterRate, value)) OnPropertyChanged(nameof(WaterRateDisplay)); } }
        private double _heatFlux = double.NaN; public double HeatFlux { get => _heatFlux; set { if (Set(ref _heatFlux, value)) OnPropertyChanged(nameof(HeatFluxDisplay)); } }
        private double _heatRate = double.NaN; public double HeatRate { get => _heatRate; set { if (Set(ref _heatRate, value)) OnPropertyChanged(nameof(HeatRateDisplay)); } }
        private double _airVelocity; public double AirVelocity { get => _airVelocity; set => Set(ref _airVelocity, value); }

        // ---- 网口模块（以太网 I/O，192.168.1.11/.12）自己的实时值 ----
        // 曲线页顶部只显示这一路的数：模块断线、通道未接、模块报 0x8000 时是 NaN，
        // 界面显示 "--"，绝不回退到 PLC 串口的读数（两套系统互不相干）。
        private double _trendP = double.NaN;
        private double _trendT = double.NaN;
        private double _trendF = double.NaN;

        public double TrendP
        {
            get => _trendP;
            set
            {
                if (!Set(ref _trendP, value)) return;
                OnPropertyChanged(nameof(TrendPText));
                OnPropertyChanged(nameof(PressureDisplay));
            }
        }

        public double TrendT
        {
            get => _trendT;
            set
            {
                if (!Set(ref _trendT, value)) return;
                OnPropertyChanged(nameof(TrendTText));
                OnPropertyChanged(nameof(FluidTempDisplay));
            }
        }

        public double TrendF
        {
            get => _trendF;
            set
            {
                if (!Set(ref _trendF, value)) return;
                OnPropertyChanged(nameof(TrendFText));
                OnPropertyChanged(nameof(FlowDisplay));
            }
        }

        public string TrendPText => double.IsFinite(_trendP) ? _trendP.ToString("F2") + " bar" : Localization.Lang.IsEnglish ? "-- no data" : "-- 无数据";
        public string TrendTText => double.IsFinite(_trendT) ? _trendT.ToString("F1") + " ℃" : Localization.Lang.IsEnglish ? "-- no data" : "-- 无数据";
        public string TrendFText => double.IsFinite(_trendF) ? _trendF.ToString("F2") + " L/min" : Localization.Lang.IsEnglish ? "-- no data" : "-- 无数据";

        // 出口压力 / 出口流量：与上面两格同一条链路（网口模块第 2 路）。
        // 曲线上画的是第 1 路（进口），这里只补出口两个数，NaN 一律显示 "-- 无数据"。
        private double _trendPOut = double.NaN;
        private double _trendFOut = double.NaN;

        public double TrendPOut
        {
            get => _trendPOut;
            set
            {
                if (!Set(ref _trendPOut, value)) return;
                OnPropertyChanged(nameof(TrendPOutText));
            }
        }

        public double TrendFOut
        {
            get => _trendFOut;
            set
            {
                if (!Set(ref _trendFOut, value)) return;
                OnPropertyChanged(nameof(TrendFOutText));
            }
        }

        public string TrendPOutText => double.IsFinite(_trendPOut) ? _trendPOut.ToString("F2") + " bar" : Localization.Lang.IsEnglish ? "-- no data" : "-- 无数据";
        public string TrendFOutText => double.IsFinite(_trendFOut) ? _trendFOut.ToString("F2") + " L/min" : Localization.Lang.IsEnglish ? "-- no data" : "-- 无数据";

        // 出口温度：PT100 模块第 2 路（pt2）。样品段要“进口温度 / 出口温度”两条线，
        // 曲线页仍只画 pt1，这一路只给样品段用，不往曲线页加通道。
        private double _trendTOut = double.NaN;
        public double TrendTOut
        {
            get => _trendTOut;
            set
            {
                if (!Set(ref _trendTOut, value)) return;
                OnPropertyChanged(nameof(TrendTOutText));
            }
        }

        public string TrendTOutText => double.IsFinite(_trendTOut) ? _trendTOut.ToString("F1") + " ℃" : Localization.Lang.IsEnglish ? "-- no data" : "-- 无数据";

        /// <summary>
        /// 看板每秒要的一整帧：七路热电偶 + PLC 状态 + 样品段进出口压力/温度、流量。
        /// 三个试验页原来各写一行 13 个实参，现在取这一份传进去即可。
        /// </summary>
        public LiveFrame Frame => new(
            PlcOk,
            new Thermocouples(T1, T2, T3, T4, T5, T6, T7),
            TrendP, TrendPOut, TrendT, TrendTOut, TrendF);

        // Link state of the two acquisition paths. The trend page uses these to
        // decide whether a live curve is legitimate or must stay on history/sim.
        private bool _plcOk;
        public bool PlcOk
        {
            get => _plcOk;
            set
            {
                if (!Set(ref _plcOk, value)) return;
                OnPropertyChanged(nameof(T1Display));
                OnPropertyChanged(nameof(T2Display));
                OnPropertyChanged(nameof(T3Display));
                OnPropertyChanged(nameof(T4Display));
                OnPropertyChanged(nameof(T5Display));
                OnPropertyChanged(nameof(T6Display));
                OnPropertyChanged(nameof(T7Display));
                OnPropertyChanged(nameof(WaterInDisplay));
                OnPropertyChanged(nameof(WaterOutDisplay));
                OnPropertyChanged(nameof(HeatRateDisplay));
                OnPropertyChanged(nameof(WaterRateDisplay));
                OnPropertyChanged(nameof(HeatFluxDisplay));
            }
        }

        // 到位后才开始显示/记录；回原点、关火或试验停止后立即关闭，界面回到 “--”。
        private bool _captureActive;
        public bool CaptureActive
        {
            get => _captureActive;
            set
            {
                if (!Set(ref _captureActive, value)) return;
                OnPropertyChanged(nameof(T1Display));
                OnPropertyChanged(nameof(T2Display));
                OnPropertyChanged(nameof(T3Display));
                OnPropertyChanged(nameof(T4Display));
                OnPropertyChanged(nameof(T5Display));
                OnPropertyChanged(nameof(T6Display));
                OnPropertyChanged(nameof(T7Display));
                OnPropertyChanged(nameof(WaterInDisplay));
                OnPropertyChanged(nameof(WaterOutDisplay));
                OnPropertyChanged(nameof(WaterRateDisplay));
                OnPropertyChanged(nameof(HeatRateDisplay));
                OnPropertyChanged(nameof(HeatFluxDisplay));
                OnPropertyChanged(nameof(PressureDisplay));
                OnPropertyChanged(nameof(FluidTempDisplay));
                OnPropertyChanged(nameof(FlowDisplay));
            }
        }

        // 旧 Form1D 在 PLC 无应答时显示 0.0；新流程要求“到位前/停止后不显示”，统一给 “--”。
        public string T1Display => PlcOk ? T1.ToString("F1", CultureInfo.InvariantCulture) : "--";
        public string T2Display => PlcOk ? T2.ToString("F1", CultureInfo.InvariantCulture) : "--";
        public string T3Display => PlcOk ? T3.ToString("F1", CultureInfo.InvariantCulture) : "--";
        public string T4Display => PlcOk ? T4.ToString("F1", CultureInfo.InvariantCulture) : "--";
        public string T5Display => PlcOk ? T5.ToString("F1", CultureInfo.InvariantCulture) : "--";
        public string T6Display => PlcOk ? T6.ToString("F1", CultureInfo.InvariantCulture) : "--";
        public string T7Display => PlcOk ? T7.ToString("F1", CultureInfo.InvariantCulture) : "--";
        // 进/出水不再跟 PlcOk 联动：定位/换段时串口忙会导致 PlcOk 瞬时 false，
        // 一 false 就把已经出来的温度显示成 “--”，看上去就是“消失了”。
        // 有值就一直显示到下次试验开始清 0 为止。
        public string WaterInDisplay => double.IsFinite(_waterIn) && _waterIn > 0 ? _waterIn.ToString("F1", CultureInfo.InvariantCulture) : "--";
        public string WaterOutDisplay => double.IsFinite(_waterOut) && _waterOut > 0 ? _waterOut.ToString("F1", CultureInfo.InvariantCulture) : "--";
        public string WaterRateDisplay => PlcOk ? WaterRate.ToString("F1", CultureInfo.InvariantCulture) : "--";
        // 旧 LabelHOT 用 Strings.Format(...,"0.00")，所以热流速率显示两位小数。
        public string HeatRateDisplay => double.IsFinite(_heatRate) ? _heatRate.ToString("F2", CultureInfo.InvariantCulture) : "--";
        // 热通量同理：只认每秒行给的真值，还没收到行就是 “--”（不再有 PlcOk 依赖）。
        public string HeatFluxDisplay => double.IsFinite(_heatFlux) ? _heatFlux.ToString("F2", CultureInfo.InvariantCulture) : "--";
        public string PressureDisplay => double.IsFinite(_trendP) ? _trendP.ToString("F2", CultureInfo.InvariantCulture) : "--";
        // 三个试验页的流体温度/压力/流量只认曲线（网口 I/O 模块）那一份，曲线没值就显示 “--”，
        // 不再回退 PLC 串口的字（两套系统互不相干，回退会让人以为串口也能出流量温度）。
        public string FluidTempDisplay => double.IsFinite(_trendT)
            ? _trendT.ToString("F1", CultureInfo.InvariantCulture) : "--";
        public string FlowDisplay => double.IsFinite(_trendF)
            ? _trendF.ToString("F2", CultureInfo.InvariantCulture) : "--";
    }
}
