// =============================================================================
// RunService：试验实例的存储与索引（2026-12-24 试验对象化 批 0）
//
// 一个实例一个目录：bin\Ui\data\runs\<runId>\
//   run.json    元数据（原子写：先落 .tmp 再 rename，断电不会留半截文件）
//   raw.json   过程数据，按段分块（"segments": [ {"name":"温度段","data":[...]}, ... ]），
//              每 5 秒 / 段结束 / 收口时整份原子落盘（先 .tmp 再改名，断电不留半截）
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
using WpfAppUI.Model;

namespace WpfAppUI.Services
{
    public sealed class RunService
    {
        /// <summary>过程数据目录：bin\Ui\data\runs（整目录不入 git，见仓库 .gitignore）。</summary>
        public static string RunsDir => Path.Combine(AppContext.BaseDirectory, "Ui", "data", "runs");

        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private readonly FlowRowsModel _flows;
        private readonly PositioningModel _pos;
        private readonly BasicInfoModel _basic;
        private readonly ConditionsModel _cond;
        private readonly StatusBarModel _status;

        private string _rawPath = "";           // 进行中那条的 raw.json 路径（空 = 没在写）
        private FlowTableModel? _hookedTable;        // 当前挂着的输出目标（只挂 MAIN）
        private int _rowCount;                  // 本次已追加的行数（写给 data.rows）

        // 过程数据按“段”分块攒在内存里，每 5 秒 / 段结束 / 收口时整份原子落盘：
        // raw.json 里就是 { "segments": [ { "name": "温度段", "data": [...] }, { "name": "回温度段", "data": [...] } ] }，
        // 数据按段分开存，谁要哪一段就取哪一段（2026-12-25 用户口径）。
        private readonly List<RawSeg> _rawSegs = new();
        private string _rawOpenName = "";
        private long _rawLastFlush;
        /// <summary>整份落盘的最短间隔（毫秒）：运行中不必每秒重写整份文件。</summary>
        private const int RawFlushMs = 5000;

        public RunService(FlowRowsModel flows, PositioningModel Pos, BasicInfoModel basic,
                        ConditionsModel cond, StatusBarModel status)
        {
            _flows = flows;
            _pos = Pos;
            _basic = basic;
            _cond = cond;
            _status = status;
        }

        /// <summary>全部试验实例（新在前）。列表 / 工作台都绑它。</summary>
        public ObservableCollection<TestRunModel> Items { get; } = new();

        /// <summary>任何增删改之后抛一次；页面订阅它即时重画（不轮询）。</summary>
        public event Action? Changed;

        /// <summary>正在跑的那条（没有就是 null）。</summary>
        public TestRunModel? Running => Items.FirstOrDefault(r => r.IsRunning);

        /// <summary>当前草稿（未开始且可被覆盖的那条）。</summary>
        public TestRunModel? Draft => Items.FirstOrDefault(r => r.Draft);

        /// <summary>工作台「当前试验」用：正在跑的优先，否则草稿，都没有就 null。</summary>
        public TestRunModel? Current => Running ?? Draft;
        // 2026-12-29：删掉 LockedByRunning（零引用）。试验列表的放行判断直接用 Running 是否为 null。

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
                    TestRunModel? run;
                    try
                    {
                        run = JsonSerializer.Deserialize<TestRunModel>(File.ReadAllText(json, Encoding.UTF8));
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
        public TestRunModel CreateDraft(string? sample = null)
        {
            if (Draft is not null)
            {
                // 兜底：调用方漏了守卫也不能出现两条草稿。
                _status.AppendLog("已有一条未开始的草稿，先存档或丢弃后再新建（未新建）。");
                return Draft;
            }

            var run = new TestRunModel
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
        /// 丢弃（= 覆盖）：只允许丢草稿，整个实例目录一起删。调用方必须已做二次确认。
        /// </summary>
        public bool Discard(TestRunModel? run)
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
        /// 引擎启动成功回调（只认 MAIN 样品测试）。用的是哪条实例，按这个顺序定（用户口径 2026-12-25：
        /// 从试验列表点「未开始」那条进来执行，就是这一条转进行中，不许另起一条）：
        /// ① 导航 run= 指向的那条、且还是「未开始」→ 就地转进行中；② 内存里的草稿；③ 都没有才新建。
        /// 点开始即自动存档：draft=false。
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

            // 页面上点「开始试验」时，导航里带着用户从列表点进来的那条试验编号。
            var pickedId = AppHost.Current.Nav.Get("run");
            var picked = string.IsNullOrEmpty(pickedId)
                ? null
                : Items.FirstOrDefault(r => r.State == RunState.New && !r.Draft &&
                                            string.Equals(r.RunId, pickedId, StringComparison.Ordinal));

            var run = picked ?? Draft ?? CreateDraft(_basic.SampleName);
            if (picked is not null) run.Log.Add("从列表点「未开始」的那条，就地转进行中");
            run.State = RunState.Running;
            run.Draft = false;                    // 开始即自动存档
            run.StartedAt = Now();
            run.Basic = SnapshotBasic();          // 开始那一刻的信息页值就是这次试验的条件
            run.Log.Add("开始运行（自动存档）");
            TryPersist(run);
            OpenRawWriter(run);
            HookTable();
            Changed?.Invoke();
            _status.AppendLog($"试验 {run.RunId} 开始：{run.Sample}，过程数据写 runs\\{run.RunId}\\raw.json");
        }

        /// <summary>
        /// 流程收尾（BridgeService.RequestExport 的两个分支都调这里）。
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
            // 流程走完但数据不合口径（温度段燃烧不足 120 秒，没有热电偶平均值）：判异常，不是已完成。
            var abnormal = AppHost.Current.Bridge.AbnormalReason;
            if (abnormal is not null && state == RunState.Completed) state = RunState.Abnormal;
            CloseRun(run, state, abnormal is null ? "结束：" + reason : $"结束：{reason}（判异常：{abnormal}）");
        }

