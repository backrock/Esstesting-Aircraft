// =============================================================================
// 试验流程的唯一入口（2026-12-14 v5：FlowRunner 已经并进来，不再单独一个门面）
//
// 结构：
//   页面 —— PageForm1D.xaml.cs（UI）＋ PageForm1DWork.cs（后台事务，MAIN 流程）
//           PageThermoCal.xaml.cs（UI）＋ PageThermoCalWork.cs（后台事务，CAL 流程）
//   公共 —— PageWorkBase（两条后台事务共用的“一拍”：取帧、累加、下发、等到位、倒计时、收口）
//           FlowState（相位/步号/计时/Gate/选择的可变状态，一把锁）
//           FlowDefinitions（步名的显示表 + 总步数，供进度条与日志用）
//
// 本类只做三件事：开始/停止一条流程、把操作员的动作转成握手信号、对外暴露状态快照。
// 真正按顺序干活的是那两个后台事务文件里的 while，与本类无关。
//
// 到位口径（必须与旧工程一致）：DM0018 按 4 位十进制看，
//   十位 = 温度（0096）到位、百位 = 热流（0097）到位、千位 = 样品（0098）到位，个位不用。
// =============================================================================
using System;
using System.Threading;
using System.Threading.Tasks;
using WpfAppUI.Interop;
using WpfAppUI.ViewModels;
using WpfAppUI.Views;

namespace WpfAppUI.Services
{
    public sealed class TestFlowEngine
    {
        private readonly FlowState _state = new();
        private readonly CoreApi _core;
        private readonly ConditionsViewModel _cond;
        private readonly FlowRowsViewModel _flows;
        private readonly StatusBarViewModel _status;
        private readonly ModeWatchViewModel _watch;

        private readonly PageForm1DWork _main;
        private readonly PageThermoCalWork _cal;

        /// <summary>
        /// 流程走到“等待选择”步时触发（后台线程），页面订阅后弹窗问
        /// 「继续热流校准 / 回原点」；点继续调 ChooseContinueHeat()，点回原点调 ChooseOrigin()。
        /// </summary>
        public event Action? ChoiceRequested;

        public TestFlowEngine(CoreApi core, CoreBridge bridge, ConditionsViewModel cond,
                              FlowRowsViewModel flows, StatusBarViewModel status, ModeWatchViewModel watch)
        {
            _core = core;
            _cond = cond;
            _flows = flows;
            _status = status;
            _watch = watch;

            _main = new PageForm1DWork(core, bridge, cond, flows, status, watch, _state);
            _cal = new PageThermoCalWork(core, bridge, cond, flows, status, watch, _state);

            // 两条后台事务各自在“等待选择”步触发，统一转给页面。
            _main.ChoiceRequested += () => ChoiceRequested?.Invoke();
            _cal.ChoiceRequested += () => ChoiceRequested?.Invoke();
        }

        public bool IsBusy => _state.IsBusy;

        /// <summary>
        /// 当前（或刚结束的）流程的输出目标：数据行进哪张表、报告用哪个模板。
        /// 由 Start 按这条流程自己登记，运行期只读，不再由“当前打开哪一页”决定。
        /// 一路跑到 Done/Stopped 都不清空，停止那一刻导出报告仍拿得到正确目标。
        /// </summary>
        public FlowTable? CurrentTable => _state.TableOrNull;

        public TestFlowDefinition? Find(string flowId) => FlowDefinitions.Find(flowId);

        public TestFlowSnapshot GetState(string flowId) => _state.Snapshot(flowId, _cond);

        /// <summary>开始一条流程：先同步开试验会话，再把后续步骤交给那一条后台事务。</summary>
        public bool Start(string flowId, out string detail)
        {
            detail = "";
            TestFlowDefinition? def = FlowDefinitions.Find(flowId);
            if (def is null)
            {
                detail = "流程未配置：" + flowId;
                return false;
            }

            // 护栏：显示表的步数必须与那条 while 的实际步数一致，否则进度条分母会错。
            var loopSteps = string.Equals(def.Id, "CAL", StringComparison.OrdinalIgnoreCase)
                ? PageThermoCalWork.StepCount
                : PageForm1DWork.StepCount;
            if (def.Steps.Count != loopSteps)
            {
                detail = Localization.Lang.Pick(
                    $"流程表与循环步数不一致：{def.Id} 表 {def.Steps.Count} 步、循环 {loopSteps} 步。",
                    $"Flow table / loop step count mismatch: {def.Id} table {def.Steps.Count} vs loop {loopSteps}.");
                return false;
            }

            lock (_state.Mu)
            {
                if (_state.Phase == TestFlowPhase.Running || _state.Phase == TestFlowPhase.Stopping)
                {
                    // 这句会直接弹到界面上，必须中英文都有；步骤名不翻译（只报序号），
                    // 免得英文模式下冒出半句中文。
                    var running = _state.Def?.Title ?? _state.Def?.Id ?? "另一条流程";
                    var total = _state.Def?.Steps.Count ?? 0;
                    detail = Localization.Lang.Pick(
                        $"「{Localization.Lang.Translate(running)}」还没跑完（第 {_state.Step}/{total} 步），" +
                        $"不能同时启动「{Localization.Lang.Translate(def.Title)}」。请等它跑完或先停止，再来启动这一条。",
                        $"\"{Localization.Lang.Translate(running)}\" is still running (step {_state.Step}/{total}); " +
                        $"you cannot start \"{Localization.Lang.Translate(def.Title)}\" at the same time. " +
                        "Wait for it to finish or stop it first.");
                    return false;
                }
                if (_state.Task is { IsCompleted: false })
                {
                    detail = Localization.Lang.Pick(
                        "上一条流程还在收尾（导出 Excel / 报告），稍等几秒再启动。",
                        "The previous flow is still wrapping up (exporting Excel / report). Wait a few seconds and try again.");
                    return false;
                }
            }

            // 会话名由 WPF 给出，C++ 只把它记进会话状态（不建文件、不落 CSV）。
            if (!_core.Action("START_TEST", new { flow = def.Id }, out detail))
            {
                detail = string.IsNullOrWhiteSpace(detail) ? "开始试验失败" : detail;
                return false;
            }

            var cts = new CancellationTokenSource();
            var worker = string.Equals(def.Id, "CAL", StringComparison.OrdinalIgnoreCase)
                ? (PageWorkBase)_cal
                : _main;

            _state.BeginRun(def, _flows.TableFor(def.Id));
            _state.Cts = cts;
            _state.Task = Task.Run(() => worker.Run(def, cts.Token));
            return true;
        }

