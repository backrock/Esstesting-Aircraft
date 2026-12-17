// =============================================================================
// 热电偶校准页（PageThermoCal）的后台事务 —— CAL 流程全在这里跑
//
// 这个页面就两个文件：PageThermoCal.xaml.cs（只摆控件、刷显示）＋ 本文件（后台事务）。
// 取帧、累加、1 秒一行、温度段满 120 秒算一次热电偶均值、段末补行、关火判段、推进流程，全在这一个 while 里。
//
// 顺序全部写在这一个 while 里：
// 预燃 → 温度校准定位 → 等温度到位 → 热电偶燃烧段 →【操作员选择】→
//   ├ 继续热流校准：热流校准定位 → 等热流到位 → 热流燃烧段 → 停止 / 回原点
//   └ 回原点：直接跳到“停止 / 回原点”
//
// “回原点”这条岔路是 while 里的一个 if 分支（Stage = 10），不是步号减法、不是跳表。
// 步号与 FlowDefinitions 里的显示表一一对应（那边只管文字和总步数，不管顺序）。
// =============================================================================
using System.Threading;
using WpfAppUI.Interop;
using WpfAppUI.Services;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Views
{
    internal sealed class PageThermoCalWork : PageWorkBase
    {
        /// <summary>本流程总步数（含第 1 步“开始试验”，它在 Start 里已经下发）。</summary>
        internal const int StepCount = 10;

        protected override string FlowId => "CAL";
        protected override int PerStepLimit => StepCount;

        internal PageThermoCalWork(CoreApi core, CoreBridge bridge, ConditionsViewModel cond,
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
                PumpFrames();      // 取帧 → 累加 → 满 1 秒结算（仅温度段满 120 秒算一次热电偶均值）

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

                    // ---- 4 等 DM0024 十位（温度到位）----
                    case 4:
                        if (Enter(4)) ArmGate();
                        if (GateUp("ack_temp")) Stage = 5;
                        break;

                    // ---- 5 燃烧计时（热电偶，页面配置），试验段；全流程唯一算热电偶平均值的一段 ----
                    case 5:
                        if (Enter(5)) WaitSeconds(System.Math.Clamp(Cond.CalBurnSeconds, 0, 3600), "温度段", thermoAverage: true);
                        if (WaitUp()) Stage = 6;
                        break;

                    // ---- 6 等待选择：继续热流校准 / 回原点 / 停止 ----
                    case 6:
                        if (Enter(6)) StartChoice();
                        if (ChoiceUp(out var choice))
                        {
                            // 留痕由 TestFlowEngine（操作员那一下）负责，这里只决定往哪走。
                            if (choice == CalChoice.Stop)
                            {
                                // 停止：流程就此收口，不发 001F、不回原点、设备留在原地。
                                lock (State.Mu) State.SilentStop = true;
                                UiLog("选择：停止（流程结束，不下发指令，设备保持当前状态）");
                                throw new System.OperationCanceledException();
                            }
                            Stage = choice == CalChoice.Origin ? 10 : 7;
                        }
                        break;

                    // ---- 7 热流校准定位 0097 ----
                    case 7:
                        if (Enter(7)) Submit("MODE_HEAT_CAL");
                        Stage = 8;
                        break;

                    // ---- 8 等 DM0024 百位（热流到位）----
                    case 8:
                        if (Enter(8)) ArmGate();
                        if (GateUp("ack_heat")) Stage = 9;
                        break;

                    // ---- 9 燃烧计时（热流，页面配置），试验段；只记数据，热电偶平均值不算 ----
                    case 9:
                        if (Enter(9)) WaitSeconds(System.Math.Clamp(Cond.HeatBurnSeconds, 0, 3600), "热流段", thermoAverage: false);
                        if (WaitUp()) Stage = 10;
                        break;

                    // ---- 10 停止 / 回原点 001F ----
                    case 10:
                        if (Enter(10)) Submit("STOP_TEST");
                        Stage = 0;
                        break;
                }
            }
        }
    }
}
