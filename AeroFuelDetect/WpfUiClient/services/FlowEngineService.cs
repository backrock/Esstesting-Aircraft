// =============================================================================
// 试验流程的唯一入口（2026-12-14 v5：FlowRunner 已经并进来，不再单独一个门面）
//
// 结构：
//   页面 —— PageSampleRun / PageTempCal / PageHeatCal 的 xaml.cs（UI，只摆控件、刷显示）
//           PageTempCal.xaml.cs（TEMP 流程）＋ PageHeatCal.xaml.cs（HEAT 流程）
//   公共 —— PageWorkService（三条流程共用的一条后台事务：按 flowId 选循环体，取帧/累加/下发/等到位/倒计时/收口共用）
//           FlowStateService（相位/步号/计时/Gate/选择的可变状态，一把锁）
//           FlowDefinitionsModel（步名的显示表 + 总步数，供进度条与日志用）
//
// 本类只做三件事：开始/停止一条流程、把操作员的动作转成握手信号、对外暴露状态快照。
// 真正按顺序干活的是 PageWorkService 里 BodyMain / BodyCalibration 的 while，与本类无关。
//
// 到位口径（必须与旧工程一致）：DM0018 按 4 位十进制看，
//   十位 = 温度（0096）到位、百位 = 热流（0097）到位、千位 = 样品（0098）到位，个位不用。
// =============================================================================
using System;
using System.Threading;
using System.Threading.Tasks;
using WpfAppUI.Model;
using WpfAppUI.Pages;

namespace WpfAppUI.Services
{
    public sealed class FlowEngineService
    {
        private readonly FlowStateService _state = new();
        private readonly CoreApi _core;
        private readonly ConditionsModel _cond;
        private readonly FlowRowsModel _flows;
        private readonly StatusBarModel _status;
        private readonly ModeWatchModel _watch;

        private readonly PageWorkService _mainWorker;
        private readonly PageWorkService _tempWorker;
        private readonly PageWorkService _heatWorker;

        public FlowEngineService(CoreApi core, BridgeService bridge, ConditionsModel cond,
                              FlowRowsModel flows, StatusBarModel status, ModeWatchModel watch)
        {
            _core = core;
            _cond = cond;
            _flows = flows;
            _status = status;
            _watch = watch;

            _mainWorker = new PageWorkService("MAIN", core, bridge, cond, flows, status, watch, _state);
            _tempWorker = new PageWorkService("TEMP", core, bridge, cond, flows, status, watch, _state);
            _heatWorker = new PageWorkService("HEAT", core, bridge, cond, flows, status, watch, _state);
        }

        public bool IsBusy => _state.IsBusy;

        /// <summary>
        /// 当前正在跑（含收尾）的流程号：MAIN / TEMP / HEAT；空闲返回 null。
        /// 工作台靠它分辨“现在跑的是校准还是样品试验”，从而决定卡片怎么画、按钮跳哪一页。
        /// </summary>
        public string? RunningFlowId
        {
            get
            {
                lock (_state.Mu)
                {
                    return _state.IsBusy ? _state.Def?.Id : null;
                }
            }
        }

        /// <summary>
        /// 当前（或刚结束的）流程的输出目标：数据行进哪张表、报告用哪个模板。
        /// 由 Start 按这条流程自己登记，运行期只读，不再由“当前打开哪一页”决定。
        /// 一路跑到 Done/Stopped 都不清空，停止那一刻导出报告仍拿得到正确目标。
        /// </summary>
        public FlowTableModel? CurrentTable => _state.TableOrNull;

        /// <summary>
        /// 流程启动成功（flowId）。只做广播，不参与流程：试验实例（RunService）据此把该次实例转「进行中」，
        /// 校准两条流程不建实例，订阅方自己按 flowId 过滤。
        /// </summary>
        public event Action<string>? FlowStarted;

        /// <summary>
        /// 流程结束（完成 / 停止 / 回原点 / 异常都算）后广播一次 flowId，参数与 FlowStarted 相同。
        /// 工作台据此把卡片从“进行中”切回草稿 / 待机；不额外造“定格完成”状态。
        /// </summary>
        public event Action<string>? FlowFinished;

        public TestFlowDefinition? Find(string flowId) => FlowDefinitionsModel.Find(flowId);

        public TestFlowSnapshot GetState(string flowId) => _state.Snapshot(flowId, _cond);

        /// <summary>开始一条流程：先同步开试验会话，再把后续步骤交给那一条后台事务。</summary>
        public bool Start(string flowId, out string detail)
        {
            detail = "";
            TestFlowDefinition? def = FlowDefinitionsModel.Find(flowId);
            if (def is null)
            {
                detail = "流程未配置：" + flowId;
                return false;
            }

            // 护栏：显示表的步数必须与那条 while 的实际步数一致，否则进度条分母会错。
            var worker = WorkerFor(def.Id);
            if (worker is null)
            {
                detail = "流程未配置后台事务：" + def.Id;
                return false;
            }
            var loopSteps = worker.StepCountOf;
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

            _state.BeginRun(def, _flows.TableFor(def.Id));
            _state.Cts = cts;
            var runTask = Task.Run(() => worker!.Run(def, cts.Token));
            _state.Task = runTask;
            FlowStarted?.Invoke(def.Id);
            // 结束广播：不改 _state.Task 的语义（Start 的“上一条还在收尾”判断仍看那一个），
            // 只在它跑完后补一发事件，让工作台立刻回落，不必等状态栏 tick。
            runTask.ContinueWith(_ => RaiseFlowFinished(def.Id), TaskScheduler.Default);
            return true;
        }

        /// <summary>把“流程结束”事件挪到 UI 线程再广播：订阅方都在改绑定值。
        /// 注意与 RunService.NotifyFlowFinished（结束试验实例）不是一件事，别混。</summary>
        private void RaiseFlowFinished(string flowId)
        {
            var app = System.Windows.Application.Current;
            if (app is null || app.Dispatcher.CheckAccess())
            {
                FlowFinished?.Invoke(flowId);
                return;
            }
            app.Dispatcher.BeginInvoke(new Action(() => FlowFinished?.Invoke(flowId)));
        }

        /// <summary>按流程号取那一条后台事务（同样只有这一处映射）。</summary>
        private PageWorkService? WorkerFor(string flowId) => flowId?.ToUpperInvariant() switch
        {
            "TEMP" => _tempWorker,
            "HEAT" => _heatWorker,
            "MAIN" => _mainWorker,
            _ => null
        };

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
                stepName = FlowDefinitionsModel.StepNameAt(_state.Def, _state.Step);
            }
            UiLog("人工确认到位，继续下一步：" + stepName);
            _watch.MarkModeAckManual();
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