        /// <summary>停止当前流程；返回 true 表示流程正在跑、已交给后台收尾。</summary>
        /// <param name="sendStopCommand">true = 收尾时发 STOP_TEST（回原点按钮用）；
        /// false = 只终止 WPF 流程，一个字节都不发（旧工程停止按钮的语义）。</param>
        public bool RequestStop(bool sendStopCommand = true)
        {
            lock (_state.Mu)
            {
                if (_state.Phase != TestFlowPhase.Running) return false;
                _state.SilentStop = !sendStopCommand;
                _state.Cts?.Cancel();
                return true;
            }
        }

        /// <summary>DM0018 一直为 0 时，人工放行当前等待步骤。</summary>
        public bool ConfirmArrival()
        {
            string stepName;
            lock (_state.Mu)
            {
                if (_state.Phase != TestFlowPhase.Running || !_state.GateActive) return false;
                _state.ManualArrival = true;
                _state.GateActive = false;       // 立刻隐藏按钮，等后台循环醒来继续
                stepName = FlowDefinitions.StepNameAt(_state.Def, _state.Step);
            }
            UiLog("人工确认到位，继续下一步：" + stepName);
            _watch.MarkModeAckManual();
            return true;
        }

        /// <summary>“等待选择”步：操作员选「继续热流校准」。返回 false 表示当前不在该步，点了没用。</summary>
        public bool ChooseContinueHeat()
        {
            TaskCompletionSource<bool>? tcs;
            lock (_state.Mu)
            {
                if (_state.Phase != TestFlowPhase.Running || !_state.ChoiceActive) return false;
                _state.ChoiceActive = false;         // 立刻藏掉弹窗触发点，避免连点两次
                tcs = _state.ChoiceTcs;
            }
            UiLog("选择：继续热流校准");
            tcs?.TrySetResult(true);
            return true;
        }

        /// <summary>“等待选择”步：操作员选「回原点」，跳过热流段，直接执行最后一步“停止 / 回原点 001F”。</summary>
        public bool ChooseOrigin()
        {
            TaskCompletionSource<bool>? tcs;
            lock (_state.Mu)
            {
                if (_state.Phase != TestFlowPhase.Running || !_state.ChoiceActive) return false;
                _state.ChoiceActive = false;         // 立刻藏掉弹窗触发点，避免连点两次
                _state.ChoiceOrigin = true;
                tcs = _state.ChoiceTcs;
            }
            UiLog("选择：回原点（跳过热流段，直接执行停止 / 回原点）");
            tcs?.TrySetResult(true);
            return true;
        }

        /// <summary>“等待选择”步：操作员选「停止」——流程就此收口，不发 001F、不回原点、设备留在原地。</summary>
        public bool ChooseStopAtChoice()
        {
            TaskCompletionSource<bool>? tcs;
            lock (_state.Mu)
            {
                if (_state.Phase != TestFlowPhase.Running || !_state.ChoiceActive) return false;
                _state.ChoiceActive = false;         // 立刻藏掉弹窗触发点，避免连点两次
                _state.ChoiceStop = true;
                tcs = _state.ChoiceTcs;
            }
            UiLog("选择：停止（流程结束，不下发指令）");
            tcs?.TrySetResult(true);
            return true;
        }

        internal void UiLog(string text)
        {
            var app = System.Windows.Application.Current;
            if (app is null || app.Dispatcher.CheckAccess())
            {
                _status.AppendLog(text);
                return;
            }
            app.Dispatcher.BeginInvoke(new Action(() => _status.AppendLog(text)));
        }
    }
}
