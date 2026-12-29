// =============================================================================
// 热流校准页（PageHeatCal）的后台事务 —— HEAT 流程全在这里跑
//
// 一条独立流程，只有热流一段：预燃 → 0097 定位 → 等百位到位 → 热流燃烧计时 → 结束。
// 本流程不算热电偶平均值（表格、数据表、报告里都没有热电偶），只记水温 / 水流量 /
// 热流速率 / 热通量 / 流体压力·温度·流量，段末出“热流校准报告”（进口/出口水温两条曲线）。
// 2026-12-18 从原来的合并 CAL 流程拆出。
// =============================================================================
using System.Threading;
using WpfAppUI.Interop;
using WpfAppUI.Services;
using WpfAppUI.ViewModels;

using WpfAppUI.Model;
namespace WpfAppUI.Views
{
    internal sealed class PageHeatCalWork : PageWorkBase
    {
        /// <summary>本流程总步数（含第 1 步“开始试验”，它在 Start 里已经下发）。</summary>
        internal const int StepCount = 6;

        protected override string FlowId => "HEAT";
        protected override int PerStepLimit => StepCount;

        internal PageHeatCalWork(CoreApi core, CoreBridge bridge, ConditionsViewModel cond,
                                 FlowRowsViewModel flows, StatusBarViewModel status,
                                 ModeWatchViewModel watch, FlowState state)
            : base(core, bridge, cond, flows, status, watch, state)
        {
        }

        internal override void Run(TestFlowDefinition def, CancellationToken token)
            => Execute(def, token, () => Body(token));

        private void Body(CancellationToken token)
        {
            while (Stage > 0)
            {
                Tick(token);
                PumpFrames();      // 取帧 → 累加 → 满 1 秒结算；热流段不算热电偶平均值

                switch (Stage)
                {
                    // ---- 2 预燃等待（页面配置）----
                    case 2:
                        if (Enter(2)) WaitSeconds(System.Math.Clamp(Cond.CalPreBurnSeconds, 0, 3600));
                        if (WaitUp()) Stage = 3;
                        break;

                    // ---- 3 热流校准定位 0097 ----
                    case 3:
                        if (Enter(3)) Submit("MODE_HEAT_CAL");
                        Stage = 4;
                        break;

                    // ---- 4 等 DM0018 百位（热流到位）----
                    case 4:
                        if (Enter(4)) ArmGate();
                        if (GateUp("ack_heat")) Stage = 5;
                        break;

                    // ---- 5 燃烧计时（热流，页面配置），只记数据，不含热电偶 ----
                    case 5:
                        if (Enter(5)) WaitSeconds(System.Math.Clamp(Cond.HeatBurnSeconds, 0, 3600), "热流段", thermoAverage: false, report: true);
                        if (WaitUp()) Stage = 6;
                        break;

                    // ---- 6 流程结束（不回原点，回原点由人工操作）----
                    case 6:
                        if (Enter(6))
                            UiLog("流程结束：设备保持原位、不回原点；需要回原点请人工按页面“回原点 / 停止”。");
                        Stage = 0;
                        break;
                }
            }
        }
    }
}
