// =============================================================================
// 流程显示表（2026-12-14，v4 第二次改口径）
//
// 这张表现在只负责“显示”：每个步号叫什么、一条流程有多少步。
// 进度条分母、步名文字、报告与日志里的步骤名都从这里取。
//
// 执行顺序已搬走：MAIN 在 Services\SampleTestLoop.cs，CAL 在 Services\ThermoCalLoop.cs，
// 各自一个 while 从头写到尾。这里只剩纯数据，没有任务、没有设备调用、没有可变状态。
// 改顺序请改那两个循环；改文字请改这张表，两边的步号必须对得上。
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

    /// <summary>一步的显示文字（只有名字，执行内容不在这里）。</summary>
    public sealed class TestFlowStep
    {
        public string Name { get; init; } = "";
    }

    /// <summary>
    /// 一条流程按“段”切分，只管显示：段内步骤卡一次只显示一段（卡头标「1 / 3」），
    /// 后台仍是一条从头跑到尾的流程，引擎、步号、报告口径都不变（2026-12-24 用户口径）。
    /// 步号与 Steps 一一对应（1-based，含首尾），改 Steps 必须同步改这里。
    /// </summary>
    public sealed class TestFlowSegment
    {
        public string Name { get; init; } = "";
        public int FromStep { get; init; } = 1;
        public int ToStep { get; init; } = 1;
    }

    public sealed class TestFlowDefinition
    {
        public string Id { get; init; } = "";
        public string Title { get; init; } = "";
        public IReadOnlyList<TestFlowStep> Steps { get; init; } = Array.Empty<TestFlowStep>();

        /// <summary>显示分段；空 = 不分段（整条流程一次显示）。</summary>
        public IReadOnlyList<TestFlowSegment> Segments { get; init; } = Array.Empty<TestFlowSegment>();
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
        /// <summary>当前步的段名（试验段才非 null，由流程循环自己标）。</summary>
        public string? Segment { get; init; }
    }

    /// <summary>
    /// 两条流程的步名表 + 占位文字替换。
    /// 到位口径（与旧工程一致）：DM0018 按 4 位十进制看，十位=温度、百位=热流、千位=样品，个位不用。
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

        /// <summary>步号落在第几段（1-based，段对象一起返回）；没定义分段时返回 (0, null)。</summary>
        public static (int Index, TestFlowSegment? Segment) SegmentOf(TestFlowDefinition? def, int step)
        {
            if (def is null || def.Segments.Count == 0) return (0, null);
            var total = Math.Max(1, def.Steps.Count);
            var s = Math.Clamp(step, 1, total);
            for (var i = 0; i < def.Segments.Count; i++)
            {
                var seg = def.Segments[i];
                if (s >= seg.FromStep && s <= seg.ToStep) return (i + 1, seg);
            }
            return (def.Segments.Count, def.Segments[^1]);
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
                    Steps = new[]
                    {
                        Name("开始试验"),
                        Name("预热（页面设定）"),
                        Name("温度校准 0096"),
                        Name("等 DM0018 十位（温度到位）"),
                        Name("温度段（页面设定）"),
                        Name("热流校准 0097"),
                        Name("等 DM0018 百位（热流到位）"),
                        Name("热流段（页面设定）"),
                        Name("样品测试 0098"),
                        Name("等 DM0018 千位（样品到位）"),
                        Name("样品段（按试验时长）"),
                        Name("回热流校准 0097"),
                        Name("等 DM0018 百位（热流到位）"),
                        Name("热流段（页面设定）"),
                        Name("回温度校准 0096"),
                        Name("等 DM0018 十位（温度到位）"),
                        Name("温度段（页面设定）"),
                        Name("流程结束（不回原点）")
                    },
                    // 三段：预热 + 温度段 / 热流段 / 样品段（样品段含最后的回位与结束）。
                    Segments = new[]
                    {
                        new TestFlowSegment { Name = "预热 + 温度段", FromStep = 1, ToStep = 5 },
                        new TestFlowSegment { Name = "热流段", FromStep = 6, ToStep = 8 },
                        new TestFlowSegment { Name = "样品段", FromStep = 9, ToStep = 18 }
                    }
                },
                // 2026-12-18：热电偶校准与热流校准拆成两条独立流程、两页两张表；
                // 原来的合并流程 CAL（含“继续热流 / 回原点 / 停止”等待选择）整条删除。
                ["TEMP"] = new TestFlowDefinition
                {
                    Id = "TEMP",
                    Title = "热电偶校准",
                    Steps = new[]
                    {
                        Name("开始试验"),
                        Name("预燃等待（页面配置）"),
                        Name("温度校准定位 0096"),
                        Name("等 DM0018 十位（温度到位）"),
                        Name("燃烧计时（热电偶，页面配置）"),
                        Name("流程结束（不回原点）")
                    },
                    Segments = new[] { new TestFlowSegment { Name = "热电偶校准", FromStep = 1, ToStep = 6 } }
                },
                ["HEAT"] = new TestFlowDefinition
                {
                    Id = "HEAT",
                    Title = "热流校准",
                    Steps = new[]
                    {
                        Name("开始试验"),
                        Name("预燃等待（页面配置）"),
                        Name("热流校准定位 0097"),
                        Name("等 DM0018 百位（热流到位）"),
                        Name("燃烧计时（热流，页面配置）"),
                        Name("流程结束（不回原点）")
                    },
                    Segments = new[] { new TestFlowSegment { Name = "热流校准", FromStep = 1, ToStep = 6 } }
                }
            };

        private static TestFlowStep Name(string name) => new() { Name = name };
    }
}