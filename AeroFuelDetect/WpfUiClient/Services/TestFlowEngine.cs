// =============================================================================
// 试验流程引擎（全部在 WPF 侧编排，C++ 只负责"执行一条动作/一次读"）
//
// 三条流程：
//   MAIN（18 步）：开始试验 -> 预热 -> 温度校准 0096 -> Gate -> 温度段 300s ->
//                  热流校准 0097 -> Gate -> 热流段 300s -> 样品测试 0098 -> Gate ->
//                  样品段（按试验时长） -> 回热流 0097 -> Gate -> 热流段 300s ->
//                  回温度 0096 -> Gate -> 温度段 300s -> 停止回原点 001F
//   TEMP_CAL / HEATFLUX_CAL（各 6 步）：开始 -> 预燃 -> 定位 -> Gate -> 燃烧计时 -> 停止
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
        public bool WaitCalBurn { get; init; }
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
                        Wait("预热 300 s", 300000),
                        Step("温度校准 0096", action: "MODE_TEMP_CAL"),
                        Gate("等 DM0024 十位（温度到位）", "ack_temp"),
                        Wait("温度段 300 s", 300000),
                        Step("热流校准 0097", action: "MODE_HEAT_CAL"),
                        Gate("等 DM0024 百位（热流到位）", "ack_heat"),
                        Wait("热流段 300 s", 300000),
                        Step("样品测试 0098", action: "MODE_SAMPLE_TEST"),
                        Gate("等 DM0024 千位（样品到位）", "ack_sample"),
                        Minutes("样品段（按试验时长）"),
                        Step("回热流校准 0097", action: "MODE_HEAT_CAL"),
                        Gate("等 DM0024 百位（热流到位）", "ack_heat"),
                        Wait("热流段 300 s", 300000),
                        Step("回温度校准 0096", action: "MODE_TEMP_CAL"),
                        Gate("等 DM0024 十位（温度到位）", "ack_temp"),
                        Wait("温度段 300 s", 300000),
                        Step("停止 / 回原点 001F", action: "STOP_TEST")
                    }
                },
                ["TEMP_CAL"] = new TestFlowDefinition
                {
                    Id = "TEMP_CAL",
                    Title = "热电偶校准（新增子流程）",
                    Steps = new[]
                    {
                        Step("开始试验", action: "START_TEST"),
                        WaitCalPreBurn("预燃等待（页面配置）"),
                        Step("温度校准定位 0096", action: "MODE_TEMP_CAL"),
                        Gate("等 DM0024 十位（温度到位）", "ack_temp"),
                        WaitCalBurn("燃烧计时（页面配置）"),
                        Step("停止 / 回原点 001F", action: "STOP_TEST")
                    }
                },
                ["HEATFLUX_CAL"] = new TestFlowDefinition
                {
                    Id = "HEATFLUX_CAL",
                    Title = "热流校准（新增子流程）",
                    Steps = new[]
                    {
                        Step("开始试验", action: "START_TEST"),
                        WaitCalPreBurn("预燃等待（页面配置）"),
                        Step("热流校准定位 0097", action: "MODE_HEAT_CAL"),
                        Gate("等 DM0024 百位（热流到位）", "ack_heat"),
                        WaitCalBurn("燃烧计时（页面配置）"),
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

        private static TestFlowStep WaitCalPreBurn(string name)
            => new() { Name = name, WaitCalPreBurn = true };

        private static TestFlowStep WaitCalBurn(string name)
            => new() { Name = name, WaitCalBurn = true };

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
                    detail = "已有流程在运行：" + (_def?.Id ?? "");
                    return false;
                }
                if (_task is { IsCompleted: false })
                {
                    detail = "上一条流程还没收尾";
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

        public TestFlowSnapshot GetState(string flowId)
        {
            lock (_mu)
            {
                var def = Find(flowId);
                var active = _def is not null && string.Equals(_def.Id, flowId, StringComparison.OrdinalIgnoreCase);
                var phase = active ? _phase : TestFlowPhase.Idle;
                var step = active ? _step : 0;
                return new TestFlowSnapshot
                {
                    FlowId = flowId ?? "",
                    Title = def?.Title ?? "",
                    Phase = phase,
                    Step = step,
                    StepCount = def?.Steps.Count ?? 0,
                    StepName = active ? HintedName(StepNameAt(def, step), _vm, flowId) : "",
                    Reason = active ? _reason : "",
                    ManualGate = active && _phase == TestFlowPhase.Running && _gateActive,
                    ElapsedMs = active && _startedTick > 0
                        ? (_phase == TestFlowPhase.Running || _phase == TestFlowPhase.Stopping
                            ? Environment.TickCount64 - _startedTick
                            : (_endElapsedMs > 0 ? _endElapsedMs : Environment.TickCount64 - _startedTick))
                        : 0,
                    StepWaitMs = active ? _stepWaitMs : 0,
                    StepElapsedMs = active && _stepStartTick > 0 ? Environment.TickCount64 - _stepStartTick : 0,
                    StepNames = def?.Steps.Select(s => HintedName(s.Name, _vm, flowId)).ToArray() ?? Array.Empty<string>()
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
                        var isHeat = string.Equals(def.Id, "HEATFLUX_CAL", StringComparison.OrdinalIgnoreCase);
                        var seconds = Math.Max(0, isHeat ? vm.HeatPreBurnSeconds : vm.CalPreBurnSeconds);
                        BeginWait(seconds * 1000L);
                        await Task.Delay(TimeSpan.FromSeconds(seconds), token);
                    }
                    else if (step.WaitCalBurn)
                    {
                        var isHeat = string.Equals(def.Id, "HEATFLUX_CAL", StringComparison.OrdinalIgnoreCase);
                        var seconds = Math.Max(0, isHeat ? vm.HeatBurnSeconds : vm.CalBurnSeconds);
                        BeginWait(seconds * 1000L);
                        await Task.Delay(TimeSpan.FromSeconds(seconds), token);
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

        /// <summary>把“（页面配置）/（按试验时长）”这类占位换成页面里真实填的值；两页各用自己那套。</summary>
        private static string HintedName(string raw, MainViewModel? vm, string flowId)
        {
            if (vm is null || string.IsNullOrEmpty(raw)) return raw;
            var isHeat = string.Equals(flowId, "HEATFLUX_CAL", StringComparison.OrdinalIgnoreCase);
            var pre = Math.Max(0, isHeat ? vm.HeatPreBurnSeconds : vm.CalPreBurnSeconds);
            var burn = Math.Max(0, isHeat ? vm.HeatBurnSeconds : vm.CalBurnSeconds);
            return raw switch
            {
                "预燃等待（页面配置）" => $"预燃等待 {pre} 秒",
                "燃烧计时（页面配置）" => $"燃烧计时 {burn} 秒",
                "样品段（按试验时长）" => $"样品段 {Math.Max(1, vm.TestMinutes)} 分钟",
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
