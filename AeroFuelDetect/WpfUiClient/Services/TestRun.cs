// =============================================================================
// TestRun：一条试验实例（用户 2026-12-24 定：试验是对象，新建试验就是一个新实例）。
//
// 落盘格式 run.json（一个实例一个目录：bin\Ui\data\runs\<runId>\run.json）：
//   schema / runId / kind / sample / state / draft / 时间戳 / basic / data / report / log
// 字段只增不改：以后要加字段（操作员、备注、多段明细…）直接往 basic 或新键里加，
// 老文件照样能读；存储实现以后换 sqlite 时，测试列表/界面不用动。
//
// state 只有五个（用户口径，枚举可扩）：new / running / completed / aborted / interrupted
//   new        未开始（含已存档的未开始）
//   running    进行中
//   completed  已完成
//   aborted    已中止（手停 / 回原点 / 关火 / 异常停止）
//   interrupted 已中断（启动时发现上次运行没收尾）
// draft=true 表示“当前草稿”：同一时刻只有一条，点开始即自动转 false（=自动存档）。
// =============================================================================
using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace WpfAppUI.Services
{
    /// <summary>试验状态词表（落盘用小写枚举，界面显示中文由 UI 映射）。</summary>
    public static class RunState
    {
        public const string New = "new";
        public const string Running = "running";
        public const string Completed = "completed";
        public const string Aborted = "aborted";
        public const string Interrupted = "interrupted";

        /// <summary>状态 → 中文显示（列表 / 工作台 / 结果页共用这一处映射）。</summary>
        public static string Zh(string state) => state switch
        {
            Running => "进行中",
            Completed => "已完成",
            Aborted => "已中止",
            Interrupted => "已中断",
            _ => "未开始"
        };

        /// <summary>状态 → 英文显示（语言切换本期不做，先留好）。</summary>
        public static string En(string state) => state switch
        {
            Running => "Running",
            Completed => "Done",
            Aborted => "Aborted",
            Interrupted => "Interrupted",
            _ => "Not started"
        };
    }

    /// <summary>过程数据描述（run.json 里的 data 段）。</summary>
    public sealed class RunDataInfo
    {
        [JsonPropertyName("format")] public string Format { get; set; } = "jsonl";
        [JsonPropertyName("file")] public string File { get; set; } = "raw.jsonl";
        [JsonPropertyName("rows")] public int Rows { get; set; }
        [JsonPropertyName("bytes")] public long Bytes { get; set; }
    }

    public sealed class TestRun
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
        [JsonPropertyName("data")] public RunDataInfo Data { get; set; } = new();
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
