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
    public enum TestFlowPhase
    {
        Idle,
        Running,
        Stopping,
        Done,
        Stopped,
        FatalStop
    }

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
                    StepName = active ? StepNameAt(def, step) : "",
                    Reason = active ? _reason : "",
                    ManualGate = active && _phase == TestFlowPhase.Running && _gateActive,
                    ElapsedMs = active && _startedTick > 0 ? Environment.TickCount64 - _startedTick : 0,
                    StepNames = def?.Steps.Select(s => s.Name).ToArray() ?? Array.Empty<string>()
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
                    }
                    UiLog(vm, $"流程 {def.Id} 第 {i + 1}/{def.Steps.Count} 步：{step.Name}");

                    if (step.WaitTestMinutes)
                    {
                        var minutes = vm.TestMinutes > 0 ? vm.TestMinutes : 5;
                        await Task.Delay(TimeSpan.FromMinutes(minutes), token);
                    }
                    else if (step.WaitCalPreBurn)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, vm.CalPreBurnSeconds)), token);
                    }
                    else if (step.WaitCalBurn)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, vm.CalBurnSeconds)), token);
                    }
                    else if (step.WaitMs > 0)
                    {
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
                lock (_mu) { _gateActive = false; }
                // 流程收口后不再盯模式字：否则 STOP_TEST 把 DM0024 打回 0，
                // 状态栏会一直挂着“已下发 · 回读未到位 xx s”。
                ClearWatch(vm);
                TriggerReport(vm);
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
