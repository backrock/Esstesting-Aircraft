// =============================================================================
// 试验流程引擎（全部在 WPF 侧编排，C++ 只负责"执行一条动作/一次读"）
//
// 三条流程：
//   MAIN（18 步）：开始试验 -> 预热 -> 温度校准 0096 -> Gate -> 温度段 300s ->
//                  热流校准 0097 -> Gate -> 热流段 300s -> 样品测试 0098 -> Gate ->
//                  样品段（按试验时长） -> 回热流 0097 -> Gate -> 热流段 300s ->
//                  回温度 0096 -> Gate -> 温度段 300s -> 停止回原点 001F
//   CAL（10 步）：开始 -> 预燃等待 -> 温度校准 0096 -> Gate -> 燃烧计时（热电偶） ->
//                  等操作员选「继续热流校准 / 回原点」 -> 热流校准 0097 -> Gate ->
//                  燃烧计时（热流） -> 停止回原点 001F（不再给选择）
//
// 到位口径（必须与旧工程一致）：DM0024 按 4 位十进制看，
//   十位 = 温度（0096）到位、百位 = 热流（0097）到位、千位 = 样品（0098）到位，个位不用。
//
// Gate 步（等设备到位）有两种放行方式：
//   自动：读 DM0024 对应位 = 1；
//   人工：操作员点"标记已到位"（ConfirmArrival），状态栏改成"已人工确认到位"，
//        不会因为回读灯没亮而一直报红——这是现场明确要求的。
// =============================================================================
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using WpfAppUI.Interop;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Services
{
    /// <summary>流程相位：Idle 未开始 / Running 执行中 / Stopping 停止中 / Done 正常完成 / Stopped 手动停止 / FatalStop 异常中止。</summary>
    public enum TestFlowPhase
    {
        Idle,
        Running,
        Stopping,
        Done,
        Stopped,
        FatalStop
    }

    /// <summary>
    /// 一步的定义：Name 是流程面板上显示的文字；
    /// Action 是要下发的动作名（null 表示纯等待）；
    /// WaitMs / WaitTestMinutes / WaitCalPreBurn / WaitCalBurn 是四种等待方式（互斥）；
    /// Gate 非空表示这一步要等设备到位（值就是 DM0024 的取位口径）。
    /// </summary>
    public sealed class TestFlowStep
    {
        public string Name { get; init; } = "";
        public string? Action { get; init; }
        public int WaitMs { get; init; }
        public bool WaitTestMinutes { get; init; }
        public bool WaitCalPreBurn { get; init; }
        /// <summary>热电偶校准的燃烧计时（秒数取页面 CalBurnSeconds）。</summary>
        public bool WaitCalBurn { get; init; }
        /// <summary>热流校准的燃烧计时（秒数取页面 HeatBurnSeconds）。</summary>
        public bool WaitCalBurnHeat { get; init; }
        /// <summary>热电偶段跑完，停下来等操作员选择：继续热流校准 / 回原点。</summary>
        public bool WaitChoice { get; init; }
        /// <summary>样品测试（MAIN）三段保温：preheat / temp / heat，秒数取页面上填的秒数。</summary>
        public string? WaitVmSeconds { get; init; }
        public string? Gate { get; init; }
    }

    public sealed class TestFlowDefinition
    {
        public string Id { get; init; } = "";
        public string Title { get; init; } = "";
        public IReadOnlyList<TestFlowStep> Steps { get; init; } = Array.Empty<TestFlowStep>();
    }

    public sealed class TestFlowSnapshot
    {
        public string FlowId { get; init; } = "";
        public string Title { get; init; } = "";
        public TestFlowPhase Phase { get; init; }
        public int Step { get; init; }
        public int StepCount { get; init; }
        public string StepName { get; init; } = "";
        public string Reason { get; init; } = "";
        public bool ManualGate { get; init; }
        public long ElapsedMs { get; init; }
        // 当前等待步：计划等待总毫秒 + 本步已经过去的毫秒，界面按差值显示剩余倒计时。
        public long StepWaitMs { get; init; }
        public long StepElapsedMs { get; init; }
        public IReadOnlyList<string> StepNames { get; init; } = Array.Empty<string>();
    }

    /// <summary>
    /// 试验流程只在 WPF 里编排：按步骤调 CoreApi.Action 下发动作、
    /// 用 CoreApi.Snapshot 读 DM0024 回读灯，C++ 只当“执行一条请求”的原语。
    /// 旧工程 DM0024 口径：千位=样品、百位=热流、十位=温度，个位不用。
    /// </summary>
    public sealed class TestFlowEngine
    {
        public static readonly TestFlowEngine Instance = new();

        private readonly object _mu = new();
        private readonly Dictionary<string, TestFlowDefinition> _defs;
        private TestFlowDefinition? _def;
        private MainViewModel? _vm;
        private CancellationTokenSource? _cts;
        private Task? _task;
        private TestFlowPhase _phase = TestFlowPhase.Idle;
        private int _step;
        private string _reason = "";
        private long _startedTick;
        private bool _gateActive;
        private bool _manualArrival;
        private long _stepStartTick;   // 当前等待步开始时刻
        private long _stepWaitMs;      // 当前等待步计划总时长（0 = 无固定等待）
        private long _endElapsedMs;    // 流程结束后的定格用时（运行中为 0）
        private bool _choiceActive;    // 正处于“等待选择”步
        private bool _choiceOrigin;    // 该步选了“回原点”，跳过热流段、直接落到最后一步
        private TaskCompletionSource<bool>? _choiceTcs;

        /// <summary>
        /// 流程走到“等待选择”步时触发（后台线程），页面订阅后弹窗问
        /// 「继续热流校准 / 回原点」；点继续调 ChooseContinueHeat()，点回原点调 ChooseOrigin()。
        /// </summary>
        public event Action? ChoiceRequested;

        private TestFlowEngine()
        {
            _defs = new Dictionary<string, TestFlowDefinition>(StringComparer.OrdinalIgnoreCase)
            {
                ["MAIN"] = new TestFlowDefinition
                {
                    Id = "MAIN",
                    Title = "样品测试（旧 Form1D）",
                    Steps = new[]
                    {
                        Step("开始试验", action: "START_TEST"),
                        WaitVm("预热（页面设定）", "preheat"),
                        Step("温度校准 0096", action: "MODE_TEMP_CAL"),
                        Gate("等 DM0024 十位（温度到位）", "ack_temp"),
                        WaitVm("温度段（页面设定）", "temp"),
                        Step("热流校准 0097", action: "MODE_HEAT_CAL"),
                        Gate("等 DM0024 百位（热流到位）", "ack_heat"),
                        WaitVm("热流段（页面设定）", "heat"),
                        Step("样品测试 0098", action: "MODE_SAMPLE_TEST"),
                        Gate("等 DM0024 千位（样品到位）", "ack_sample"),
                        WaitVm("样品段（按试验时长）", "sample"),
                        Step("回热流校准 0097", action: "MODE_HEAT_CAL"),
                        Gate("等 DM0024 百位（热流到位）", "ack_heat"),
                        WaitVm("热流段（页面设定）", "heat"),
                        Step("回温度校准 0096", action: "MODE_TEMP_CAL"),
                        Gate("等 DM0024 十位（温度到位）", "ack_temp"),
                        WaitVm("温度段（页面设定）", "temp"),
                        Step("停止 / 回原点 001F", action: "STOP_TEST")
                    }
                },
                ["CAL"] = new TestFlowDefinition
                {
                    Id = "CAL",
                    Title = "热电偶校准 + 热流校准（合并子流程）",
                    Steps = new[]
                    {
                        Step("开始试验", action: "START_TEST"),
                        WaitCalPreBurn("预燃等待（页面配置）"),
                        Step("温度校准定位 0096", action: "MODE_TEMP_CAL"),
                        Gate("等 DM0024 十位（温度到位）", "ack_temp"),
                        WaitCalBurn("燃烧计时（热电偶，页面配置）"),
                        Choose("等待选择：继续热流校准 / 回原点"),
                        Step("热流校准定位 0097", action: "MODE_HEAT_CAL"),
                        Gate("等 DM0024 百位（热流到位）", "ack_heat"),
                        WaitCalBurn("燃烧计时（热流，页面配置）", heat: true),
                        Step("停止 / 回原点 001F", action: "STOP_TEST")
                    }
                }
            };
        }

        public bool IsBusy
        {
            get
            {
                lock (_mu) return _phase == TestFlowPhase.Running || _phase == TestFlowPhase.Stopping;
            }
        }

        private static TestFlowStep Step(string name, string? action = null)
            => new() { Name = name, Action = action };

        private static TestFlowStep Wait(string name, int ms)
            => new() { Name = name, WaitMs = ms };

        /// <summary>秒数由页面输入框给出：preheat / temp / heat 三个保温段，sample 是样品段运行时长。</summary>
        private static TestFlowStep WaitVm(string name, string which)
            => new() { Name = name, WaitVmSeconds = which };

        private static int VmSeconds(MainViewModel vm, string which) => which switch
        {
            "preheat" => Math.Clamp(vm.PreheatSeconds, 0, 36000),
            "temp" => Math.Clamp(vm.TempHoldSeconds, 0, 36000),
            "heat" => Math.Clamp(vm.HeatHoldSeconds, 0, 36000),
            "sample" => Math.Clamp(vm.SampleSeconds, 0, 36000),
            _ => 0
        };

        private static TestFlowStep WaitCalPreBurn(string name)            => new() { Name = name, WaitCalPreBurn = true };

        private static TestFlowStep WaitCalBurn(string name, bool heat = false)
            => new() { Name = name, WaitCalBurn = !heat, WaitCalBurnHeat = heat };

        private static TestFlowStep Choose(string name)
            => new() { Name = name, WaitChoice = true };

        private static TestFlowStep Minutes(string name)
            => new() { Name = name, WaitTestMinutes = true };

        private static TestFlowStep Gate(string name, string channel)
            => new() { Name = name, Gate = channel };

        public TestFlowDefinition? Find(string flowId)
            => _defs.TryGetValue(flowId ?? "", out var def) ? def : null;

        /// <summary>开始一条流程：先同步开试验会话，再把后续步骤交给后台任务。</summary>
        public bool Start(string flowId, MainViewModel vm, out string detail)
        {
            detail = "";
            TestFlowDefinition? def = Find(flowId);
            if (def is null)
            {
                detail = "流程未配置：" + flowId;
                return false;
            }

            lock (_mu)
            {
                if (_phase == TestFlowPhase.Running || _phase == TestFlowPhase.Stopping)
                {
                    // 这句会直接弹到界面上，必须中英文都有；步骤名不翻译（只报序号），
                    // 免得英文模式下冒出半句中文。
                    var running = _def?.Title ?? _def?.Id ?? "另一条流程";
                    var total = _def?.Steps.Count ?? 0;
                    detail = Localization.Lang.Pick(
                        $"「{Localization.Lang.Translate(running)}」还没跑完（第 {_step}/{total} 步），" +
                        $"不能同时启动「{Localization.Lang.Translate(def.Title)}」。请等它跑完或先停止，再来启动这一条。",
                        $"\"{Localization.Lang.Translate(running)}\" is still running (step {_step}/{total}); " +
                        $"you cannot start \"{Localization.Lang.Translate(def.Title)}\" at the same time. " +
                        "Wait for it to finish or stop it first.");
                    return false;
                }
                if (_task is { IsCompleted: false })
                {
                    detail = Localization.Lang.Pick(
                        "上一条流程还在收尾（导出 Excel / 报告），稍等几秒再启动。",
                        "The previous flow is still wrapping up (exporting Excel / report). Wait a few seconds and try again.");
                    return false;
                }
            }

            // 会话名由 WPF 给出，C++ 只把它记进会话状态（不建文件、不落 CSV）。
            if (!CoreApi.Action("START_TEST", new { flow = def.Id }, out detail))
            {
                detail = string.IsNullOrWhiteSpace(detail) ? "开始试验失败" : detail;
                return false;
            }

            var cts = new CancellationTokenSource();
            lock (_mu)
            {
                _def = def;
                _vm = vm;
                _cts = cts;
                _phase = TestFlowPhase.Running;
                _step = 2;                 // 第 1 步“开会话”已在上面的动作里完成
                _reason = "";
                _startedTick = Environment.TickCount64;
                _endElapsedMs = 0;
                _gateActive = false;
                _manualArrival = false;
                _choiceOrigin = false;
            }

            _task = Task.Run(() => RunAsync(def, vm, cts.Token));
            return true;
        }

        /// <summary>停止当前流程；返回 true 表示流程正在跑、已交给后台收尾。</summary>
        public bool RequestStop()
        {
            lock (_mu)
            {
                if (_phase != TestFlowPhase.Running) return false;
                _cts?.Cancel();
                return true;
            }
        }

        /// <summary>DM0024 一直为 0 时，人工放行当前等待步骤。</summary>
        public bool ConfirmArrival()
        {
            MainViewModel? vm;
            string stepName;
            lock (_mu)
            {
                if (_phase != TestFlowPhase.Running || !_gateActive) return false;
                _manualArrival = true;
                _gateActive = false;       // 立刻隐藏按钮，等后台循环醒来继续
                vm = _vm;
                stepName = StepNameAt(_def, _step);
            }
            UiLog(vm, "人工确认到位，继续下一步：" + stepName);
            // 回读位不会因为人工放行而变亮，状态栏同步改成“已人工确认到位”，不再报未到位。
            vm?.MarkModeAckManual();
            return true;
        }

        /// <summary>“等待选择”步：操作员选「继续热流校准」。返回 false 表示当前不在该步，点了没用。</summary>
        public bool ChooseContinueHeat()
        {
            TaskCompletionSource<bool>? tcs;
            lock (_mu)
            {
                if (_phase != TestFlowPhase.Running || !_choiceActive) return false;
                _choiceActive = false;         // 立刻藏掉弹窗触发点，避免连点两次
                tcs = _choiceTcs;
            }
            UiLog(_vm, "选择：继续热流校准");
            tcs?.TrySetResult(true);
            return true;
        }

        /// <summary>“等待选择”步：操作员选「回原点」，跳过热流段，直接执行最后一步“停止 / 回原点 001F”。</summary>
        public bool ChooseOrigin()
        {
            TaskCompletionSource<bool>? tcs;
            lock (_mu)
            {
                if (_phase != TestFlowPhase.Running || !_choiceActive) return false;
                _choiceActive = false;         // 立刻藏掉弹窗触发点，避免连点两次
                _choiceOrigin = true;
                tcs = _choiceTcs;
            }
            UiLog(_vm, "选择：回原点（跳过热流段，直接执行停止 / 回原点）");
            tcs?.TrySetResult(true);
            return true;
        }

        private async Task<bool> WaitChoiceAsync(CancellationToken token)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_mu)
            {
                _choiceTcs = tcs;
                _choiceActive = true;
                _choiceOrigin = false;
            }
            var reg = token.Register(() => tcs.TrySetCanceled(token));
            try
            {
                try { ChoiceRequested?.Invoke(); }
                catch { /* 弹窗失败不影响流程本身 */ }
                return await tcs.Task;
            }
            finally
            {
                reg.Dispose();
                lock (_mu)
                {
                    _choiceActive = false;
                    _choiceTcs = null;
                }
            }
        }

        /// <param name="vm">未开始时用页面上的当前值把“（页面设定）”换成真实分钟数。</param>
        public TestFlowSnapshot GetState(string flowId, MainViewModel? vm = null)
        {
            lock (_mu)
            {
                var def = Find(flowId);
                var active = _def is not null && string.Equals(_def.Id, flowId, StringComparison.OrdinalIgnoreCase);
                var phase = active ? _phase : TestFlowPhase.Idle;
                var step = active ? _step : 0;
                var shownBy = _vm ?? vm;
                return new TestFlowSnapshot
                {
                    FlowId = flowId ?? "",
                    Title = def?.Title ?? "",
                    Phase = phase,
                    Step = step,
                    StepCount = def?.Steps.Count ?? 0,
                    StepName = active ? HintedName(StepNameAt(def, step), shownBy, flowId) : "",
                    Reason = active ? _reason : "",
                    ManualGate = active && _phase == TestFlowPhase.Running && _gateActive,
                    ElapsedMs = active && _startedTick > 0
                        ? (_phase == TestFlowPhase.Running || _phase == TestFlowPhase.Stopping
                            ? Environment.TickCount64 - _startedTick
                            : (_endElapsedMs > 0 ? _endElapsedMs : Environment.TickCount64 - _startedTick))
                        : 0,
                    StepWaitMs = active ? _stepWaitMs : 0,
                    StepElapsedMs = active && _stepStartTick > 0 ? Environment.TickCount64 - _stepStartTick : 0,
                    StepNames = def?.Steps.Select(s => HintedName(s.Name, shownBy, flowId)).ToArray() ?? Array.Empty<string>()
                };
            }
        }

        private async Task RunAsync(TestFlowDefinition def, MainViewModel vm, CancellationToken token)
        {
            try
            {
                for (var i = 1; i < def.Steps.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var step = def.Steps[i];
                    lock (_mu)
                    {
                        _step = i + 1;
                        _gateActive = false;
                        _manualArrival = false;
                        _stepStartTick = Environment.TickCount64;
                        _stepWaitMs = 0;
                    }
                    UiLog(vm, $"流程 {def.Id} 第 {i + 1}/{def.Steps.Count} 步：{step.Name}");

                    if (step.WaitTestMinutes)
                    {
                        var minutes = vm.TestMinutes > 0 ? vm.TestMinutes : 5;
                        BeginWait(TimeSpan.FromMinutes(minutes).Ticks / TimeSpan.TicksPerMillisecond);
                        await Task.Delay(TimeSpan.FromMinutes(minutes), token);
                    }
                    else if (step.WaitCalPreBurn)
                    {
                        // 合并流程只有一个预燃等待，整条流程共用页面上的 CalPreBurnSeconds。
                        var seconds = Math.Max(0, vm.CalPreBurnSeconds);
                        BeginWait(seconds * 1000L);
                        await Task.Delay(TimeSpan.FromSeconds(seconds), token);
                    }
                    else if (step.WaitCalBurn)
                    {
                        var seconds = Math.Max(0, vm.CalBurnSeconds);
                        BeginWait(seconds * 1000L);
                        await Task.Delay(TimeSpan.FromSeconds(seconds), token);
                    }
                    else if (step.WaitCalBurnHeat)
                    {
                        var seconds = Math.Max(0, vm.HeatBurnSeconds);
                        BeginWait(seconds * 1000L);
                        await Task.Delay(TimeSpan.FromSeconds(seconds), token);
                    }
                    else if (step.WaitChoice)
                    {
                        // 热电偶段烧完，停下来等人选：继续热流校准 / 回原点。
                        // 选继续就往下跑热流段；选回原点就把 i 挪到最后一步之前，
                        // 循环 i++ 后正好落到“停止 / 回原点 001F”，按正常流程走完。
                        var go = await WaitChoiceAsync(token);
                        if (!go) throw new OperationCanceledException(token);
                        bool origin;
                        lock (_mu) { origin = _choiceOrigin; _choiceOrigin = false; }
                        if (origin) i = def.Steps.Count - 2;
                    }
                    else if (!string.IsNullOrEmpty(step.WaitVmSeconds))
                    {
                        var seconds = VmSeconds(vm, step.WaitVmSeconds!);
                        BeginWait(seconds * 1000L);
                        if (seconds > 0) await Task.Delay(TimeSpan.FromSeconds(seconds), token);
                    }
                    else if (step.WaitMs > 0)
                    {
                        BeginWait(step.WaitMs);
                        await Task.Delay(step.WaitMs, token);
                    }

                    if (!string.IsNullOrWhiteSpace(step.Action))
                    {
                        var act = step.Action!;
                        var result = await CoreApi.RunAsync(() =>
                        {
                            var ok = CoreApi.Action(act, null, out var why);
                            return (Ok: ok, Why: why);
                        });
                        if (!result.Ok)
                            throw new InvalidOperationException($"动作 {act} 失败：{result.Why}");
                    }

                    if (!string.IsNullOrWhiteSpace(step.Gate))
                    {
                        await WaitGateAsync(step, token);
                    }
                }

                lock (_mu)
                {
                    _phase = TestFlowPhase.Done;
                    _gateActive = false;
                    _step = def.Steps.Count;
                    _reason = "";
                }
                UiLog(vm, $"流程完成：{def.Title}");
            }
            catch (OperationCanceledException)
            {
                lock (_mu)
                {
                    _phase = TestFlowPhase.Stopping;
                    _gateActive = false;
                }
                UiLog(vm, $"流程已停止：{def.Title}");
                await StopDeviceAsync();
                lock (_mu) { _phase = TestFlowPhase.Stopped; }
            }
            catch (Exception ex)
            {
                lock (_mu) { _phase = TestFlowPhase.FatalStop; _gateActive = false; _reason = ex.Message; }
                UiLog(vm, $"流程异常停止：{ex.Message}");
                await StopDeviceAsync();
            }
            finally
            {
                lock (_mu)
                {
                    _gateActive = false;
                    // 流程结束（完成 / 停止 / 异常）后把总用时定格，别再往上跳。
                    if (_startedTick > 0 && _endElapsedMs <= 0 &&
                        _phase != TestFlowPhase.Running && _phase != TestFlowPhase.Stopping)
                        _endElapsedMs = Environment.TickCount64 - _startedTick;
                }
                // 流程收口后不再盯模式字：否则 STOP_TEST 把 DM0024 打回 0，
                // 状态栏会一直挂着“已下发 · 回读未到位 xx s”。
                ClearWatch(vm);
                TriggerReport(vm);
            }
        }

        /// <summary>秒数在面板上按“几分几秒”显示，整分钟就不带“0 秒”；页面输入和 ini 都还是纯秒。</summary>
        private static string HoldText(int seconds)
        {
            if (seconds < 60) return $"{seconds} 秒";
            return seconds % 60 == 0 ? $"{seconds / 60} 分" : $"{seconds / 60} 分 {seconds % 60} 秒";
        }

        /// <summary>把“（页面配置）/（按试验时长）”这类占位换成页面里真实填的值；两页各用自己那套。</summary>
        private static string HintedName(string raw, MainViewModel? vm, string flowId)
        {
            if (vm is null || string.IsNullOrEmpty(raw)) return raw;
            var pre = Math.Max(0, vm.CalPreBurnSeconds);
            return raw switch
            {
                "预燃等待（页面配置）" => $"预燃等待 {pre} 秒",
                "燃烧计时（热电偶，页面配置）" => $"热电偶燃烧计时 {Math.Max(0, vm.CalBurnSeconds)} 秒",
                "燃烧计时（热流，页面配置）" => $"热流燃烧计时 {Math.Max(0, vm.HeatBurnSeconds)} 秒",
                "样品段（按试验时长）" => $"样品段 {HoldText(Math.Clamp(vm.SampleSeconds, 0, 36000))}",
                "预热（页面设定）" => $"预热 {HoldText(Math.Clamp(vm.PreheatSeconds, 0, 36000))}",
                "温度段（页面设定）" => $"温度段保温 {HoldText(Math.Clamp(vm.TempHoldSeconds, 0, 36000))}",
                "热流段（页面设定）" => $"热流段保温 {HoldText(Math.Clamp(vm.HeatHoldSeconds, 0, 36000))}",
                _ => raw
            };
        }

        /// <summary>进入等待前记下计划时长与起点，界面据此显示剩余倒计时。</summary>
        private void BeginWait(long ms)
        {
            lock (_mu)
            {
                _stepWaitMs = ms;
                _stepStartTick = Environment.TickCount64;
            }
        }

        private async Task WaitGateAsync(TestFlowStep step, CancellationToken token)
        {
            lock (_mu)
            {
                _gateActive = true;
                _manualArrival = false;
            }
            try
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    lock (_mu) if (_manualArrival) return;

                    var snapshot = CoreBridge.LatestSnapshot;
                    if (GateIsOn(snapshot, step.Gate!)) return;
                    await Task.Delay(250, token);
                }
            }
            finally
            {
                lock (_mu) { _gateActive = false; _manualArrival = false; }
            }
        }

        private static bool GateIsOn(JsonElement? snapshot, string channel)
        {
            if (snapshot is null || snapshot.Value.ValueKind != JsonValueKind.Object) return false;
            if (!snapshot.Value.TryGetProperty(channel, out var v)) return false;
            return v.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.Number => v.GetDouble() != 0,
                _ => false
            };
        }

        private static async Task StopDeviceAsync()
        {
            try
            {
                await CoreApi.RunAsync(() =>
                {
                    CoreApi.Action("STOP_TEST", null, out _);
                    return true;
                });
            }
            catch
            {
                // 停止已经失败，流程状态仍要收口，交给界面提示人工确认设备。
            }
        }

        private static void TriggerReport(MainViewModel vm)
        {
            var app = Application.Current;
            if (app is null)
            {
                if (vm.ReportArmed) ReportAutoSaver.OnRunStopped(vm, "流程结束");
                return;
            }
            app.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (vm.ReportArmed) ReportAutoSaver.OnRunStopped(vm, "流程结束");
            }));
        }

        private static void UiLog(MainViewModel? vm, string text)
        {
            if (vm is null) return;
            var app = Application.Current;
            if (app is null || app.Dispatcher.CheckAccess())
            {
                vm.AppendLog(text);
                return;
            }
            app.Dispatcher.BeginInvoke(new Action(() => vm.AppendLog(text)));
        }

        private static void ClearWatch(MainViewModel? vm)
        {
            if (vm is null) return;
            var app = Application.Current;
            if (app is null || app.Dispatcher.CheckAccess())
            {
                vm.ClearModeWatch();
                return;
            }
            app.Dispatcher.BeginInvoke(new Action(() => vm.ClearModeWatch()));
        }

        private static string StepNameAt(TestFlowDefinition? def, int step)
        {
            if (def is null || step < 1 || step > def.Steps.Count) return "—";
            return def.Steps[step - 1].Name;
        }
    }
}