        /// <summary>报告落盘后回填路径（样品测试报告 → 该次实例）。
        /// 报告是异步出的，等它落盘时「运行中」早就收了，所以按停止那一刻抓下来的编号挂，
        /// 不带编号就会挂到列表第一条已完成的实例上（2026-12-25 修复）。</summary>
        public void AttachReport(string path, string? runId = null)
        {
            var run = string.IsNullOrEmpty(runId)
                ? null
                : Items.FirstOrDefault(r => string.Equals(r.RunId, runId, StringComparison.Ordinal));
            run ??= Running ?? Items.FirstOrDefault(r => r.State == RunState.Completed || r.State == RunState.Abnormal || r.State == RunState.Aborted);
            if (run is null) return;
            run.Report = path;
            run.Log.Add("报告：" + Path.GetFileName(path));
            TryPersist(run);
            Changed?.Invoke();
        }

        /// <summary>
        /// 报告不完整（报告没数据 / 报告生成失败）：把本已「已完成」的试验改判「异常」。
        /// 报告是异步出的，落盘时实例早已收口，所以这里按停止那一刻的编号回捞。
        /// 手停 / 回原点那些原本就是「已中止」的，不动。
        /// </summary>
        public void FlagReportIncomplete(string? runId, string reason)
        {
            var run = string.IsNullOrEmpty(runId)
                ? null
                : Items.FirstOrDefault(r => string.Equals(r.RunId, runId, StringComparison.Ordinal));
            run ??= Running;
            if (run is null || run.State != RunState.Completed) return;
            run.State = RunState.Abnormal;
            run.Log.Add("报告不完整：" + reason);
            TryPersist(run);
            Changed?.Invoke();
            _status.AppendLog($"试验 {run.RunId} 判异常：报告不完整（{reason}）");
        }

        /// <summary>
        /// 信息页「保存」时把当前表单值写回这条实例（样品名称 + 基本信息快照），
        /// 这样未开始的试验也有自己的数据，不必等到点开始才落一次。
        /// </summary>
        public void UpdateBasic(TestRunModel? run)
        {
            if (run is null) return;
            run.Basic = SnapshotBasic();
            run.Cond = IniService.SnapshotConditions(_cond);
            run.Sample = CleanSample(_basic.SampleName);
            run.Log.Add("信息页保存（更新基本信息 + 边界条件）");
            TryPersist(run);
            Changed?.Invoke();
        }

