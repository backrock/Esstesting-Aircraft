// =============================================================================
// TestRunModel：一条试验实例（用户 2026-12-24 定：试验是对象，新建试验就是一个新实例）。
//
// 落盘格式 run.json（一个实例一个目录：bin\Ui\data\runs\<runId>\run.json）：
//   schema / runId / kind / sample / state / draft / 时间戳 / basic / cond / data / results / report / log
//   results = 这条试验的结论值（七路定版均值、常温、热流速率、实测流体、定位、各段行数与燃烧秒、收尾原因），
//             跑的时候一次算好；重建报告直接读这份，不从 raw.json 的每秒行重算。
// 字段只增不改：以后要加字段（操作员、备注、多段明细…）直接往 basic 或新键里加，
// 老文件照样能读；存储实现以后换 sqlite 时，测试列表/界面不用动。
//
// state 只有六个（用户口径，枚举可扩）：new / running / completed / abnormal / aborted / interrupted
//   new        未开始（含已存档的未开始）
//   running    进行中
//   completed  已完成
//   abnormal   异常（流程走完但数据不合口径：温度段燃烧不足 120 秒，没有热电偶平均值）
//   aborted    已中止（手停 / 回原点 / 关火 / 异常停止）
//   interrupted 已中断（启动时发现上次运行没收尾）
// draft=true 表示“当前草稿”：同一时刻只有一条，点开始即自动转 false（=自动存档）。
// =============================================================================
using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace WpfAppUI.Model
{
    /// <summary>试验状态词表（落盘用小写枚举，界面显示中文由 UI 映射）。</summary>
    public static class RunState
    {
        public const string New = "new";
        public const string Running = "running";
        public const string Completed = "completed";
        /// <summary>流程走完了但数据不合口径（温度段燃烧不足 120 秒，无热电偶平均值）。</summary>
        public const string Abnormal = "abnormal";
        public const string Aborted = "aborted";
        public const string Interrupted = "interrupted";

        /// <summary>状态 → 显示词（列表 / 工作台 / 结果页共用这一处映射，按当前语言取词）。</summary>
        public static string Zh(string state) => Localization.Lang.Translate(state switch
        {
            Running => "进行中",
            Completed => "已完成",
            Abnormal => "异常",
            Aborted => "已中止",
            Interrupted => "已中断",
            _ => "未开始"
        });
    }

    /// <summary>过程数据描述（run.json 里的 data 段）。</summary>
    public sealed class RunDataInfo
    {
        [JsonPropertyName("format")] public string Format { get; set; } = "jsonl";
        [JsonPropertyName("file")] public string File { get; set; } = "raw.json";
        [JsonPropertyName("rows")] public int Rows { get; set; }
        [JsonPropertyName("bytes")] public long Bytes { get; set; }
    }

    /// <summary>实测流体三项（报告 SCANSHUC26/27/28 用的就是这三路读数）。</summary>
    public sealed class RunFluidResult
    {
        [JsonPropertyName("pressure")] public double? Pressure { get; set; }   // 流体压力 kPa
        [JsonPropertyName("flow")] public double? Flow { get; set; }           // 流体流量 L/min
        [JsonPropertyName("temp")] public double? Temp { get; set; }           // 流体温度 ℃
    }

    /// <summary>定位：最后一次下发的 8 字坐标 + 目标位置 + 实到读数（原值，1 坐标 = 10 脉冲）。</summary>
    public sealed class RunPositionResult
    {
        [JsonPropertyName("words")] public string[]? Words { get; set; }
        [JsonPropertyName("targetHeight")] public string TargetHeight { get; set; } = "";
        [JsonPropertyName("targetDist")] public string TargetDist { get; set; } = "";
        [JsonPropertyName("arRot")] public int ArRot { get; set; }
        [JsonPropertyName("arHeight")] public int ArHeight { get; set; }
        [JsonPropertyName("arDist")] public int ArDist { get; set; }
    }

    /// <summary>一段的结局：行数、燃烧了多少秒、起止时刻。</summary>
    public sealed class RunSegmentResult
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("rows")] public int Rows { get; set; }
        [JsonPropertyName("seconds")] public int Seconds { get; set; }
        [JsonPropertyName("from")] public string From { get; set; } = "";
        [JsonPropertyName("to")] public string To { get; set; } = "";
    }

    /// <summary>
    /// 结论值（run.json 里的 results 段）：跑的时候算好的小数据。
    /// 过程行仍只躺在 raw.json 里，这里不存行；重建报告直接读这份，不再从行里重算。
    /// </summary>
    public sealed class RunResults
    {
        /// <summary>温度段满 120 秒后的七路热电偶定版均值（现场按帧加权那份），没算出来就是 null。</summary>
        [JsonPropertyName("thermoAverage")] public double[]? ThermoAverage { get; set; }
        /// <summary>预热段开头几行的七路均值（＝试验后校准的常温），预热段没跑就是 null。</summary>
        [JsonPropertyName("ambientThermo")] public double[]? AmbientThermo { get; set; }
        [JsonPropertyName("ambientHeatRate")] public double? AmbientHeatRate { get; set; }
        [JsonPropertyName("ambientHeatFlux")] public double? AmbientHeatFlux { get; set; }
        /// <summary>热流段满 120 秒后的热流速率均值（＝实验前校准的热流速率）。</summary>
        [JsonPropertyName("heatRatePre")] public double? HeatRatePre { get; set; }
        [JsonPropertyName("fluid")] public RunFluidResult Fluid { get; set; } = new();
        [JsonPropertyName("position")] public RunPositionResult Position { get; set; } = new();
        [JsonPropertyName("segments")] public List<RunSegmentResult> Segments { get; set; } = new();
        /// <summary>收尾原因（流程完成 / 中途停止 / 回原点 / 异常停止）。</summary>
        [JsonPropertyName("endReason")] public string EndReason { get; set; } = "";
    }

    public sealed class TestRunModel
    {
        [JsonPropertyName("schema")] public int Schema { get; set; } = 1;
        [JsonPropertyName("runId")] public string RunId { get; set; } = "";
        /// <summary>试验类型（功能模块口径）：目前只有 sample；校准不建 run。</summary>
        [JsonPropertyName("kind")] public string Kind { get; set; } = "sample";
        [JsonPropertyName("sample")] public string Sample { get; set; } = "";
        [JsonPropertyName("state")] public string State { get; set; } = RunState.New;
        [JsonPropertyName("draft")] public bool Draft { get; set; } = true;
        [JsonPropertyName("createdAt")] public string CreatedAt { get; set; } = "";
        [JsonPropertyName("startedAt")] public string? StartedAt { get; set; }
        [JsonPropertyName("endedAt")] public string? EndedAt { get; set; }
        [JsonPropertyName("archivedAt")] public string? ArchivedAt { get; set; }
        [JsonPropertyName("durationSec")] public double DurationSec { get; set; }
        /// <summary>基本信息快照（SCANSHUC1..9 + 40 的口径，键名就是 ini 键）。</summary>
        [JsonPropertyName("basic")] public Dictionary<string, string> Basic { get; set; } = new();
        /// <summary>
        /// 边界条件快照（SCANSHUC21..29 + 30/31/33 + 37..40，共 16 项）。
        /// 2026-12-25：原来只存基本信息，边界条件只在内存里，跑完就没记录；现在信息页「存档」一并存这份。
        /// </summary>
        [JsonPropertyName("cond")] public Dictionary<string, string> Cond { get; set; } = new();
        [JsonPropertyName("data")] public RunDataInfo Data { get; set; } = new();
        /// <summary>结论值（见 RunResults）：重建报告只读这份 + raw.json 的行，不再重算。</summary>
        [JsonPropertyName("results")] public RunResults? Results { get; set; }
        [JsonPropertyName("report")] public string? Report { get; set; }
        /// <summary>关键事件：新建 / 开始（自动存档）/ 存档 / 结束原因，结果页照它讲过程。</summary>
        [JsonPropertyName("log")] public List<string> Log { get; set; } = new();

        // ---- 界面派生（不落盘） ----

        /// <summary>状态显示：「未开始」的草稿和已存档记录外观一致（用户口径，不做细分标记）。</summary>
        [JsonIgnore] public string StateText => RunState.Zh(State);

        /// <summary>试验类型显示名（kind → 功能模块名，不显示旧 item 分组键）。</summary>
        [JsonIgnore] public string KindText => "样品测试";

        [JsonIgnore] public bool IsRunning => State == RunState.Running;

        /// <summary>开始时间显示：跑起来了用 startedAt，没跑用 createdAt，都取 hh:mm。</summary>
        [JsonIgnore]
        public string StartedText
        {
            get
            {
                var s = StartedAt ?? CreatedAt;
                return DateTimeOffset.TryParse(s, out var at) ? at.ToString("yyyy-MM-dd HH:mm") : "—";
            }
        }

        /// <summary>时长显示：进行中由界面按实时算；已结束用 durationSec。</summary>
        [JsonIgnore]
        public string DurationText
        {
            get
            {
                if (State == RunState.Running) return "—";
                var sec = Math.Max(0, DurationSec);
                return TimeSpan.FromSeconds(sec).ToString(@"hh\:mm\:ss");
            }
        }
    }
}
