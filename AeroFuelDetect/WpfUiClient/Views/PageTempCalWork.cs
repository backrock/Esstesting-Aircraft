// =============================================================================
// 热电偶校准页（PageTempCal）的后台事务 —— TEMP 流程全在这里跑
//
// 一条独立流程，只有热电偶一段：预燃 → 0096 定位 → 等十位到位 → 热电偶燃烧计时 → 结束。
// 段末（倒计时完 / 手停）结算一次 T1~T7 平均值并出检测报告（只填热电偶段均值）。
// 2026-12-18 从原来的合并 CAL 流程拆出；合并流程与“继续热流 / 回原点 / 停止”等待选择一并删除。
// =============================================================================
using System.Threading;
using WpfAppUI.Interop;
using WpfAppUI.Services;
using WpfAppUI.ViewModels;

using WpfAppUI.Model;
namespace WpfAppUI.Views
{
    internal sealed class PageTempCalWork : PageWorkBase
    {
        /// <summary>本流程总步数（含第 1 步“开始试验”，它在 Start 里已经下发）。</summary>
        internal const int StepCount = 6;

        protected override string FlowId => "TEMP";
        protected override int PerStepLimit => StepCount;

        internal PageTempCalWork(CoreApi core, CoreBridge bridge, ConditionsViewModel cond,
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
                PumpFrames();      // 取帧 → 累加 → 满 1 秒结算；本段（热电偶）段末结算一次平均值

                switch (Stage)
                {
                    // ---- 2 预燃等待（页面配置）----
                    case 2:
                        if (Enter(2)) WaitSeconds(System.Math.Clamp(Cond.CalPreBurnSeconds, 0, 3600));
                        if (WaitUp()) Stage = 3;
                        break;

                    // ---- 3 温度校准定位 0096 ----
                    case 3:
                        if (Enter(3)) Submit("MODE_TEMP_CAL");
                        Stage = 4;
                        break;

                    // ---- 4 等 DM0018 十位（温度到位）----
                    case 4:
                        if (Enter(4)) ArmGate();
                        if (GateUp("ack_temp")) Stage = 5;
                        break;

                    // ---- 5 燃烧计时（热电偶，页面配置），本流程唯一算热电偶平均值的一段 ----
                    case 5:
                        if (Enter(5)) WaitSeconds(System.Math.Clamp(Cond.CalBurnSeconds, 0, 3600), "温度段", thermoAverage: true, report: true);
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