        /// <summary>
        /// 信息页「存档」：把这一版表单值（基本 11 项 + 边界条件 16 项）写进这条未开始的试验，
        /// 并把草稿标志落掉（不再被新建覆盖）。可以反复点：改了值再点就是刷新这条试验的记录。
        /// 只写这条试验自己的 info.json，不碰 IniSetting.ini。
        /// </summary>
        public bool SaveInfo(TestRunModel? run)
        {
            if (run is null || run.State != RunState.New) return false;
            run.Basic = SnapshotBasic();
            run.Cond = IniService.SnapshotConditions(_cond);
            run.Sample = CleanSample(_basic.SampleName);
            if (run.Draft)
            {
                run.Draft = false;
                run.ArchivedAt = Now();
            }
            run.Log.Add("手动存档（未开始）");
            TryPersist(run);
            Changed?.Invoke();
            _status.AppendLog($"试验 {run.RunId} 已存档（基本信息 + 边界条件）");
            return true;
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

        private void OnRawRow(SampleRowModel row)
        {
            if (_rawPath.Length == 0) return;
            try
            {
                var name = string.IsNullOrEmpty(row.Segment) ? "未分段" : row.Segment;
                RawSeg seg;
                if (name != _rawOpenName || _rawSegs.Count == 0)
                {
                    // 换段：同名段再来一次（流程第二轮的温度段 / 热流段）就叫「回××段」，各占一块；
                    // 落盘后就是 温度段 / 热流段 / 样品段 / 回热流段 / 回温度段 五块，互不混。
                    var label = name;
                    foreach (var s in _rawSegs)
                        if (s.Name == label) { label = "回" + name; break; }
                    seg = new RawSeg { Name = label };
                    _rawSegs.Add(seg);
                    _rawOpenName = name;
                }
                else seg = _rawSegs[^1];

                if (seg.From.Length == 0) seg.From = row.Time;
                seg.To = row.Time;
                seg.Data.Add(new RawLine(row));
                _rowCount++;

                var now = Environment.TickCount64;
                if (now - _rawLastFlush >= RawFlushMs)
                {
                    _rawLastFlush = now;
                    FlushRaw();
                }
            }
            catch (Exception ex)
            {
                _status.AppendLog("过程数据写入失败：" + ex.Message);
                CloseWriter();
            }
        }

        private void OpenRawWriter(TestRunModel run)
        {
            CloseWriter();
            Directory.CreateDirectory(RunDir(run.RunId));
            _rawPath = RawPath(run.RunId);
            _rawSegs.Clear();
            _rawOpenName = "";
            _rowCount = 0;
            _rawLastFlush = Environment.TickCount64;
            // 新一轮：先落一份空骨架，外面打开就看到文件结构（段名后补）。
            FlushRaw();
            run.Data = new RunDataInfo { Format = "json", File = "raw.json", Rows = 0 };
        }

        /// <summary>把内存里的分段过程数据整份写成 raw.json（先写 .tmp 再改名，断电不留半截）。</summary>
        private void FlushRaw()
        {
            if (_rawPath.Length == 0) return;
            try
            {
                var doc = new RawDoc { RunId = Path.GetFileName(Path.GetDirectoryName(_rawPath)) ?? "" };
                foreach (var s in _rawSegs)
                    doc.Segments.Add(new RawSegDoc { Name = s.Name, From = s.From, To = s.To, Data = s.Data });
                var tmp = _rawPath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(doc, RawJsonOpts), new UTF8Encoding(false));
                File.Move(tmp, _rawPath, true);
            }
            catch (Exception ex)
            {
                _status.AppendLog("过程数据落盘失败：" + ex.Message);
            }
        }

        private void CloseWriter()
        {
            FlushRaw();
            _rawPath = "";
            _rawSegs.Clear();
            _rawOpenName = "";
            // _rowCount 故意不清：CloseRun 还要拿它写 data.rows（下一次 OpenRawWriter 才归零）。
        }

        /// <summary>把一条运行中/异常的试验收口：关数据文件、算时长、落盘、广播。</summary>
        private void CloseRun(TestRunModel run, string state, string logLine)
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

