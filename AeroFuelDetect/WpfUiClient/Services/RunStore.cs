// =============================================================================
// RunStore：试验实例的存储与索引（2026-12-24 试验对象化 批 0）
//
// 一个实例一个目录：bin\Ui\data\runs\<runId>\
//   run.json    元数据（原子写：先落 .tmp 再 rename，断电不会留半截文件）
//   raw.jsonl   过程数据，一秒一行、只追加（崩了最多丢最后一行）
//
// 数据源口径（用户 2026-12-24 定）：内存为真源 + 事件通知，不靠每秒扫盘。
//   - 冷启动 Load() 扫一次恢复历史（几十个目录，毫秒级）；
//   - 运行期的变化全部由程序内调用（CreateDraft / Archive / Discard / Begin / Finish），
//     改完内存集合就抛 Changed，列表即时重画；
//   - 「刷新」按钮/手工改文件后想对齐，再调一次 Load() 即可。
//
// 试验状态机（RunState）：new → running → completed / aborted；启动恢复把残留 running 判 interrupted。
// 草稿语义：同一时刻只有一条 draft；点「开始」即自动存档（draft=false），之后不再被新建覆盖。
// 校准（TEMP / HEAT）不建 run、不进列表（本类只认 MAIN 流程）。
// =============================================================================
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Services
{
    public sealed class RunStore
    {
        /// <summary>过程数据目录：bin\Ui\data\runs（整目录不入 git，见仓库 .gitignore）。</summary>
        public static string RunsDir => Path.Combine(AppContext.BaseDirectory, "Ui", "data", "runs");

        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private readonly FlowRowsViewModel _flows;
        private readonly EnvironmentViewModel _env;
        private readonly StatusBarViewModel _status;

        private StreamWriter? _writer;          // 进行中那条的 raw.jsonl 句柄
        private FlowTable? _hookedTable;        // 当前挂着的输出目标（只挂 MAIN）
        private int _rowCount;                  // 本次已追加的行数（写给 data.rows）

        public RunStore(FlowRowsViewModel flows, EnvironmentViewModel env, StatusBarViewModel status)
        {
            _flows = flows;
            _env = env;
            _status = status;
        }

        /// <summary>全部试验实例（新在前）。列表 / 工作台都绑它。</summary>
        public ObservableCollection<TestRun> Items { get; } = new();

        /// <summary>任何增删改之后抛一次；页面订阅它即时重画（不轮询）。</summary>
        public event Action? Changed;

        /// <summary>正在跑的那条（没有就是 null）。</summary>
        public TestRun? Running => Items.FirstOrDefault(r => r.IsRunning);

        /// <summary>当前草稿（未开始且可被覆盖的那条）。</summary>
        public TestRun? Draft => Items.FirstOrDefault(r => r.Draft);

        /// <summary>工作台「当前试验」用：正在跑的优先，否则草稿，都没有就 null。</summary>
        public TestRun? Current => Running ?? Draft;

        /// <summary>有运行会话时，试验列表只放行「进运行页」这一条路（用户口径）。</summary>
        public bool LockedByRunning => Running is not null;

        // ==================== 冷启动恢复 ====================

        /// <summary>
        /// 扫一遍 runs 目录重建内存索引。上次没正常结束的 running 判「已中断」并落盘，
        /// 数据文件原样保留（结果页仍能看到那一次采到的行）。
        /// </summary>
        public void Load()
        {
            Items.Clear();
            try
            {
                Directory.CreateDirectory(RunsDir);
                foreach (var dir in Directory.GetDirectories(RunsDir).OrderByDescending(d => d, StringComparer.Ordinal))
                {
                    var json = Path.Combine(dir, "run.json");
                    if (!File.Exists(json)) continue;
                    TestRun? run;
                    try
                    {
                        run = JsonSerializer.Deserialize<TestRun>(File.ReadAllText(json, Encoding.UTF8));
                    }
                    catch (Exception ex)
                    {
                        _status.AppendLog("读取试验元数据失败（跳过）：" + Path.GetFileName(dir) + " —— " + ex.Message);
                        continue;
                    }
                    if (run is null || string.IsNullOrWhiteSpace(run.RunId)) continue;
                    if (run.State == RunState.Running)
                    {
                        run.State = RunState.Interrupted;
                        run.Draft = false;
                        run.EndedAt ??= Now();
                        run.Log.Add("启动恢复：上一次运行没有正常结束，判为已中断（数据保留）。");
                        TryPersist(run);
                    }
                    Items.Add(run);
                }
            }
            catch (Exception ex)
            {
                _status.AppendLog("扫描试验目录失败：" + ex.Message);
            }
            Changed?.Invoke();
        }

        // ==================== 新建 / 存档 / 丢弃 ====================

        /// <summary>
        /// 新建一条草稿（未开始）。样品名称取信息页当前值；同一时刻只允许一条草稿，
        /// 调用方（新建试验页）必须先处理掉旧草稿（存档或丢弃）再来调这个。
        /// </summary>
        public TestRun CreateDraft(string? sample = null)
        {
            if (Draft is not null)
            {
                // 兜底：调用方漏了守卫也不能出现两条草稿。
                _status.AppendLog("已有一条未开始的草稿，先存档或丢弃后再新建（未新建）。");
                return Draft;
            }

            var run = new TestRun
            {
                RunId = NewRunId(),
                Kind = "sample",
                Sample = CleanSample(sample),
                State = RunState.New,
                Draft = true,
                CreatedAt = Now()
            };
            run.Basic = SnapshotBasic();
            run.Log.Add("新建试验（未开始，草稿）");

            Directory.CreateDirectory(RunDir(run.RunId));
            TryPersist(run);
            Items.Insert(0, run);
            Changed?.Invoke();
            _status.AppendLog($"新建试验 {run.RunId}：{run.Sample}（未开始）");
            return run;
        }

        /// <summary>
        /// 手动存档（信息页的「存档」按钮）：草稿转成普通未开始记录，不再被新建覆盖。
        /// 状态仍是「未开始」（用户口径：存档不改状态词）。
        /// </summary>
        public bool Archive(TestRun? run)
        {
            if (run is null || !run.Draft) return false;
            run.Draft = false;
            run.ArchivedAt = Now();
            run.Log.Add("手动存档（未开始）");
            TryPersist(run);
            Changed?.Invoke();
            _status.AppendLog($"试验 {run.RunId} 已存档（状态仍是未开始）");
            return true;
        }

        /// <summary>
        /// 丢弃（= 覆盖）：只允许丢草稿，整个实例目录一起删。调用方必须已做二次确认。
        /// </summary>
        public bool Discard(TestRun? run)
        {
            if (run is null || !run.Draft) return false;
            try
            {
                var dir = RunDir(run.RunId);
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
            catch (Exception ex)
            {
                _status.AppendLog($"丢弃试验 {run.RunId} 失败（目录删不掉）：{ex.Message}");
                return false;
            }
            Items.Remove(run);
            Changed?.Invoke();
            _status.AppendLog($"试验 {run.RunId} 已丢弃（覆盖）");
            return true;
        }

        // ==================== 开始 / 收尾 / 报告 ====================

        /// <summary>
        /// 引擎启动成功回调（只认 MAIN 样品测试）。没有草稿就直接补一条（从菜单直进运行页的老路径），
        /// 有草稿就把那条转进行中。点开始即自动存档：draft=false。
        /// </summary>
        public void BeginIfSample(string? flowId)
        {
            if (!string.Equals(flowId, "MAIN", StringComparison.OrdinalIgnoreCase)) return;

            // 理论上引擎已保证单流程在跑；万一有残留 running（例如上次来不及收尾），先判中断。
            var stale = Running;
            if (stale is not null)
            {
                CloseRun(stale, RunState.Interrupted, "开始新试验前发现上一条还在进行中，判为已中断。");
            }

            var run = Draft ?? CreateDraft(_env.BasicInfo.SampleName);
            run.State = RunState.Running;
            run.Draft = false;                    // 开始即自动存档
            run.StartedAt = Now();
            run.Basic = SnapshotBasic();          // 开始那一刻的信息页值就是这次试验的条件
            run.Log.Add("开始运行（自动存档）");
            TryPersist(run);
            OpenRawWriter(run);
            HookTable();
            Changed?.Invoke();
            _status.AppendLog($"试验 {run.RunId} 开始：{run.Sample}，过程数据写 runs\\{run.RunId}\\raw.jsonl");
        }

        /// <summary>
        /// 流程收尾（CoreBridge.RequestExport 的两个分支都调这里）。
        /// 只认 MAIN；关火那次导出时流程还在跑，跳过，等真正结束那一次再收。
        /// </summary>
        public void NotifyFlowFinished(string reason)
        {
            var table = AppHost.Current.Engine.CurrentTable;
            if (table is null || !string.Equals(table.FlowId, "MAIN", StringComparison.OrdinalIgnoreCase)) return;
            if (AppHost.Current.Engine.IsBusy) return;      // 关火导出，流程还没停，等最终收尾

            var run = Running;
            if (run is null) return;
            var state = reason.Contains("异常", StringComparison.Ordinal)
                ? RunState.Aborted
                : reason.Contains("完成", StringComparison.Ordinal)
                    ? RunState.Completed
                    : RunState.Aborted;
            CloseRun(run, state, "结束：" + reason);
        }

        /// <summary>报告落盘后回填路径（样品测试报告 → 该次实例）。</summary>
        public void AttachReport(string path)
        {
            var run = Running ?? Items.FirstOrDefault(r => r.State == RunState.Completed || r.State == RunState.Aborted);
            if (run is null) return;
            run.Report = path;
            run.Log.Add("报告：" + Path.GetFileName(path));
            TryPersist(run);
            Changed?.Invoke();
        }

        /// <summary>
        /// 信息页「保存」时把当前表单值写回这条实例（样品名称 + 基本信息快照），
        /// 这样未开始的试验也有自己的数据，不必等到点开始才落一次。
        /// </summary>
        public void UpdateBasic(TestRun? run)
        {
            if (run is null) return;
            run.Basic = SnapshotBasic();
            run.Sample = CleanSample(_env.BasicInfo.SampleName);
            run.Log.Add("信息页保存（更新基本信息）");
            TryPersist(run);
            Changed?.Invoke();
        }

        /// <summary>
        /// 仅供自检探针使用（Diagnostics\RunProbe，验完即删）：按给定终态收口当前进行中的实例。
        /// 生产代码不走这里——收口只有 NotifyFlowFinished 一个入口。
        /// </summary>
        internal void FinishForProbe(string state, string logLine)
        {
            var run = Running;
            if (run is null) return;
            CloseRun(run, state, logLine);
        }

        // ==================== 过程数据 ====================

        private void HookTable()
        {
            UnhookTable();
            _hookedTable = _flows.SampleFlow;
            _hookedTable.RawRowAppended += OnRawRow;
        }

        private void UnhookTable()
        {
            if (_hookedTable is not null) _hookedTable.RawRowAppended -= OnRawRow;
            _hookedTable = null;
        }

        private void OnRawRow(SampleRow row)
        {
            if (_writer is null) return;
            try
            {
                _writer.WriteLine(JsonSerializer.Serialize(new RawLine(row)));
                _rowCount++;
            }
            catch (Exception ex)
            {
                _status.AppendLog("过程数据写入失败：" + ex.Message);
                CloseWriter();
            }
        }

        private void OpenRawWriter(TestRun run)
        {
            CloseWriter();
            Directory.CreateDirectory(RunDir(run.RunId));
            var path = RawPath(run.RunId);
            // FileShare.ReadWrite：运行中允许外部查看（记事本 / 结果页取数），写入仍然只有这一处。
            _writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite),
                                       new UTF8Encoding(false)) { AutoFlush = true };
            _rowCount = CountLines(path);      // 续写（理论上不会，防御）
            run.Data = new RunDataInfo { Format = "jsonl", File = "raw.jsonl", Rows = _rowCount };
        }

        private void CloseWriter()
        {
            try { _writer?.Flush(); } catch { /* 关句柄失败不致命 */ }
            try { _writer?.Dispose(); } catch { /* 同上 */ }
            _writer = null;
        }

        /// <summary>把一条运行中/异常的试验收口：关数据文件、算时长、落盘、广播。</summary>
        private void CloseRun(TestRun run, string state, string logLine)
        {
            CloseWriter();
            UnhookTable();

            run.State = state;
            run.Draft = false;
            run.EndedAt ??= Now();
            // 时长以引擎定格用时为准（与界面显示同一组数）；拿不到才退回墙钟。
            var elapsedMs = AppHost.Current.Engine.GetState("MAIN").ElapsedMs;
            run.DurationSec = elapsedMs > 0 ? elapsedMs / 1000.0 : Math.Max(0, (DateTimeOffset.Now - Parse(run.StartedAt ?? run.CreatedAt)).TotalSeconds);
            var path = RawPath(run.RunId);
            run.Data.Rows = _rowCount;
            run.Data.Bytes = File.Exists(path) ? new FileInfo(path).Length : 0;
            run.Log.Add(logLine);
            TryPersist(run);
            Changed?.Invoke();
            _status.AppendLog($"试验 {run.RunId} {RunState.Zh(state)}：过程 {run.Data.Rows} 行 / {run.Data.Bytes} 字节");
        }

        // ==================== 落盘小工具 ====================

        private void TryPersist(TestRun run)
        {
            try
            {
                var dir = RunDir(run.RunId);
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, "run.json");
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(run, JsonOpts), new UTF8Encoding(false));
                File.Move(tmp, path, true);
            }
            catch (Exception ex)
            {
                _status.AppendLog("写试验元数据失败：" + ex.Message);
            }
        }

        private string NewRunId()
        {
            var id = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            var candidate = id;
            var n = 2;
            while (Directory.Exists(RunDir(candidate))) candidate = id + "-" + n++;
            return candidate;
        }

        private Dictionary<string, string> SnapshotBasic()
        {
            var b = _env.BasicInfo;
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["SCANSHUC1"] = (b.SampleName ?? "").Trim(),
                ["SCANSHUC2"] = (b.TestBasis ?? "").Trim(),
                ["SCANSHUC3"] = (b.SpecModel ?? "").Trim(),
                ["SCANSHUC4"] = (b.AmbientTemp ?? "").Trim(),
                ["SCANSHUC5"] = (b.AmbientHumidity ?? "").Trim(),
                ["SCANSHUC6"] = (b.DeviceNo ?? "").Trim(),
                ["SCANSHUC7"] = (b.FuelType ?? "").Trim(),
                ["SCANSHUC8"] = (b.ReportNo ?? "").Trim(),
                ["SCANSHUC9"] = (b.TestDate ?? "").Trim(),
                ["SCANSHUC40"] = (b.FireSeconds ?? "").Trim(),
                ["SCANSHUC41"] = (b.Operator ?? "").Trim()
            };
        }

        private static string CleanSample(string? sample)
            => string.IsNullOrWhiteSpace(sample) ? "未填样品名称" : sample.Trim();

        private static int CountLines(string path)
        {
            try
            {
                if (!File.Exists(path)) return 0;
                return File.ReadLines(path).Count(l => l.Length > 0);
            }
            catch { return 0; }
        }

        private static string Now() => DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz");

        private static DateTimeOffset Parse(string s)
            => DateTimeOffset.TryParse(s, out var at) ? at : DateTimeOffset.Now;

        public static string RunDir(string runId) => Path.Combine(RunsDir, runId);
        public static string RawPath(string runId) => Path.Combine(RunDir(runId), "raw.jsonl");
        public static string JsonPath(string runId) => Path.Combine(RunDir(runId), "run.json");

        /// <summary>
        /// 把某条实例的过程数据读回内存行（结果页 / 导出用）。只读、不驱动引擎；
        /// 返回前 total 给出行数，take 控制最多读多少行（结果页首屏只读 200 行）。
        /// 文件格式是 RunStore 自己的事，外部页面不直接解析 JSONL。
        /// </summary>
        public List<SampleRow> ReadRawRows(string runId, int take, out int total)
        {
            total = 0;
            var rows = new List<SampleRow>();
            var path = RawPath(runId);
            if (!File.Exists(path)) return rows;
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sr = new StreamReader(fs, Encoding.UTF8);
                string? line;
                while ((line = sr.ReadLine()) is not null)
                {
                    if (line.Length == 0) continue;
                    total++;
                    if (rows.Count >= take) continue;      // 已经够了，只继续数行数
                    if (TryParseRaw(line, out var row)) rows.Add(row);
                }
            }
            catch (Exception ex)
            {
                _status.AppendLog($"读取过程数据失败（{runId}）：{ex.Message}");
            }
            return rows;
        }

        private static bool TryParseRaw(string line, out SampleRow row)
        {
            row = new SampleRow();
            try
            {
                using var doc = JsonDocument.Parse(line);
                var r = doc.RootElement;
                row.TestSeconds = r.TryGetProperty("s", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt32() : 0;
                row.Time = r.TryGetProperty("t", out var t) && t.ValueKind == JsonValueKind.String ? (t.GetString() ?? "") : "";
                if (r.TryGetProperty("T", out var tc) && tc.ValueKind == JsonValueKind.Array)
                {
                    var arr = tc.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0).ToArray();
                    row.T1 = arr.Length > 0 ? arr[0] : 0; row.T2 = arr.Length > 1 ? arr[1] : 0;
                    row.T3 = arr.Length > 2 ? arr[2] : 0; row.T4 = arr.Length > 3 ? arr[3] : 0;
                    row.T5 = arr.Length > 4 ? arr[4] : 0; row.T6 = arr.Length > 5 ? arr[5] : 0;
                    row.T7 = arr.Length > 6 ? arr[6] : 0;
                }
                if (r.TryGetProperty("water", out var w))
                {
                    row.WaterIn = Num(w, "in"); row.WaterOut = Num(w, "out"); row.WaterRate = Num(w, "rate");
                }
                if (r.TryGetProperty("heat", out var h))
                {
                    row.HeatRate = Num(h, "rate"); row.HeatFlux = Num(h, "flux");
                }
                if (r.TryGetProperty("fluid", out var f))
                {
                    row.Pressure = Num(f, "p"); row.FluidTemp = Num(f, "t"); row.Flow = Num(f, "flow");
                }
                return true;
            }
            catch { return false; }
        }

        private static double Num(JsonElement parent, string name)
            => parent.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;

        // ==================== raw.jsonl 一行 ====================

        /// <summary>
        /// 过程数据一行：字段名用短键（体积优先），语义固定，以后只增不改：
        ///   s 测试秒 / t 时刻 / T 七路热电偶 / water 进·出·水速率 / heat 热流速率·热通量 / fluid 压力·温度·流量
        /// </summary>
        private sealed class RawLine
        {
            [JsonPropertyName("s")] public int S { get; set; }
            [JsonPropertyName("t")] public string T { get; set; } = "";
            [JsonPropertyName("T")] public double[] Tc { get; set; } = Array.Empty<double>();
            [JsonPropertyName("water")] public RawWater Water { get; set; } = new();
            [JsonPropertyName("heat")] public RawHeat Heat { get; set; } = new();
            [JsonPropertyName("fluid")] public RawFluid Fluid { get; set; } = new();

            public RawLine() { }

            public RawLine(SampleRow r)
            {
                S = r.TestSeconds;
                T = r.Time;
                Tc = new[] { r.T1, r.T2, r.T3, r.T4, r.T5, r.T6, r.T7 };
                Water = new RawWater { In = r.WaterIn, Out = r.WaterOut, Rate = r.WaterRate };
                Heat = new RawHeat { Rate = r.HeatRate, Flux = r.HeatFlux };
                Fluid = new RawFluid { P = r.Pressure, T = r.FluidTemp, Flow = r.Flow };
            }
        }

        private sealed class RawWater
        {
            [JsonPropertyName("in")] public double In { get; set; }
            [JsonPropertyName("out")] public double Out { get; set; }
            [JsonPropertyName("rate")] public double Rate { get; set; }
        }

        private sealed class RawHeat
        {
            [JsonPropertyName("rate")] public double Rate { get; set; }
            [JsonPropertyName("flux")] public double Flux { get; set; }
        }

        private sealed class RawFluid
        {
            [JsonPropertyName("p")] public double P { get; set; }
            [JsonPropertyName("t")] public double T { get; set; }
            [JsonPropertyName("flow")] public double Flow { get; set; }
        }
    }
}
