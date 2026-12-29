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
using WpfAppUI.Model;

namespace WpfAppUI.Model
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

        /// <summary>这一段在看板上算哪一类量：Temp / Heat / Sample（空 = 看板不按段切）。
        /// 段名是给人看的（“预热 + 温度段”），看板只认这个。</summary>
        public string BoardKind { get; init; } = "";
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

        /// <summary>当前步按“步号区间”落在哪一段：Temp / Heat / Sample（不分段或不在跑时为空）。
        /// 与 <see cref="Segment"/> 不同，这个从本段第一步就成立——切位、等位那几步也算在本段里，
        /// 所以运行页的段胶囊和看板一进段就切过来，不用等燃烧步（用户口径 2026-12-25）。</summary>
        public string PlanKind { get; init; } = "";

        /// <summary>当前步属于第几段（0 起，MAIN 现为 5 段：温度 / 热流 / 样品 / 回热流 / 回温度），
        /// 只给阶段胶囊着色；不分段或不在跑时 -1。</summary>
        public int PlanIndex { get; init; } = -1;
    }

    /// <summary>
    /// 两条流程的步名表 + 占位文字替换。
    /// 到位口径（与旧工程一致）：DM0018 按 4 位十进制看，十位=温度、百位=热流、千位=样品，个位不用。
    /// </summary>
    internal static class FlowDefinitionsModel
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

        /// <summary>这一步的看板该显示哪类量（就是所在段的 BoardKind）。</summary>
        public static string BoardKindAt(TestFlowDefinition? def, int step)
            => SegmentOf(def, step).Segment?.BoardKind ?? "";

        /// <summary>把“（页面配置）/（按试验时长）”这类占位换成页面里真实填的值；两页各用自己那套。
        /// 带数值的句子只用中文模板、由 Lang.Format 按语言换模板（英文模板在 Lang 词典里，不在这里写第二份）；
        /// 纯名字（开始试验、温度校准 0096 这类）直接走词典。</summary>
        public static string HintedName(string raw, ConditionsModel cond)
        {
            if (string.IsNullOrEmpty(raw)) return raw;
            var pre = Math.Max(0, cond.CalPreBurnSeconds);
            return raw switch
            {
                "预燃等待（页面配置）" => Localization.Lang.Format("预燃等待 {0} 秒", pre),
                "燃烧计时（热电偶，页面配置）" =>
                    Localization.Lang.Format("热电偶燃烧计时 {0} 秒", Math.Max(0, cond.CalBurnSeconds)),
                "燃烧计时（热流，页面配置）" =>
                    Localization.Lang.Format("热流燃烧计时 {0} 秒", Math.Max(0, cond.HeatBurnSeconds)),
                "样品段（按试验时长）" =>
                    Localization.Lang.Format("样品段 {0}", HoldText(Math.Clamp(cond.SampleSeconds, 0, 36000))),
                "预热（页面设定）" =>
                    Localization.Lang.Format("预热 {0}", HoldText(Math.Clamp(cond.PreheatSeconds, 0, 36000))),
                "温度段（页面设定）" =>
                    Localization.Lang.Format("温度段保温 {0}", HoldText(Math.Clamp(cond.TempHoldSeconds, 0, 36000))),
                "热流段（页面设定）" =>
                    Localization.Lang.Format("热流段保温 {0}", HoldText(Math.Clamp(cond.HeatHoldSeconds, 0, 36000))),
                _ => Localization.Lang.Translate(raw)
            };
        }

        /// <summary>秒数在面板上按“几分几秒”显示，整分钟就不带“0 秒”；英文用 min / s。</summary>
        private static string HoldText(int seconds)
        {
            var en = Localization.Lang.IsEnglish;
            if (seconds < 60) return en ? $"{seconds} s" : $"{seconds} 秒";
            if (seconds % 60 == 0) return en ? $"{seconds / 60} min" : $"{seconds / 60} 分";
            return en ? $"{seconds / 60} min {seconds % 60} s" : $"{seconds / 60} 分 {seconds % 60} 秒";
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
                    // 五段（2026-12-25 用户口径）：样品段后面再加“回热流段 / 回温度段”，
                    // 回位 + 保温各算一段，一步一段，胶囊按 5 个走；看板类型跟着段的 BoardKind 换。
                    Segments = new[]
                    {
                        new TestFlowSegment { Name = "预热 + 温度段", BoardKind = "Temp", FromStep = 1, ToStep = 5 },
                        new TestFlowSegment { Name = "热流段", BoardKind = "Heat", FromStep = 6, ToStep = 8 },
                        new TestFlowSegment { Name = "样品段", BoardKind = "Sample", FromStep = 9, ToStep = 11 },
                        new TestFlowSegment { Name = "回热流段", BoardKind = "Heat", FromStep = 12, ToStep = 14 },
                        new TestFlowSegment { Name = "回温度段", BoardKind = "Temp", FromStep = 15, ToStep = 18 }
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
                    Segments = new[] { new TestFlowSegment { Name = "热电偶校准", BoardKind = "Temp", FromStep = 1, ToStep = 6 } }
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
                    Segments = new[] { new TestFlowSegment { Name = "热流校准", BoardKind = "Heat", FromStep = 1, ToStep = 6 } }
                }
            };

        // =====================================================================
        // 步骤名的现场通俗说法（2026-12-29 从 FlowProgressControl 外移到这里：
        // 这是“这张流程表的步骤叫什么”，属数据，不属控件怎么画）
        // =====================================================================

        /// <summary>步骤原名 → 现场能看懂的说法。查不到就用原名（去掉尾部四位十六进制指令号）。</summary>
        private static readonly Dictionary<string, string> FriendlyStepNames = new(StringComparer.Ordinal)
        {
            ["开始试验"] = "开始试验",
            ["预热 300 s"] = "预热 5 分钟",
            ["温度校准 0096"] = "切到温度校准",
            ["温度校准定位 0096"] = "移动到温度校准位",
            ["热流校准 0097"] = "切到热流校准",
            ["热流校准定位 0097"] = "移动到热流校准位",
            ["样品测试 0098"] = "切到样品测试",
            ["回热流校准 0097"] = "回到热流校准位",
            ["回温度校准 0096"] = "回到温度校准位",
            ["停止 / 回原点 001F"] = "停止并回原点",
            ["温度段 300 s"] = "温度段保温 5 分钟",
            ["热流段 300 s"] = "热流段保温 5 分钟",
            ["样品段（按试验时长）"] = "样品段运行（按设定时长）",
            ["预燃等待（页面配置）"] = "预燃等待（按页面设定）",
            ["燃烧计时（页面配置）"] = "燃烧计时（按页面设定）",
            ["等 DM0018 十位（温度到位）"] = "等设备温度位到位",
            ["等 DM0018 百位（热流到位）"] = "等设备热流位到位",
            ["等 DM0018 千位（样品到位）"] = "等设备样品位到位",
            ["结算热电偶平均值"] = "结算热电偶平均值（定格 120 秒均值）"
        };

        /// <summary>把步骤原名换成现场说法；表里没有时兜底去掉结尾的四位十六进制指令号。</summary>
        public static string FriendlyStepName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return raw;
            if (FriendlyStepNames.TryGetValue(raw, out var friendlyName)) return friendlyName;

            // 兜底：去掉结尾的四位十六进制指令号（如 “温度校准 0096” → “温度校准”）。
            var trimmed = raw.TrimEnd();
            var spaceIndex = trimmed.LastIndexOf(' ');
            if (spaceIndex > 0)
            {
                var tailText = trimmed.Substring(spaceIndex + 1);
                if (tailText.Length == 4
                    && int.TryParse(tailText, System.Globalization.NumberStyles.HexNumber, null, out _))
                    return trimmed.Substring(0, spaceIndex);
            }
            return raw;
        }

        private static TestFlowStep Name(string name) => new() { Name = name };
    }
}