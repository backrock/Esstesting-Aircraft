// =============================================================================
// 流程可变状态（原 TestFlowEngine.cs 的一部分，2026-12-14 拆出）
//
// 只装“会变的东西”：相位、步号、计时起点、Gate 人工放行、等待选择的握手。
// 一把锁 `Mu` 管全部字段；执行循环（FlowRunner）和门面（TestFlowEngine）都锁它。
// 不碰 CoreApi、不碰任何 VM，所以状态机可以脱离设备单独验证。
// =============================================================================
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Services
{
    /// <summary>“等待选择”步的操作员选择（热电偶段烧完后的三选一）。</summary>
    public enum CalChoice
    {
        ContinueHeat,   // 继续热流校准
        Origin,         // 回原点：跳过热流段，直接走最后一步“停止 / 回原点 001F”
        Stop,           // 停止：流程就此结束，不下发任何 PLC 指令
    }

    internal sealed class FlowState
    {
        internal readonly object Mu = new();

        internal TestFlowDefinition? Def;
        internal FlowTable? Table;
        internal TestFlowPhase Phase = TestFlowPhase.Idle;
        internal int Step;
        internal string Reason = "";
        internal long StartedTick;
        internal long StepStartTick;      // 当前等待步开始时刻
        internal long StepWaitMs;         // 当前等待步计划总时长（0 = 无固定等待）
        internal long EndElapsedMs;       // 流程结束后的定格用时（运行中为 0）
        internal bool GateActive;
        internal bool ManualArrival;
        internal Task? Task;
        internal CancellationTokenSource? Cts;
        /// <summary>本次停止是“只终止流程、不发任何 PLC 指令”（旧工程停止按钮的语义）。</summary>
        internal bool SilentStop;
        internal bool ChoiceActive;       // 正处于“等待选择”步
        internal bool ChoiceOrigin;       // 该步选了“回原点”，跳过热流段、直接落到最后一步
        internal bool ChoiceStop;         // 该步选了“停止”：流程就此结束，不下发任何 PLC 指令
        internal TaskCompletionSource<bool>? ChoiceTcs;
        /// <summary>当前步的段名：由流程循环在启动保温/燃烧段时写、进下一步时清（试验段才非 null）。</summary>
        internal string? ActiveSegment;

        /// <summary>从开始试验到现在过了多少毫秒（流程线程按秒结算时用）。</summary>
        internal long ElapsedMsNow
        {
            get { lock (Mu) return StartedTick > 0 ? Environment.TickCount64 - StartedTick : 0; }
        }

        internal bool IsBusy
        {
            get
            {
                lock (Mu) return Phase == TestFlowPhase.Running || Phase == TestFlowPhase.Stopping;
            }
        }

        internal FlowTable? TableOrNull
        {
            get
            {
                lock (Mu) return Table;
            }
        }

        /// <summary>启动时把状态整体复位到第 2 步（第 1 步“开会话”已在 Start 里做完）。</summary>
        internal void BeginRun(TestFlowDefinition def, FlowTable table)
        {
            lock (Mu)
            {
                Def = def;
                Table = table;
                Phase = TestFlowPhase.Running;
                Step = 2;
                Reason = "";
                StartedTick = Environment.TickCount64;
                EndElapsedMs = 0;
                StepStartTick = 0;
                StepWaitMs = 0;
                GateActive = false;
                ManualArrival = false;
                ChoiceOrigin = false;
                ChoiceStop = false;
                ChoiceActive = false;
                ChoiceTcs = null;
                ActiveSegment = null;
                SilentStop = false;
            }
        }

        /// <summary>进入某一步：清掉上一步的 Gate/等待计时。</summary>
        internal void EnterStep(int step)
        {
            lock (Mu)
            {
                Step = step;
                GateActive = false;
                ManualArrival = false;
                StepStartTick = Environment.TickCount64;
                StepWaitMs = 0;
            }
        }

        /// <summary>进入等待前记下计划时长与起点，界面据此显示剩余倒计时。</summary>
        internal void BeginWait(long ms)
        {
            lock (Mu)
            {
                StepWaitMs = ms;
                StepStartTick = Environment.TickCount64;
            }
        }

        internal void SetPhase(TestFlowPhase phase, string? reason = null)
        {
            lock (Mu)
            {
                Phase = phase;
                if (reason is not null) Reason = reason;
                if (phase != TestFlowPhase.Running && phase != TestFlowPhase.Stopping) GateActive = false;
            }
        }

        /// <summary>流程结束（完成 / 停止 / 异常）后把总用时定格，别再往上跳。</summary>
        internal void FreezeElapsed()
        {
            lock (Mu)
            {
                GateActive = false;
                if (StartedTick > 0 && EndElapsedMs <= 0 &&
                    Phase != TestFlowPhase.Running && Phase != TestFlowPhase.Stopping)
                    EndElapsedMs = Environment.TickCount64 - StartedTick;
            }
        }

        /// <summary>当前快照。段名由流程循环写在 ActiveSegment 上，不看步号、不看步骤文字。</summary>
        internal TestFlowSnapshot Snapshot(string flowId, ConditionsViewModel cond)
        {
            lock (Mu)
            {
                var def = FlowDefinitions.Find(flowId);
                var active = Def is not null && string.Equals(Def.Id, flowId, StringComparison.OrdinalIgnoreCase);
                var phase = active ? Phase : TestFlowPhase.Idle;
                var step = active ? Step : 0;
                var count = def?.Steps.Count ?? 0;
                var inRange = active && step >= 1 && step <= count;

                return new TestFlowSnapshot
                {
                    FlowId = flowId ?? "",
                    Title = def?.Title ?? "",
                    Phase = phase,
                    Step = step,
                    StepCount = count,
                    StepName = active ? FlowDefinitions.HintedName(FlowDefinitions.StepNameAt(def, step), cond) : "",
                    Reason = active ? Reason : "",
                    ManualGate = active && Phase == TestFlowPhase.Running && GateActive,
                    ElapsedMs = active && StartedTick > 0
                        ? (Phase == TestFlowPhase.Running || Phase == TestFlowPhase.Stopping
                            ? Environment.TickCount64 - StartedTick
                            : (EndElapsedMs > 0 ? EndElapsedMs : Environment.TickCount64 - StartedTick))
                        : 0,
                    StepWaitMs = active ? StepWaitMs : 0,
                    StepElapsedMs = active && StepStartTick > 0 ? Environment.TickCount64 - StepStartTick : 0,
                    StepNames = def?.Steps.Select(s => FlowDefinitions.HintedName(s.Name, cond)).ToArray()
                                ?? Array.Empty<string>(),
                    Segment = inRange ? ActiveSegment : null
                };
            }
        }
    }
}
