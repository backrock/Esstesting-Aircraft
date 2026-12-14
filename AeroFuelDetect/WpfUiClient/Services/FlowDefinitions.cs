// =============================================================================
// 流程定义表（原 TestFlowEngine.cs 的一部分，2026-12-14 拆出）
//
// 这里只有“数据”：步骤结构体、两条流程的步骤表、段名占位替换。
// 没有任何可变状态、没有任务、没有设备调用，可以单独单测步骤表本身。
// =============================================================================
using System;
using System.Collections.Generic;
using System.Linq;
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
    /// WaitMs / WaitTestMinutes / WaitCalPreBurn / WaitCalBurn 是几种等待方式（互斥）；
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
        /// <summary>这一步是试验段时写段名（温度段 / 热流段 / 样品段），非试验段留 null。
        /// 表里是否记数据、分隔行写什么，全看这个字段，不再按步号或步骤文字判断。</summary>
        public string? Segment { get; init; }
        /// <summary>这一步的倒计时结束＝平均值定版。</summary>
        public bool AvgGate { get; init; }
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
        /// <summary>当前步的段名（试验段才非 null）。</summary>
        public string? Segment { get; init; }
        /// <summary>当前步的倒计时归零即平均值定版。</summary>
        public bool AvgGate { get; init; }
    }

    /// <summary>
    /// 两条流程的步骤表 + 步骤构造 + 占位文字替换。
    /// 到位口径（与旧工程一致）：DM0024 按 4 位十进制看，十位=温度、百位=热流、千位=样品，个位不用。
    /// </summary>
    internal static class FlowDefinitions
    {
        private static readonly Dictionary<string, TestFlowDefinition> Map = Build();

        public static TestFlowDefinition? Find(string? flowId)
            => Map.TryGetValue(flowId ?? "", out var def) ? def : null;

        public static string StepNameAt(TestFlowDefinition? def, int step)
        {
            if (def is null || step < 1 || step > def.Steps.Count) return "—";
            return def.Steps[step - 1].Name;
        }

        /// <summary>把“（页面配置）/（按试验时长）”这类占位换成页面里真实填的值；两页各用自己那套。</summary>
        public static string HintedName(string raw, ConditionsViewModel cond)
        {
            if (string.IsNullOrEmpty(raw)) return raw;
            var pre = Math.Max(0, cond.CalPreBurnSeconds);
            return raw switch
            {
                "预燃等待（页面配置）" => $"预燃等待 {pre} 秒",
                "燃烧计时（热电偶，页面配置）" => $"热电偶燃烧计时 {Math.Max(0, cond.CalBurnSeconds)} 秒",
                "燃烧计时（热流，页面配置）" => $"热流燃烧计时 {Math.Max(0, cond.HeatBurnSeconds)} 秒",
                "样品段（按试验时长）" => $"样品段 {HoldText(Math.Clamp(cond.SampleSeconds, 0, 36000))}",
                "预热（页面设定）" => $"预热 {HoldText(Math.Clamp(cond.PreheatSeconds, 0, 36000))}",
                "温度段（页面设定）" => $"温度段保温 {HoldText(Math.Clamp(cond.TempHoldSeconds, 0, 36000))}",
                "热流段（页面设定）" => $"热流段保温 {HoldText(Math.Clamp(cond.HeatHoldSeconds, 0, 36000))}",
                _ => raw
            };
        }

        /// <summary>秒数在面板上按“几分几秒”显示，整分钟就不带“0 秒”。</summary>
        private static string HoldText(int seconds)
        {
            if (seconds < 60) return $"{seconds} 秒";
            return seconds % 60 == 0 ? $"{seconds / 60} 分" : $"{seconds / 60} 分 {seconds % 60} 秒";
        }

        private static Dictionary<string, TestFlowDefinition> Build()
            => new(StringComparer.OrdinalIgnoreCase)
            {
                ["MAIN"] = new TestFlowDefinition
                {
                    Id = "MAIN",
                    Title = "样品测试（旧 Form1D）",
                    // 三段保温（温度 / 热流 / 样品）+ 回热流、回温度的燃烧段，段名直接挂在步骤上
                    Steps = new[]
                    {
                        Step("开始试验", action: "START_TEST"),
                        WaitVm("预热（页面设定）", "preheat"),
                        Step("温度校准 0096", action: "MODE_TEMP_CAL"),
                        Gate("等 DM0024 十位（温度到位）", "ack_temp"),
                        WaitVm("温度段（页面设定）", "temp", "温度段", avgGate: true),
                        Step("热流校准 0097", action: "MODE_HEAT_CAL"),
                        Gate("等 DM0024 百位（热流到位）", "ack_heat"),
                        WaitVm("热流段（页面设定）", "heat", "热流段"),
                        Step("样品测试 0098", action: "MODE_SAMPLE_TEST"),
                        Gate("等 DM0024 千位（样品到位）", "ack_sample"),
                        WaitVm("样品段（按试验时长）", "sample", "样品段"),
                        Step("回热流校准 0097", action: "MODE_HEAT_CAL"),
                        Gate("等 DM0024 百位（热流到位）", "ack_heat"),
                        WaitVm("热流段（页面设定）", "heat", "热流段"),
                        Step("回温度校准 0096", action: "MODE_TEMP_CAL"),
                        Gate("等 DM0024 十位（温度到位）", "ack_temp"),
                        WaitVm("温度段（页面设定）", "temp", "温度段"),
                        Step("停止 / 回原点 001F", action: "STOP_TEST")
                    }
                },
                ["CAL"] = new TestFlowDefinition
                {
                    Id = "CAL",
                    Title = "热电偶校准 + 热流校准（合并子流程）",
                    // 第 5 步热电偶燃烧段、第 9 步热流燃烧段；中间的选择步不记
                    Steps = new[]
                    {
                        Step("开始试验", action: "START_TEST"),
                        WaitCalPreBurn("预燃等待（页面配置）"),
                        Step("温度校准定位 0096", action: "MODE_TEMP_CAL"),
                        Gate("等 DM0024 十位（温度到位）", "ack_temp"),
                        WaitCalBurn("燃烧计时（热电偶，页面配置）", segment: "温度段", avgGate: true),
                        Choose("等待选择：继续热流校准 / 回原点"),
                        Step("热流校准定位 0097", action: "MODE_HEAT_CAL"),
                        Gate("等 DM0024 百位（热流到位）", "ack_heat"),
                        WaitCalBurn("燃烧计时（热流，页面配置）", heat: true, segment: "热流段"),
                        Step("停止 / 回原点 001F", action: "STOP_TEST")
                    }
                }
            };

        private static TestFlowStep Step(string name, string? action = null)
            => new() { Name = name, Action = action };

        private static TestFlowStep Wait(string name, int ms)
            => new() { Name = name, WaitMs = ms };

        /// <summary>秒数由页面输入框给出：preheat / temp / heat 三个保温段，sample 是样品段运行时长。
        /// segment 非空表示这一步是试验段（记数据行）；avgGate 表示倒计时归零即平均值定版。</summary>
        private static TestFlowStep WaitVm(string name, string which, string? segment = null, bool avgGate = false)
            => new() { Name = name, WaitVmSeconds = which, Segment = segment, AvgGate = avgGate };

        private static TestFlowStep WaitCalPreBurn(string name) => new() { Name = name, WaitCalPreBurn = true };

        private static TestFlowStep WaitCalBurn(string name, bool heat = false, string? segment = null, bool avgGate = false)
            => new() { Name = name, WaitCalBurn = !heat, WaitCalBurnHeat = heat, Segment = segment, AvgGate = avgGate };

        private static TestFlowStep Choose(string name)
            => new() { Name = name, WaitChoice = true };

        private static TestFlowStep Minutes(string name)
            => new() { Name = name, WaitTestMinutes = true };

        private static TestFlowStep Gate(string name, string channel)
            => new() { Name = name, Gate = channel };
    }
}