        private void TryPersist(TestRunModel run)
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
            var b = _basic;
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
                // 原“防火时间”已并入样品段时长：SCANSHUC40 = ConditionsModel.SampleSeconds（秒）。
                ["SCANSHUC40"] = _cond.SampleSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["SCANSHUC41"] = (b.Operator ?? "").Trim()
            };
        }

        private static string CleanSample(string? sample)
            => string.IsNullOrWhiteSpace(sample) ? "未填样品名称" : sample.Trim();

        private static string Now() => DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz");

        private static DateTimeOffset Parse(string s)
            => DateTimeOffset.TryParse(s, out var at) ? at : DateTimeOffset.Now;

        public static string RunDir(string runId) => Path.Combine(RunsDir, runId);
        public static string RawPath(string runId) => Path.Combine(RunDir(runId), "raw.json");
        public static string JsonPath(string runId) => Path.Combine(RunDir(runId), "run.json");

        /// <summary>
        /// 把某条实例的过程数据按段读回内存（结果页 / 导出 / 曲线用）。只读、不驱动引擎。
        /// 文件是 { "segments": [ { "name": "温度段", "data": [...] }, ... ] }，段与段之间不混。
        /// </summary>
        public List<RawSegment> ReadRawSegments(string runId)
        {
            var list = new List<RawSegment>();
            var path = RawPath(runId);
            if (!File.Exists(path)) return ReadLegacyRaw(runId);
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var doc = JsonDocument.Parse(fs);
                if (!doc.RootElement.TryGetProperty("segments", out var segs) || segs.ValueKind != JsonValueKind.Array)
                    return list;
                foreach (var s in segs.EnumerateArray())
                {
                    var seg = new RawSegment
                    {
                        Name = s.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? (n.GetString() ?? "") : "",
                        From = s.TryGetProperty("from", out var f) && f.ValueKind == JsonValueKind.String ? (f.GetString() ?? "") : "",
                        To = s.TryGetProperty("to", out var t2) && t2.ValueKind == JsonValueKind.String ? (t2.GetString() ?? "") : ""
                    };
                    if (s.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                        foreach (var r in data.EnumerateArray())
                        {
                            var row = ToRow(r);
                            row.Segment = seg.Name;
                            seg.Data.Add(row);
                        }
                    list.Add(seg);
                }
            }
            catch (Exception ex)
            {
                _status.AppendLog($"读取过程数据失败（{runId}）：{ex.Message}");
            }
            return list;
        }

        /// <summary>
        /// 旧格式回读：2026-12-25 以前的实例只有 raw.jsonl（一秒一行、不分段）。
        /// 整份当成一段「旧数据」返回，只为把历史实例的原始数据显示出来，新实例一律走 raw.json。
        /// </summary>
        private List<RawSegment> ReadLegacyRaw(string runId)
        {
            var list = new List<RawSegment>();
            var old = Path.Combine(RunDir(runId), "raw.jsonl");
            if (!File.Exists(old)) return list;
            var seg = new RawSegment { Name = "旧数据（raw.jsonl，未分段）" };
            try
            {
                foreach (var line in File.ReadLines(old))
                {
                    if (line.Length == 0) continue;
                    try
                    {
                        using var d = JsonDocument.Parse(line);
                        var row = ToRow(d.RootElement);
                        row.Segment = seg.Name;
                        if (seg.From.Length == 0) seg.From = row.Time;
                        seg.To = row.Time;
                        seg.Data.Add(row);
                    }
                    catch { /* 单行坏了跳过，不连累整份 */ }
                }
            }
            catch (Exception ex)
            {
                _status.AppendLog($"读取旧过程数据失败（{runId}）：{ex.Message}");
                return list;
            }
            if (seg.Rows > 0) list.Add(seg);
            return list;
        }

        private static SampleRowModel ToRow(JsonElement r)
        {
            var row = new SampleRowModel();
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
            return row;
        }

        private static double Num(JsonElement parent, string name)
            => parent.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;

        // ==================== raw.json ====================

        /// <summary>内存里攒着的“一段”（落盘时才切成 RawSegDoc）。</summary>
        private sealed class RawSeg
        {
            public string Name = "";
            public string From = "";
            public string To = "";
            public readonly List<RawLine> Data = new();
        }

        /// <summary>raw.json 里的一段：name 段名 / from · to 首末时刻 / data 行数组。</summary>
        private sealed class RawSegDoc
        {
            [JsonPropertyName("name")] public string Name { get; set; } = "";
            [JsonPropertyName("from")] public string From { get; set; } = "";
            [JsonPropertyName("to")] public string To { get; set; } = "";
            [JsonPropertyName("data")] public List<RawLine> Data { get; set; } = new();
        }

        /// <summary>raw.json 整份：{ runId, segments: [ 段... ] }。</summary>
        private sealed class RawDoc
        {
            [JsonPropertyName("runId")] public string RunId { get; set; } = "";
            [JsonPropertyName("segments")] public List<RawSegDoc> Segments { get; set; } = new();
        }

        private static readonly JsonSerializerOptions RawJsonOpts = new()
        {
            WriteIndented = false,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        /// <summary>读回来的一段（结果页按段展示 / 曲线只取样品段）。</summary>
        public sealed class RawSegment
        {
            public string Name { get; set; } = "";
            public string From { get; set; } = "";
            public string To { get; set; } = "";
            public List<SampleRowModel> Data { get; } = new();
            public int Rows => Data.Count;

            /// <summary>结果页原始数据区的段标题：`样品段 360 行（14:31:02 ~ 14:37:02）`。</summary>
            public string Caption => From.Length == 0
                ? $"{Name} {Rows} 行"
                : $"{Name} {Rows} 行（{From} ~ {To}）";
        }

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

            public RawLine(SampleRowModel r)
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
