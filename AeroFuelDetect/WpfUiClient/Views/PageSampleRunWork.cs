// =============================================================================
// 样品测试页（PageSampleRun）的后台事务 —— MAIN 流程全在这里跑
//
// 这个页面就两个文件：PageSampleRun.xaml.cs（只摆控件、刷显示）＋ 本文件（后台事务）。
// 凡是不要 UI 的活都在这里：取帧 → 累加 → 满 1 秒出一行 → 温度段满 120 秒算一次热电偶均值 →
// 段末补行、关火判段、推进流程（下发动作、等到位、走倒计时）全部在这一个 while 里。
// 界面只有 300 ms 一次 DrainToUi：把这里的结算结果插成行、刷到顶部。
//
// 顺序全部写在这一个 while 里，从头到尾能一眼看完：
// 预热 → 温度校准 → 温度段 → 热流校准 → 热流段 → 样品测试 → 样品段 →
// 回热流 → 热流段 → 回温度 → 温度段 → 停止 / 回原点。
//
// 每一拍只做“这一步该做的那一点点”：
//   PumpFrames()  —— 从帧环整批取帧，段内就累加（每秒一行；只有第 5 步温度段算一次热电偶均值）
//   Enter(n)      —— 第一次进这一步时才执行（写步号、清上一步状态、打日志）
//   Submit(x)     —— 只有动作步用，同步等 15 秒
//   WaitSeconds() —— 只有保温/燃烧步用，起倒计时后每拍看 WaitUp()
//   GateUp()      —— 只有到位步用，每拍看 DM0018 那一位（或人工确认）
// 一拍结束时 Tick(token) 睡 20 ms，停止按钮 20 ms 内就能打断。
//
// 步号与 FlowDefinitions 里的显示表一一对应（那边只管文字和总步数，不管顺序）。
// =============================================================================
using System.Threading;
using WpfAppUI.Interop;
using WpfAppUI.Services;
using WpfAppUI.ViewModels;

using WpfAppUI.Model;
namespace WpfAppUI.Views
{
    internal sealed class PageSampleRunWork : PageWorkBase
    {
        /// <summary>本品流程总步数（含第 1 步“开始试验”，它在 Start 里已经下发）。</summary>
        internal const int StepCount = 18;

        protected override string FlowId => "MAIN";
        protected override int PerStepLimit => StepCount;

        internal PageSampleRunWork(CoreApi core, CoreBridge bridge, ConditionsViewModel cond,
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
                    // ---- 2 预热（页面设定）----
                    case 2:
                        if (Enter(2)) WaitSeconds(SecondsOf("preheat"));
                        if (WaitUp()) Stage = 3;
                        break;

                    // ---- 3 温度校准 0096 ----
                    case 3:
                        if (Enter(3)) Submit("MODE_TEMP_CAL");
                        Stage = 4;
                        break;

                    // ---- 4 等 DM0018 十位（温度到位）----
                    case 4:
                        if (Enter(4)) ArmGate();
                        if (GateUp("ack_temp")) Stage = 5;
                        break;

                    // ---- 5 温度段（页面设定），试验段；全流程唯一算热电偶平均值的一段 ----
                    case 5:
                        if (Enter(5)) WaitSeconds(SecondsOf("temp"), "温度段", thermoAverage: true, report: false);
                        if (WaitUp()) Stage = 6;
                        break;

                    // ---- 6 热流校准 0097 ----
                    case 6:
                        if (Enter(6)) Submit("MODE_HEAT_CAL");
                        Stage = 7;
                        break;

                    // ---- 7 等 DM0018 百位（热流到位）----
                    case 7:
                        if (Enter(7)) ArmGate();
                        if (GateUp("ack_heat")) Stage = 8;
                        break;

                    // ---- 8 热流段（页面设定），试验段；只记数据，热电偶平均值不算 ----
                    case 8:
                        if (Enter(8)) WaitSeconds(SecondsOf("heat"), "热流段", thermoAverage: false, report: false);
                        if (WaitUp()) Stage = 9;
                        break;

                    // ---- 9 样品测试 0098 ----
                    case 9:
                        if (Enter(9)) Submit("MODE_SAMPLE_TEST");
                        Stage = 10;
                        break;

                    // ---- 10 等 DM0018 千位（样品到位）----
                    case 10:
                        if (Enter(10)) ArmGate();
                        if (GateUp("ack_sample")) Stage = 11;
                        break;

                    // ---- 11 样品段（按试验时长），试验段；只记数据，热电偶平均值不算 ----
                    case 11:
                        if (Enter(11)) WaitSeconds(SecondsOf("sample"), "样品段", thermoAverage: false, report: true);
                        if (WaitUp()) Stage = 12;
                        break;

                    // ---- 12 回热流校准 0097 ----
                    case 12:
                        if (Enter(12)) Submit("MODE_HEAT_CAL");
                        Stage = 13;
                        break;

                    // ---- 13 等 DM0018 百位（热流到位）----
                    case 13:
                        if (Enter(13)) ArmGate();
                        if (GateUp("ack_heat")) Stage = 14;
                        break;

                    // ---- 14 第二热流段（页面设定），回段：照样落盘，但不进报告表格、不算热电偶平均值 ----
                    case 14:
                        if (Enter(14)) WaitSeconds(SecondsOf("heat"), "热流段", thermoAverage: false, report: false);
                        if (WaitUp()) Stage = 15;
                        break;

                    // ---- 15 回温度校准 0096 ----
                    case 15:
                        if (Enter(15)) Submit("MODE_TEMP_CAL");
                        Stage = 16;
                        break;

                    // ---- 16 等 DM0018 十位（温度到位）----
                    case 16:
                        if (Enter(16)) ArmGate();
                        if (GateUp("ack_temp")) Stage = 17;
                        break;

                    // ---- 17 第二温度段（页面设定），回段：照样落盘，但不进报告表格、不算热电偶平均值 ----
                    case 17:
                        if (Enter(17)) WaitSeconds(SecondsOf("temp"), "温度段", thermoAverage: false, report: false);
                        if (WaitUp()) Stage = 18;
                        break;

                    // ---- 18 流程结束（2026-12-18：不再默认回原点，回原点由人工操作）----
                    case 18:
                        if (Enter(18))
                            UiLog("流程结束：设备保持原位、不回原点；需要回原点请人工按页面“回原点 / 停止”。");
                        Stage = 0;
                        break;
                }
            }
        }
    }
}

