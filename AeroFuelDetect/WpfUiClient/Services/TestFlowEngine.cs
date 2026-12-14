// =============================================================================
// 试验流程门面（2026-12-14 按审计 #17 拆成三块，这里是唯一对外入口）
//
//   FlowDefinitions —— 步骤结构与 MAIN/CAL 两条流程表（纯数据）
//   FlowState       —— 相位/步号/计时/Gate/选择握手的可变状态（一把锁）
//   FlowRunner      —— 等待、下发、等到位、停止、收口
//
// 对外 API 与拆分前完全一致：页面、报告、状态栏都不需要改。
// 全部在 WPF 侧编排，C++ 只负责"执行一条动作/一次读"。
// 到位口径（必须与旧工程一致）：DM0024 按 4 位十进制看，
//   十位 = 温度（0096）到位、百位 = 热流（0097）到位、千位 = 样品（0098）到位，个位不用。
// =============================================================================
using System;
using System.Threading;
using WpfAppUI.Interop;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Services
{
    public sealed class TestFlowEngine
    {
        private readonly FlowState _state = new();
        private readonly FlowRunner _runner;
        private readonly CoreApi _core;
        private readonly FlowRowsViewModel _flows;

        /// <summary>
        /// 流程走到“等待选择”步时触发（后台线程），页面订阅后弹窗问
        /// 「继续热流校准 / 回原点」；点继续调 ChooseContinueHeat()，点回原点调 ChooseOrigin()。
        /// </summary>
        public event Action? ChoiceRequested
        {
            add => _runner.ChoiceRequested += value;
            remove => _runner.ChoiceRequested -= value;
        }

        public TestFlowEngine(CoreApi core, CoreBridge bridge, ConditionsViewModel cond,
                              FlowRowsViewModel flows, StatusBarViewModel status, ModeWatchViewModel watch)
        {
            _core = core;
            _flows = flows;
            _runner = new FlowRunner(core, bridge, cond, flows, status, watch, _state);
        }

        public bool IsBusy => _state.IsBusy;

        /// <summary>
        /// 当前（或刚结束的）流程的输出目标：数据行进哪张表、报告用哪个模板。
        /// 由 Start 按这条流程自己登记，运行期只读，不再由“当前打开哪一页”决定。
        /// 一路跑到 Done/Stopped 都不清空，停止那一刻导出报告仍拿得到正确目标。
        /// </summary>
        public FlowTable? CurrentTable => _state.TableOrNull;

        public TestFlowDefinition? Find(string flowId) => FlowDefinitions.Find(flowId);

        public TestFlowSnapshot GetState(string flowId) => _state.Snapshot(flowId, _runner.Cond);

        /// <summary>开始一条流程：先同步开试验会话，再把后续步骤交给后台任务。</summary>
        public bool Start(string flowId, out string detail)
        {
            detail = "";
            TestFlowDefinition? def = FlowDefinitions.Find(flowId);
            if (def is null)
            {
                detail = "流程未配置：" + flowId;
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
            if (!_runner.StartSession(def.Id, out detail))
            {
                detail = string.IsNullOrWhiteSpace(detail) ? "开始试验失败" : detail;
                return false;
            }

            var cts = new CancellationTokenSource();
            _state.BeginRun(def, _flows.TableFor(def.Id));
            _state.Cts = cts;
            _state.Task = _runner.PostRun(def, cts.Token);
            return true;
        }

        /// <summary>停止当前流程；返回 true 表示流程正在跑、已交给后台收尾。</summary>
        public bool RequestStop()
        {
            lock (_state.Mu)
            {
                if (_state.Phase != TestFlowPhase.Running) return false;
                _state.Cts?.Cancel();
                return true;
            }
        }

        /// <summary>DM0024 一直为 0 时，人工放行当前等待步骤。</summary>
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
            _runner.MarkManualArrival(stepName);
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
            _runner.LogContinueHeat();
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
            _runner.LogChooseOrigin();
            tcs?.TrySetResult(true);
            return true;
        }
    }
}
