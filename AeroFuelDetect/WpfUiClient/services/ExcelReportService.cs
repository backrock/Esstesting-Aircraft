using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using WpfAppUI.Model;

namespace WpfAppUI.Services
{
    /// <summary>
    /// 进程内直接写 Excel（不再起 pwsh 进程跑 make_report.ps1）。
    ///
    /// 为什么这么改：现场一次“停止”要出两份产物，原来两趟各起一个 PowerShell + 一个隐藏 Excel，
    /// 光进程/COM 启动就一两秒，且逐格跨进程写很慢。实测本机：起 Excel 0.6 s、开模板 0.11 s、
    /// 另存 0.24 s —— 也就是说只要进程内复用同一个 Excel 实例、数据整块写进去，一份报告约 1 秒。
    ///
    /// 线程模型：Excel COM 必须在 STA 线程里调，所以这里起一个专用 STA 线程 + 队列，
    /// 所有 COM 调用都排进这个线程串行执行，UI 线程只等结果。
    ///
    /// 口径与 make_report.ps1 完全一致（逐格对位、同一组数值、同一套删行/图表修正），
    /// ps1 保留不动，作为命令行工具和兜底：本类抛异常时 ReportService 会回落到 ps1。
    /// </summary>
    public sealed class ExcelReportService : IDisposable
    {
        private static readonly object Gate = new();
        private static ExcelReportService? _instance;

        /// <summary>全局单例：整个程序复用同一个隐藏 Excel 实例。</summary>
        public static ExcelReportService Instance
        {
            get
            {
                if (_instance != null) return _instance;
                lock (Gate) return _instance ??= new ExcelReportService();
            }
        }

        private readonly ManualResetEventSlim _ready = new(false);
        private readonly Thread _thread;
        private System.Windows.Threading.Dispatcher? _disp;   // 只在 _thread 上创建
        private dynamic? _app;          // 只在 _thread 上创建/使用/释放

        private ExcelReportService()
        {
            _thread = new Thread(Loop)
            {
                IsBackground = true,
                Name = "ExcelReport"
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }

        // 用 Dispatcher 而不是普通队列：Dispatcher.Run() 会泵 Windows 消息，
        // 隐藏的 Excel 在内部弹框（重算进度、链接更新之类）时有地方可以回调；
        // 之前纯队列不泵消息，Excel 攒到一定程度对 Automation 直接回 0x800A03EC
        //（“不能取得类 Workbooks 的 Add 属性”）。
        private void Loop()
        {
            _disp = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            _ready.Set();
            try
            {
                System.Windows.Threading.Dispatcher.Run();
            }
            catch (Exception ex) { LogSafe("Excel 线程退出异常：" + ex.Message); }
            finally
            {
                ReleaseApp();
            }
        }

        private dynamic App()
        {
            if (_app != null) return _app;
            var t = Type.GetTypeFromProgID("Excel.Application")
                    ?? throw new InvalidOperationException("这台机器上没有装 Excel（ProgID Excel.Application 取不到）。");
            dynamic app = Activator.CreateInstance(t)!;
            // 每项都单独 try：老版本 Excel 某些属性不存在，不能因此让整个实例创建失败
            try { app.Visible = false; } catch { }
            try { app.DisplayAlerts = false; } catch { }
            try { app.ScreenUpdating = false; } catch { }
            try { app.EnableEvents = false; } catch { }
            try { app.AskToUpdateLinks = false; } catch { }
            _app = app;
            return _app;
        }

        private void ReleaseApp()
        {
            if (_app is null) return;
            try { _app.Quit(); } catch { }
            try { Marshal.FinalReleaseComObject(_app); } catch { }
            _app = null;
        }

        /// <summary>丢掉当前 Excel 实例重建（上一实例里可能挂了看不见的对话框或半开工作簿）。</summary>
        private void RecreateApp()
        {
            ReleaseApp();
            try { App(); } catch (Exception ex) { LogSafe("重建 Excel 实例失败：" + ex.Message); }
        }

        /// <summary>新建工作簿：失败说明实例状态坏了，换一个新 Excel 再试一次。</summary>
        private dynamic NewWorkbook()
        {
            try
            {
                return App().Workbooks.Add();
            }
            catch (COMException ex)
            {
                LogSafe("新建工作簿失败，重建 Excel 实例后重试：" + ex.Message);
                RecreateApp();
                return App().Workbooks.Add();
            }
        }

        /// <summary>
        /// 打开工作簿（模板）：先复制到 %TEMP% 下的本地副本再打开，模板本身永远不动。
        /// 模板就放在程序/源码目录（Assets\Legacy），直接 Open 遇到“文件被占用 / 受保护视图 / 共享锁”
        /// 会抛 COMException 0x800A03EC（不能取得类 Workbooks 的 Open 属性，2026-12-30 现场遇到），
        /// 换成本地副本就没有这些来源。打开失败仍旧换一个新 Excel 实例重试一次。
        /// </summary>
        private dynamic OpenWorkbook(string path, bool readOnly)
        {
            var copy = TempTemplateCopy(path);
            try
            {
                return App().Workbooks.Open(copy, 0, readOnly);
            }
            catch (COMException ex)
            {
                LogSafe("打开工作簿失败，重建 Excel 实例后重试：" + ex.Message + "  " + copy);
                RecreateApp();
                return App().Workbooks.Open(copy, 0, readOnly);
            }
        }

        /// <summary>
        /// 把模板复制成 %TEMP%\AeroFuelDetect_report\ 下的本地副本：同一进程内文件名固定（进程号区分），
        /// 第一份报告关掉工作簿后下一份直接覆盖；万一那份还被挂住就再退到带时间戳的新文件名。
        /// 都失败才退回原路径（跟改之前一样）。
        /// </summary>
        private static string TempTemplateCopy(string path)
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "AeroFuelDetect_report");
            try
            {
                Directory.CreateDirectory(tempDir);
                var fixedCopy = Path.Combine(tempDir, "tpl_" + Environment.ProcessId + "_" + Path.GetFileName(path));
                File.Copy(path, fixedCopy, true);
                return fixedCopy;
            }
            catch (Exception ex)
            {
                LogSafe("复制模板到临时目录失败：" + ex.Message);
                try
                {
                    var stampCopy = Path.Combine(tempDir, "tpl_" + DateTime.Now.ToString("HHmmssfff", CultureInfo.InvariantCulture)
                        + "_" + Path.GetFileName(path));
                    File.Copy(path, stampCopy, false);
                    return stampCopy;
                }
                catch
                {
                    return path;
                }
            }
        }

        /// <summary>关掉工作簿并立刻放掉 COM 引用，别把簿子挂在实例上（挂多了 Excel 会不认 Automation）。</summary>
        private void CloseWorkbook(ref dynamic? wb)
        {
            if (wb is null) return;
            try { wb.Close(false); } catch { }
            try { Marshal.FinalReleaseComObject((object)wb); } catch { }
            wb = null;
        }

        /// <summary>把一段 COM 操作排到 Excel 线程执行，UI/后台线程拿 Task 等结果。</summary>
        private Task<T> ExecuteAsync<T>(Func<T> body)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ready.Wait();
            var disp = _disp ?? throw new InvalidOperationException("Excel 线程没有起来。");
            disp.InvokeAsync(() =>
            {
                try { tcs.SetResult(body()); }
                catch (Exception ex) { tcs.SetException(ex); }
            });
            return tcs.Task;
        }

        /// <summary>程序退出时调用：只清理“已经建过”的实例，没出过报告就不去构造它。</summary>
        public static void Shutdown()
        {
            var inst = _instance;
            if (inst is null) return;
            try { inst.Dispose(); } catch { }
            _instance = null;
        }

        public void Dispose()
        {
            // 停 Dispatcher 会让 Loop 的 finally 走 ReleaseApp（Quit + 释放 COM）
            try
            {
                if (_ready.Wait(3000) && _disp is not null)
                    _disp.InvokeShutdown();
            }
            catch { }
            if (!_thread.Join(3000))
            {
                try { _thread.Interrupt(); } catch { }
            }
        }

        // ------------------------------------------------------------------
        // 1) 简表（RYDATA）：样品数据 17 列 / 热电偶 7 列 + 平均值 / 热流 8 列
        //    对应 make_report.ps1 的 $Mode -eq 'data'/'thermo'/'heat' 分支。
        // ------------------------------------------------------------------
        public Task<(bool Ok, string Error)> WriteSimpleTableAsync(IReadOnlyList<SampleRowModel> rows, string mode, string outPath)
        {
            // 只取本页对应的列，顺序与 ps1 的 $fields 完全一致。
            (string Head, Func<SampleRowModel, double> Get)[] fields = mode switch
            {
                "thermo" => new (string, Func<SampleRowModel, double>)[]
                {
                    ("1#热电偶，℃", r => r.T1), ("2#热电偶，℃", r => r.T2), ("3#热电偶，℃", r => r.T3),
                    ("4#热电偶，℃", r => r.T4), ("5#热电偶，℃", r => r.T5), ("6#热电偶，℃", r => r.T6),
                    ("7#热电偶，℃", r => r.T7),
                },
                "heat" => new (string, Func<SampleRowModel, double>)[]
                {
                    ("进口水温，℃", r => r.WaterIn), ("出口水温，℃", r => r.WaterOut),
                    ("水流量，L/min", r => r.WaterRate), ("热流速率，W", r => r.HeatRate),
                    ("热通量，kW/m2", r => r.HeatFlux), ("流体压力，kPa", r => r.PressureKpa),
                    ("流体温度，℃", r => r.FluidTemp), ("流体流量，L/min", r => r.Flow),
                },
                _ => new (string, Func<SampleRowModel, double>)[]
                {
                    ("1#热电偶，℃", r => r.T1), ("2#热电偶，℃", r => r.T2), ("3#热电偶，℃", r => r.T3),
                    ("4#热电偶，℃", r => r.T4), ("5#热电偶，℃", r => r.T5), ("6#热电偶，℃", r => r.T6),
                    ("7#热电偶，℃", r => r.T7),
                    ("进口水温，℃", r => r.WaterIn), ("出口水温，℃", r => r.WaterOut),
                    ("水流量，L/min", r => r.WaterRate), ("热流速率，W", r => r.HeatRate),
                    ("热通量，kW/m2", r => r.HeatFlux), ("流体压力，kPa", r => r.PressureKpa),
                    ("流体温度，℃", r => r.FluidTemp), ("流体流量，L/min", r => r.Flow),
                }
            };

            var sheetName = mode switch { "thermo" => "热电偶校准", "heat" => "热流校准", _ => "试验数据" };
            var isThermo = mode == "thermo";

            return ExecuteAsync(() =>
            {
                dynamic? wb = null;
                try
                {
                    wb = NewWorkbook();
                    dynamic ws = wb.Worksheets.Item(1);
                    ws.Name = sheetName;

                    ws.Cells.Item(1, 1).Value2 = "时间";
                    for (int c = 0; c < fields.Length; c++) ws.Cells.Item(1, c + 2).Value2 = fields[c].Head;
                    if (isThermo) ws.Cells.Item(1, fields.Length + 2).Value2 = "热电偶平均值，℃";

                    ws.Rows.Item(1).Font.Bold = true;
                    // 时间列按文本写，否则 Excel 会把它当成日期序列号
                    ws.Columns.Item(1).NumberFormat = "@";

                    // 数据整块一次写：n 行 × 列数，不再逐格。
                    // 列 = 时间 1 + fields +（热电偶校准多一列“平均值”）。
                    // 时间列给字符串，数值列给 double；空值给 null（Excel 里就是空）。
                    int cols = fields.Length + 1 + (isThermo ? 1 : 0);
                    var block = new object?[rows.Count, cols];
                    for (int i = 0; i < rows.Count; i++)
                    {
                        var r = rows[i];
                        block[i, 0] = Stamp(r);
                        for (int c = 0; c < fields.Length; c++)
                        {
                            var v = fields[c].Get(r);
                            // 数据表数值一律 2 位小数（口径：小数一般只保留两位）
                            block[i, c + 1] = double.IsFinite(v) ? Math.Round(v, 2) : null;
                        }
                        if (isThermo)
                        {
                            // 热电偶平均值 = (T2+..+T6)/5（ps1 里的 thermo 口径）
                            var sum = 0.0; var cnt = 0;
                            foreach (var v in new[] { r.T2, r.T3, r.T4, r.T5, r.T6 })
                                if (double.IsFinite(v)) { sum += v; cnt++; }
                            block[i, cols - 1] = cnt > 0 ? Math.Round(sum / cnt, 2) : null;
                        }
                    }
                    if (rows.Count > 0)
                    {
                        dynamic start = ws.Cells.Item(2, 1);
                        dynamic range = ws.Range(start, ws.Cells.Item(rows.Count + 1, cols));
                        range.Value2 = block;
                    }
                    ws.Columns.AutoFit();

                    var dir = Path.GetDirectoryName(outPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    if (File.Exists(outPath)) File.Delete(outPath);
                    wb.SaveAs(outPath, 51);
                    CloseWorkbook(ref wb);
                    return (true, "");
                }
                catch (Exception ex)
                {
                    CloseWorkbook(ref wb);
                    LogSafe("写数据表失败：" + ex);
                    return (false, ex.ToString());
                }
            });
        }

        // ------------------------------------------------------------------
        // 2) 检测报告（套 Assets\Legacy\检测报告.xlsx 模板）：
        //    sample = 前段 + 后段两套（试验前 / 试验后校准）
        //    cal    = 热电偶校准，只填前段那组
        //    对应 make_report.ps1 末尾的 $cells 表 + 原始数据整块 + 删多余行 + 图表修正。
        // ------------------------------------------------------------------
        public Task<(bool Ok, string Error)> WriteTemplateReportAsync(
            IReadOnlyList<SampleRowModel> rows, string templatePath, string outPath, string mode,
            IReadOnlyDictionary<string, string> basicMap, IReadOnlyDictionary<string, string> testMap,
            RunResults? results, string iniPath,
            IReadOnlyList<SampleRowModel>? fullRows = null)
        {
            return ExecuteAsync(() =>
            {
                dynamic? wb = null;
                try
                {
                    int n = rows.Count;
                    // 热流校准也套这份模板：版式、字体、边框、图表全跟样品/热电偶一致，
                    // 只是热电偶两块隐藏、测点表换成 8 项水量物理量、两张图换成水温 + 热流速率。
                    bool isHeat = mode == "heatreport";
                    // ---- 样品检测报告的三段数据（用户 2026-12-30 口径）----
                    //   温度段：7 路热电偶，固定只取「燃烧满 120 秒之后」的行（这一段只有热电偶，没有别的量）；
                    //   热流段：热流速率 / 热通量，曲线取整段，均值取「燃烧满 120 秒之后」的行；
                    //   样品段：进/出水温度、流体压力、流量（本段没有热电偶测点，只有这三类量）；
                    //   回热流段 / 回温度段只写进实例 raw.json 存档，报告一个数都不用（用户 2026-12-30 口径）。
                    var minReportSeconds = SegmentService.MinReportSeconds;
                    // 传进来的是那一份全过程行（FlowTableModel.RawRows / 实例 raw.json），
                    // 分段表、各段均值、曲线全从这份取。段均值都是遍历时临时算的，不常驻。
                    var allRows = fullRows ?? Array.Empty<SampleRowModel>();
                    var runRows = allRows.ToList();
                    List<SampleRowModel> RowsOfSegment(string segmentName) =>
                        runRows.Where(row => row.Segment == segmentName).ToList();
                    // 预热段：试验一开始就按秒记录的那一段，读数是常温（燃烧还没起来）。
                    // 它只做两件事：分段数据页最上面那一块、以及「试验后校准数据」的常温取值。
                    var preheatRows = RowsOfSegment("预热");
                    var tempSegmentRows = RowsOfSegment("温度段");
                    // 温度段的平均值另取「燃烧满 120 秒之后」的行：不足 120 秒就是空集，平均值留空；
                    // 曲线与分段数据页照用整段（有数据就画、就写，用户 2026-12-30 口径）。
                    var tempAverageRows = RowsAfterMinSeconds(tempSegmentRows, minReportSeconds);
                    var heatSegmentRows = RowsOfSegment("热流段");
                    var sampleSegmentRows = RowsOfSegment("样品段");
                    var hasStageReport = !isHeat && mode == "sample" && runRows.Count > 0;
                    // 校准报告（热电偶 / 热流）的「原始数据」页和两张图都从“点击开始”那一秒记起
                    // （用户 2026-12-31 口径），所以这两块吃的是传进来的全过程行；
                    // 表格里的均值仍按满 120 秒之后的报告行算，两者行源分开，互不影响。
                    var tableRows = !hasStageReport && runRows.Count > 0 ? runRows : rows;
                    int dataRowCount = tableRows.Count;
                    // 段均值：CSV 里没有“阶段”列，全部走前后 20% 窗口
                    // 注意取整口径：ps1 是 [int]($n*0.2)，PowerShell 的 [int] 是“四舍五入”不是截断
                    // （283 行 → 56.6 → 57），这里必须一样，否则前/后段均值会差 0.1 左右。
                    int seg = (int)Math.Round(n * 0.2, MidpointRounding.ToEven);
                    if (seg < 3) seg = 3;
                    if (seg * 2 > n) seg = (int)Math.Round(n / 2.0, MidpointRounding.ToEven);
                    if (seg < 1) seg = 1;

                    double Avg(Func<SampleRowModel, double> sel, int from, int to)
                    {
                        double sum = 0; int cnt = 0;
                        for (int i = from; i <= to && i < n; i++)
                        {
                            if (i < 0) continue;
                            var v = sel(rows[i]);
                            if (double.IsFinite(v)) { sum += v; cnt++; }
                        }
                        return cnt == 0 ? 0.0 : sum / cnt;
                    }

                    double PreAvg(Func<SampleRowModel, double> sel) => Avg(sel, 0, seg - 1);

                    var ini = IniValues(iniPath);
                    string IniOr(string key, string dflt) =>
                        ini.TryGetValue(key, out var s) && s.Length > 0 ? s : dflt;
                    string BasicOr(string key, string dflt) =>
                        basicMap.TryGetValue(key, out var s) ? (s ?? "").Trim() : IniOr(key, dflt);
                    string TiOr(string key) => testMap.TryGetValue(key, out var s) ? (s ?? "").Trim() : "";

                    double fireSec = 300.0;
                    double.TryParse(BasicOr("SCANSHUC40", IniOr("SCANSHUC40", "300")), NumberStyles.Float,
                                    CultureInfo.InvariantCulture, out fireSec);

                    // 样品/热电偶报告「实验前」那两格进/出水温度：取报告行前 20% 窗口（模板口径）。
                    // 试验后那一块按口径留空（回段数据丢弃），这里不再算后段窗口。
                    double preIn = PreAvg(r => r.WaterIn), preOut = PreAvg(r => r.WaterOut);

                    // 热流校准用全程均值（0 当假值，不参与平均）：进/出水温度和热流速率写进同一批格子。
                    double allIn = 0, allOut = 0; int cIn = 0, cOut = 0;
                    for (int i = 0; i < n; i++)
                    {
                        var vi = rows[i].WaterIn;
                        if (double.IsFinite(vi) && vi != 0) { allIn += vi; cIn++; }
                        var vo = rows[i].WaterOut;
                        if (double.IsFinite(vo) && vo != 0) { allOut += vo; cOut++; }
                    }
                    double heatIn = cIn > 0 ? allIn / cIn : double.NaN;
                    double heatOut = cOut > 0 ? allOut / cOut : double.NaN;

                    // 热流速率：直接取每秒那一行里已经按真实物理量算好的 HeatRate
                    // （Q = ρ·C·V̇·ΔT ≈ 69.745 × 真实水流量 × ΔT，见 Interop\HeatCalcService.cs），
                    // 不再用固定热容系数 227 乘温差（2026-12-28 起彻底去掉 SCANSHUC18）。
                    // 0 当假值（没流动 / 没温差那一拍），不参与平均；窗口里一个有效值都没有就返回 NaN，格子留空。
                    double MeanHeatRate(int from, int to)
                    {
                        double sum = 0; int cnt = 0;
                        for (int i = from; i <= to && i < n; i++)
                        {
                            var v = rows[i].HeatRate;
                            if (double.IsFinite(v) && v != 0) { sum += v; cnt++; }
                        }
                        return cnt == 0 ? double.NaN : sum / cnt;
                    }

                    // ---- 报告页单元格对位（与 ps1 的 $cells 一字不差）----
                    var cells = new Dictionary<string, object?>();
                    // 校准报告（热电偶 / 热流）跟样品无关（用户 2026-12-24 口径）：
                    //   标题不再叫「防火试验测试报告」，A1 改成本次报告类型；
                    //   样品名称一栏（A2 标签 + B2 值）整块清空，不显示任何样品名。
                    // 样品测试报告照旧：A1 保留模板原文，B2 写样品名称。
                    bool isCalRpt = mode == "cal";
                    if (isCalRpt || isHeat)
                    {
                        cells["A1"] = isHeat ? "热流校准报告" : "热电偶校准报告";
                        cells["A2"] = "";
                        cells["B2"] = "";
                    }
                    else
                    {
                        cells["B2"] = BasicOr("SCANSHUC1", "");       // 样品名称
                    }
                    cells["G2"] = BasicOr("SCANSHUC2", "");       // 检测依据
                    // 燃烧时长（分钟）：取末行的测试秒数
                    cells["I2"] = n > 0
                        ? Math.Floor(rows[n - 1].TestSeconds / 60.0).ToString(CultureInfo.InvariantCulture)
                        : "0";
                    cells["B3"] = BasicOr("SCANSHUC3", "");       // 规格型号
                    cells["G3"] = BasicOr("SCANSHUC4", "");       // 环境温度
                    cells["I3"] = BasicOr("SCANSHUC5", "");       // 环境湿度
                    cells["B4"] = BasicOr("SCANSHUC6", "");       // 设备编号
                    cells["G4"] = BasicOr("SCANSHUC7", "");       // 燃油类型
                    cells["I4"] = Math.Round(fireSec / 60.0, 1).ToString("F1", CultureInfo.InvariantCulture);
                    cells["B5"] = BasicOr("SCANSHUC8", "");       // 报告编号
                    cells["G5"] = BasicOr("SCANSHUC9", "");       // 检测日期

                    cells["B7"] = "水平";
                    cells["G7"] = TiOr("SCANSHUC21");             // 气流速度
                    cells["B8"] = TiOr("SCANSHUC23");             // 振动频率
                    cells["E8"] = TiOr("SCANSHUC24");             // 振幅
                    cells["G8"] = TiOr("SCANSHUC25");             // 加速度
                    cells["B9"] = TiOr("SCANSHUC22");             // 管道内径
                    cells["E9"] = TiOr("SCANSHUC26");             // 流体压力
                    cells["G9"] = TiOr("SCANSHUC27");             // 流体流量
                    cells["I9"] = TiOr("SCANSHUC28");             // 流体温度
                    cells["B10"] = TiOr("SCANSHUC29");            // 水流速率
                    if (isHeat)
                    {
                        // 热流校准：进/出水温度与热流速率按全程均值写，温度、热流速率统一两位小数
                        if (double.IsFinite(heatIn)) cells["E10"] = heatIn.ToString("F2", CultureInfo.InvariantCulture);
                        if (double.IsFinite(heatOut)) cells["G10"] = heatOut.ToString("F2", CultureInfo.InvariantCulture);
                        var rateAll = MeanHeatRate(0, n - 1);
                        if (double.IsFinite(rateAll))
                            cells["D11"] = rateAll.ToString("F2", CultureInfo.InvariantCulture);
                        cells["G11"] = 0;
                    }
                    else
                    {
                        cells["E10"] = preIn.ToString("F2", CultureInfo.InvariantCulture);
                        cells["G10"] = preOut.ToString("F2", CultureInfo.InvariantCulture);
                        // 实验前热流速率：样品检测报告直接取 run.json 里存的那份结论值（热流段满 120 秒后的均值），
                        // 不再从行里二次计算（用户 2026-12-31 口径：小数据都存 json，别重算）；
                        // 热电偶校准报告没有分段，仍按老口径取报告行前 20% 窗口的逐秒热流速率均值。
                        var heatRatePre = mode == "sample"
                            ? (results?.HeatRatePre ?? double.NaN)
                            : MeanHeatRate(0, seg - 1);
                        cells["D11"] = double.IsFinite(heatRatePre) ? heatRatePre.ToString("F2", CultureInfo.InvariantCulture) : "";
                        cells["G11"] = 0;
                    }

                    // 热流校准没有热电偶，两块热电偶表整块隐藏（下面的 12~15、16~20 行），这里不填数
                    var preCells = new[] { "B14", "D14", "E14", "F14", "G14", "H14", "I14" };
                    if (!isHeat)
                    {
                        // 「实验前校准数据」的七路平均只认温度段那组（界面冻结的 T1..T7）：
                        // 温度段燃烧满 120 秒才算这组数，不足 120 秒没有值——整块写字面空串。
                        // 数值取 run.json 存的那份定版均值（results.ThermoAverage），报告不重算。
                        for (int i = 0; i < 7; i++) cells[preCells[i]] = "";
                        cells["F15"] = "";
                        if (results?.ThermoAverage is { Length: 7 } tcAverages && tcAverages.Any(value => Math.Abs(value) > 1e-9))
                        {
                            for (int i = 0; i < 7; i++)
                                cells[preCells[i]] = tcAverages[i].ToString("F2", CultureInfo.InvariantCulture);
                            var five = (tcAverages[1] + tcAverages[2] + tcAverages[3] + tcAverages[4] + tcAverages[5]) / 5.0;
                            cells["F15"] = five.ToString("F2", CultureInfo.InvariantCulture);
                        }
                    }

                    // 「试验后校准数据」：填常温值（用户 2026-12-30 口径：常温只取预热段，不从任何试验段取）。
                    // 常温是跑的时候从预热段开头 3 行定下来的，存在 run.json 的 results 里，报告直接取用。
                    //   D16 = 预热段的平均热流速率，G16 = 预热段的平均热通量
                    //   B19~I19 = 预热段的七路热电偶平均（常温），F20 = 其中 2#~6# 五个的平均
                    if (mode != "cal" && !isHeat)
                    {
                        cells["D16"] = results?.AmbientHeatRate is { } postHeatRate && double.IsFinite(postHeatRate)
                            ? postHeatRate.ToString("F2", CultureInfo.InvariantCulture) : "";

                        cells["G16"] = results?.AmbientHeatFlux is { } postHeatFlux && double.IsFinite(postHeatFlux)
                            ? postHeatFlux.ToString("F2", CultureInfo.InvariantCulture) : "";

                        var postCells = new[] { "B19", "D19", "E19", "F19", "G19", "H19", "I19" };
                        var postThermoValues = new double[7];
                        var ambientThermo = results?.AmbientThermo;
                        for (int channel = 0; channel < 7; channel++)
                        {
                            postThermoValues[channel] = ambientThermo is { Length: 7 } ? ambientThermo[channel] : double.NaN;
                            cells[postCells[channel]] = double.IsFinite(postThermoValues[channel])
                                ? postThermoValues[channel].ToString("F2", CultureInfo.InvariantCulture) : "";
                        }

                        // 内部五个热电偶 = 2#~6#，五个都在有效值时才出平均，否则留空
                        var fiveInRange = postThermoValues.Skip(1).Take(5).All(value => double.IsFinite(value));
                        cells["F20"] = fiveInRange
                            ? (postThermoValues.Skip(1).Take(5).Average()).ToString("F2", CultureInfo.InvariantCulture)
                            : "";
                    }

                    // ---- 原始数据页：17 列整块一次写（与 CSV 同样的字符串口径）----
                    // 样品检测报告不再有这一页（用户 2026-12-30 口径）：全部数据都在「全量数据」页，
                    // 这一页那份 17 列重复一遍没人看，报告生成时就把它删掉；校准报告仍照旧保留。
                    object[,]? block = null;
                    if (!hasStageReport)
                    {
                        var rawBlock = new object[Math.Max(dataRowCount, 1), 17];
                        for (int i = 0; i < dataRowCount; i++)
                        {
                            var r = tableRows[i];
                            rawBlock[i, 0] = r.Date ?? "";
                            rawBlock[i, 1] = string.IsNullOrWhiteSpace(r.Time)
                                ? r.TestSeconds.ToString(CultureInfo.InvariantCulture)
                                : r.Time;
                            // 样品段没有热电偶（用户 2026-12-30 口径）：检测报告的原始数据页写的就是样品段行，
                            // C~I 七列留空，别把环境常温当热电偶写进去；热流校准同样没有热电偶；
                            // 只有热电偶校准报告（温度段行）才写这七列。列头仍是模板的 1#~7#，版式不变。
                            bool hideThermocoupleColumns = isHeat || mode == "sample" || r.Segment == "样品段";
                            rawBlock[i, 2] = hideThermocoupleColumns ? "" : Num(r.T1); rawBlock[i, 3] = hideThermocoupleColumns ? "" : Num(r.T2);
                            rawBlock[i, 4] = hideThermocoupleColumns ? "" : Num(r.T3);
                            rawBlock[i, 5] = hideThermocoupleColumns ? "" : Num(r.T4); rawBlock[i, 6] = hideThermocoupleColumns ? "" : Num(r.T5);
                            rawBlock[i, 7] = hideThermocoupleColumns ? "" : Num(r.T6);
                            rawBlock[i, 8] = hideThermocoupleColumns ? "" : Num(r.T7); rawBlock[i, 9] = Num(r.WaterIn); rawBlock[i, 10] = Num(r.WaterOut);
                            rawBlock[i, 11] = Num(r.WaterRate); rawBlock[i, 12] = Num(r.HeatRate);
                            rawBlock[i, 13] = Num(r.HeatFlux); rawBlock[i, 14] = Num(r.PressureKpa);
                            rawBlock[i, 15] = Num(r.FluidTemp); rawBlock[i, 16] = Num(r.Flow);
                        }

                        // 空值按前后有效值线性插值补齐：报告曲线遇到空单元格会断线，抽掉一拍就看着断成几段，
                        // 这里把 C~Q 数值列的空点填上（首尾借用最近的有效值，整列都空的列保持空、不造数）。
                        FillBlanksByInterpolation(rawBlock);
                        block = rawBlock;
                    }

                    wb = OpenWorkbook(templatePath, true);
                    dynamic? wsData = null;
                    if (hasStageReport)
                    {
                        // 样品检测报告只留「试验报告 / 全量数据 / 分段曲线」三页（用户 2026-12-30 口径）
                        try { wb.Worksheets.Item(2).Delete(); }
                        catch (Exception ex) { LogSafe("原始数据页删除跳过：" + ex.Message); }
                    }
                    else
                    {
                        wsData = wb.Worksheets.Item(2);
                        if (dataRowCount > 0)
                        {
                            dynamic rng = wsData.Range("A2").Resize(dataRowCount, 17);
                            rng.Value2 = block;
                        }
                        else
                        {
                            wsData.Cells.Item(2, 1).Value2 = "无采集数据（试验开始后即停止，未形成有效数据行）";
                        }
                    }

                    dynamic wsRpt = wb.Worksheets.Item(1);
                    foreach (var kv in cells)
                    {
                        if (kv.Value is null) continue;
                        wsRpt.Range(kv.Key).Value2 = kv.Value;
                    }

                    // 样品检测报告：把四段（预热 / 温度段 / 热流段 / 样品段）全部写进「全量数据」页，
                    // 一共 15 列、每行都写全，段与段之间只用底色分开（用户 2026-12-30 口径）；
                    // 回热流段与回温度段只存档，报告一个数都不用。
                    if (hasStageReport)
                    {
                        try { WriteStageDataSheet(wb, preheatRows, tempSegmentRows, heatSegmentRows, sampleSegmentRows); }
                        catch (Exception ex) { LogSafe("全量数据页写入跳过：" + ex.Message); }
                    }

                    // 模板图表数据源写死到第 1800 行：数据不足时删掉多余行，图表引用会跟着收缩
                    // （样品检测报告没有原始数据页了，这一段整块跳过）
                    if (wsData is not null)
                    {
                        dynamic lastCell = wsData.Cells.Item(wsData.Rows.Count, 2);
                        int tplLastRow = (int)lastCell.End(-4162).Row;      // -4162 = xlUp
                        if (tplLastRow > dataRowCount + 1)
                        {
                            wsData.Rows.Item((dataRowCount + 2) + ":" + tplLastRow).Delete();
                        }
                    }
                    // 曲线画不画只看全过程行（runRows）：报告表格「燃烧满 120 秒之后」的行可能一行都没有（n = 0），
                    // 但曲线有数据就得画（用户 2026-12-30 口径：没满 120 秒也画，只是没有平均值）。
                    // 之前这里只判 n > 0，短段实例（只有温度段十几行）模板那两张图就整块没绑，看着像曲线丢了。
                    var hasCurvePoints = hasStageReport ? runRows.Count > 0 : dataRowCount > 0;
                    if (hasCurvePoints)
                    {
                        // 热流速率图的 Y 轴按原始数据 M 列实测值定：模板写死 0~400，
                        // 实测 +350 → -376，负的半段被裁成“掉到 0”，看着像没有数据（用户 2026-12-25 反馈）。
                        double vLo = double.MaxValue, vHi = double.MinValue;
                        for (int i = 0; i < dataRowCount; i++)
                        {
                            var q = tableRows[i].HeatRate;
                            if (double.IsFinite(q)) { if (q < vLo) vLo = q; if (q > vHi) vHi = q; }
                        }

                        try
                        {
                            foreach (dynamic co in wsRpt.ChartObjects())
                            {
                                dynamic ch = co.Chart;
                                int seriesCount = (int)ch.SeriesCollection().Count;
                                // 样品检测报告：两张模板图的系列值直接按全程行喂进去
                                // （开始 ~ 样品段结束，回段不在里面），曲线从头到尾一整条。
                                if (hasStageReport)
                                {
                                    if (seriesCount >= 6)
                                    {
                                        var thermocoupleSeries = new object?[7][];
                                        for (int channel = 0; channel < 7; channel++)
                                        {
                                            int channelIndex = channel;
                                            thermocoupleSeries[channel] =
                                                ColumnValues(runRows, row => ThermocoupleOf(row, channelIndex));
                                        }
                                        BindChartToValues(ch, thermocoupleSeries);
                                        try { ch.Legend.Position = -4152; } catch { }
                                    }
                                    else if (seriesCount == 1)
                                    {
                                        BindChartToValues(ch, new[] { ColumnValues(runRows, row => row.HeatRate) });
                                    }
                                    // 模板 X 轴标题是个误留的 ")"，会贴在刻度上（用户 2026-12-30 反馈图上多一个括号）；
                                    // X 轴标签按点数抽稀，Y 轴交给 Excel 按全程数据自己伸缩，曲线才铺得开。
                                    try { ch.Axes(1).HasTitle = false; } catch { }
                                    try { ch.Axes(1).TickLabelSpacing = Math.Max(1, runRows.Count / 10); } catch { }
                                    try
                                    {
                                        ch.Axes(2).MinimumScaleIsAuto = true;
                                        ch.Axes(2).MaximumScaleIsAuto = true;
                                    }
                                    catch { }
                                    continue;
                                }
                                foreach (dynamic s in ch.SeriesCollection())
                                {
                                    string f = (string)s.Formula;
                                    if (f.Contains("1800")) s.Formula = f.Replace("1800", (dataRowCount + 1).ToString(CultureInfo.InvariantCulture));
                                }
                                try
                                {
                                    ch.Axes(1).MinimumScaleIsAuto = true;
                                    ch.Axes(1).MaximumScaleIsAuto = true;
                                }
                                catch { }

                                if (seriesCount >= 6)
                                {
                                    // 7 条曲线的温度图：Y 轴交给 Excel 自己伸缩，图例挪到右侧竖排，别压住曲线
                                    try
                                    {
                                        ch.Axes(2).MinimumScaleIsAuto = true;
                                        ch.Axes(2).MaximumScaleIsAuto = true;
                                    }
                                    catch { }
                                    try { ch.Legend.Position = -4152; } catch { }
                                    continue;
                                }

                                // 热流速率图（单条线）：热流校准报告在下面的 isHeat 分支另有版式，这里只管样品 / 热电偶报告
                                if (isHeat || seriesCount != 1 || vLo > vHi) continue;
                                // 整段只有 0（热电偶校准不加热流）：不动轴，保留模板样子
                                if (vHi - vLo < 1e-9 && Math.Abs(vHi) < 1e-9) continue;
                                dynamic ser = ch.SeriesCollection(1);
                                // 模板拿 B 列“时刻”文本当 X 值，类别轴标签就变成一串时刻；改回点序号（一秒一行）
                                ser.Formula = "=SERIES(原始数据!$M$1,,原始数据!$M$2:$M$" + (dataRowCount + 1) + ",1)";
                                double pad = Math.Max(1.0, (vHi - vLo) * 0.1);
                                double axisLo = Math.Floor(vLo - pad), axisHi = Math.Ceiling(vHi + pad);
                                try
                                {
                                    ch.Axes(2).MinimumScale = axisLo;
                                    ch.Axes(2).MaximumScale = axisHi;
                                    ch.Axes(2).MajorUnit = Math.Max(1.0, Math.Ceiling((axisHi - axisLo) / 5.0));
                                }
                                catch { }
                                // 标题由图上方的 A33 单元格承载（下面统一改文案），图内不再加标题，免得出两个
                                try { ch.HasTitle = false; } catch { }
                                // 模板 X 轴标题是个误留的 ")"，去掉
                                try { ch.Axes(1).HasTitle = false; } catch { }
                                // 一两百个点全标号会挤成一串，按最多 10 个标签抽稀
                                try { ch.Axes(1).TickLabelSpacing = Math.Max(1, dataRowCount / 10); } catch { }
                            }

                            // 图表上方的标题单元格 A33：模板原文「热流密度/时间曲线」，只在还是旧文案时才改
                            if (!isHeat)
                            {
                                try
                                {
                                    dynamic t33 = wsRpt.Range("A33");
                                    string t = (string)t33.Text;
                                    if (t is not null && t.Contains("热流密度")) t33.Value2 = "热流速率 / 时间曲线";
                                }
                                catch { }
                            }
                        }
                        catch (Exception ex) { LogSafe("报告图表修正跳过：" + ex.Message); }
                    }

                    if (isHeat)
                    {
                        // ---- 热流校准的版式改写：只换内容，不换模板样式 ----
                        // 12~15 行原是两个热电偶表头/数值 + 内部五均值，16~20 行是试验后那组。
                        // 这里把 12~14 行改成“各测点平均值”（8 项），15~20 行整块隐藏。
                        try
                        {
                            wsRpt.Range("B12:I14").UnMerge();
                            wsRpt.Range("A11").Value2 = "热流校准数据";
                            dynamic h12 = wsRpt.Range("B12:I12");
                            h12.Merge();
                            h12.Value2 = "各测点平均值";
                            h12.Font.Bold = true;
                            h12.HorizontalAlignment = -4108;
                            (string Col, string Head, Func<SampleRowModel, double> Get)[] heatHeads = new (string, string, Func<SampleRowModel, double>)[]
                            {
                                ("B", "进口水温，℃", r => r.WaterIn), ("C", "出口水温，℃", r => r.WaterOut),
                                ("D", "水流量，L/min", r => r.WaterRate), ("E", "热流速率，W", r => r.HeatRate),
                                ("F", "热通量，kW/m2", r => r.HeatFlux), ("G", "流体压力，kPa", r => r.PressureKpa),
                                ("H", "流体温度，℃", r => r.FluidTemp), ("I", "流体流量，L/min", r => r.Flow)
                            };
                            for (int c = 0; c < heatHeads.Length; c++)
                            {
                                dynamic hc = wsRpt.Range(heatHeads[c].Item1 + "13");
                                hc.Value2 = heatHeads[c].Item2;
                                hc.Font.Bold = true;
                                hc.WrapText = true;
                                hc.HorizontalAlignment = -4108;
                                hc.VerticalAlignment = -4108;
                                // 平均值：0 当假值不参与，整列没有效值就留空
                                double sum = 0; int cnt = 0;
                                var sel = heatHeads[c].Item3;
                                for (int i = 0; i < n; i++)
                                {
                                    var v = sel(rows[i]);
                                    if (!double.IsFinite(v) || v == 0) continue;
                                    sum += v; cnt++;
                                }
                                if (cnt > 0)
                                {
                                    dynamic vc = wsRpt.Range(heatHeads[c].Item1 + "14");
                                    vc.Value2 = Math.Round(sum / cnt, 2);
                                    vc.HorizontalAlignment = -4108;
                                }
                            }
                            wsRpt.Rows.Item(13).RowHeight = 30;
                            // 试验前热电偶表剩余行 + 试验后整组：隐藏，页面干净
                            wsRpt.Rows.Item("15:20").EntireRow.Hidden = true;

                            // 两张图换成 进/出口水温 + 热流速率：数据源指到原始数据页 J/K/M 列。
                            // X 轴不给显式 XValues：模板 B 列是“时刻”文本，当类别轴会把刻度变成 04:12.7 那种；
                            // 一秒一行，用点序号当秒（与模板原图行为一致）。
                            int lastRow = dataRowCount + 1;
                            string col = "原始数据!";
                            // 两张图的 Y 轴按数据定上下限：模板把水温图写死 0~30、热流图写死 0~1，
                            // 实测水温 24 上下会被压成直线，热流速率 -270 也出界。
                            double tLo = 1e9, tHi = -1e9, qLo = 1e9, qHi = -1e9;
                            for (int i = 0; i < dataRowCount; i++)
                            {
                                foreach (var v in new[] { tableRows[i].WaterIn, tableRows[i].WaterOut })
                                    if (double.IsFinite(v) && v != 0) { if (v < tLo) tLo = v; if (v > tHi) tHi = v; }
                                // 热流速率 0 也要算进轴范围：原来这里 q != 0 把 0 排除了，报告最小非零值
                                // 25.11 → 轴下界算成 20，0 的点全落到图外被裁掉，曲线看着断成几段。
                                var q = tableRows[i].HeatRate;
                                if (double.IsFinite(q)) { if (q < qLo) qLo = q; if (q > qHi) qHi = q; }
                            }
                            if (tLo > tHi) { tLo = 22; tHi = 26; }
                            double tAxisLo = Math.Floor(tLo) - 1, tAxisHi = Math.Ceiling(tHi) + 1;
                            double tUnit = (tAxisHi - tAxisLo) <= 8 ? 1 : 2;
                            if (qLo > qHi) { qLo = -300; qHi = 300; }
                            double qPad = Math.Max(1.0, (qHi - qLo) * 0.1);
                            double qAxisLo = Math.Floor(qLo - qPad), qAxisHi = Math.Ceiling(qHi + qPad);
                            double qUnit = Math.Max(1.0, Math.Ceiling((qAxisHi - qAxisLo) / 5.0));
                            foreach (dynamic co in wsRpt.ChartObjects())
                            {
                                dynamic ch = co.Chart;
                                int cnt0 = (int)ch.SeriesCollection().Count;
                                if (cnt0 >= 2)
                                {
                                    // 7 条热电偶的图 → 进/出口水温两条：先删到只剩 1 条，再补一条，
                                    // 免得 NewSeries 先按模板默认给一列（会出现 J、D、K 三条）
                                    while ((int)ch.SeriesCollection().Count > 1)
                                        ch.SeriesCollection((int)ch.SeriesCollection().Count).Delete();
                                    ch.SeriesCollection(1).Formula =
                                        "=SERIES(" + col + "$J$1,," + col + "$J$2:$J$" + lastRow + ",1)";
                                    dynamic s2 = ch.SeriesCollection().NewSeries();
                                    s2.Formula = "=SERIES(" + col + "$K$1,," + col + "$K$2:$K$" + lastRow + ",2)";
                                    try { ch.HasTitle = true; ch.ChartTitle.Text = "进口 / 出口水温"; } catch { }
                                    try { ch.Axes(1).HasTitle = true; ch.Axes(1).AxisTitle.Text = "测试时间 (s)"; } catch { }
                                    try { ch.Axes(2).HasTitle = true; ch.Axes(2).AxisTitle.Text = "℃"; } catch { }
                                    try
                                    {
                                        ch.Axes(2).MinimumScale = tAxisLo;
                                        ch.Axes(2).MaximumScale = tAxisHi;
                                        ch.Axes(2).MajorUnit = tUnit;
                                    }
                                    catch { }
                                    try { ch.HasLegend = true; ch.Legend.Position = -4152; } catch { }
                                }
                                else
                                {
                                    // 单条图（模板里是热流速率 M 列）：同样用点序号当秒
                                    ch.SeriesCollection(1).Formula =
                                        "=SERIES(" + col + "$M$1,," + col + "$M$2:$M$" + lastRow + ",1)";
                                    try { ch.HasTitle = true; ch.ChartTitle.Text = "热流速率 / 时间"; } catch { }
                                    try { ch.Axes(1).HasTitle = true; ch.Axes(1).AxisTitle.Text = "测试时间 (s)"; } catch { }
                                    try { ch.Axes(2).HasTitle = true; ch.Axes(2).AxisTitle.Text = "W"; } catch { }
                                    try
                                    {
                                        ch.Axes(2).MinimumScale = qAxisLo;
                                        ch.Axes(2).MaximumScale = qAxisHi;
                                        ch.Axes(2).MajorUnit = qUnit;
                                    }
                                    catch { }
                                }
                            }
                            wsRpt.Range("A21").Value2 = "水温 / 热流速率 曲线";
                            wsRpt.Range("A33").Value2 = "热流速率 / 时间曲线";
                        }
                        catch (Exception ex) { LogSafe("热流报告版式改写跳过：" + ex.Message); }
                    }

                    // 样品检测报告的「分段曲线」页：三段各一节，先该段平均数据、后曲线（用户 2026-12-30 口径）。
                    // 曲线一律取全程（runRows），均值仍按各段自己那批行算。
                    if (hasStageReport)
                    {
                        try { WriteStageCurveSheet(wb, runRows, tempSegmentRows, heatSegmentRows, sampleSegmentRows, minReportSeconds); }
                        catch (Exception ex) { LogSafe("分段曲线页写入跳过：" + ex.Message); }
                    }

                    if (File.Exists(outPath)) File.Delete(outPath);
                    wb.SaveAs(outPath, 51);      // 51 = xlOpenXMLWorkbook
                    CloseWorkbook(ref wb);
                    return (true, "");
                }
                catch (Exception ex)
                {
                    CloseWorkbook(ref wb);
                    // 失败原因连同调用栈写进日志：现场只给界面提示时，回头能从日志查到卡在哪一步
                    LogSafe("写检测报告失败：" + ex);
                    return (false, ex.ToString());
                }
            });
        }


        // ------------------------------------------------------------------
        // 工具
        // ------------------------------------------------------------------

        /// <summary>写进 Excel 的数值：没有效值（NaN/∞）给空字符串，别让 Excel 显示 #NUM!；
        /// 有效值一律 2 位小数。</summary>
        // ==================== 样品检测报告的全量数据 / 曲线 ====================
        // 用户 2026-12-30 口径：
        //   数据页一共 15 列（时间 + 七路热电偶 + 热流速率 + 热通量 + 进出口水温 + 流体压力 + 流体温度 + 流量），
        //   每一行都写全这 15 项，段与段之间只用底色 + 一行段名分开，不再另开一块“全程数据”列区；
        //   曲线一律取全程（开始 ~ 样品段结束，回段不进），平均值只认各段满 120 秒之后的行；
        //   回热流段、回温度段只写进实例 raw.json 存档，报告一个数都不用。
        private const string StageDataSheetName = "全量数据";
        private const string StageCurveSheetName = "分段曲线";

        /// <summary>列号转列字母（1→A、2→B、8→H、11→K），给图表公式拼地址用。</summary>
        private static string ColumnLetter(int columnNumber)
        {
            string letters = "";
            while (columnNumber > 0)
            {
                int remainder = (columnNumber - 1) % 26;
                letters = (char)('A' + remainder) + letters;
                columnNumber = (columnNumber - 1) / 26;
            }
            return letters;
        }

        /// <summary>一批行的某个字段求均值；excludeZero=true 时把 0 当假值跳过（热流速率 / 热通量用这条）。</summary>
        private static double MeanOf(IReadOnlyList<SampleRowModel> segmentRows, Func<SampleRowModel, double> selector, bool excludeZero)
        {
            double sum = 0;
            int count = 0;
            foreach (var row in segmentRows)
            {
                double value = selector(row);
                if (!double.IsFinite(value)) continue;
                if (excludeZero && Math.Abs(value) < 1e-9) continue;
                sum += value;
                count++;
            }
            return count == 0 ? double.NaN : sum / count;
        }

        /// <summary>报告格子的两位小数文字口径（约数不保留三位及以上）。</summary>
        private static string Text2(double value)
        {
            if (!double.IsFinite(value)) return "--";
            // 均值四舍五入到 0 的时候不要留 “-0.00”（负零看着像有负值）
            double rounded = Math.Round(value, 2);
            if (rounded == 0) rounded = 0;
            return rounded.ToString("F2", CultureInfo.InvariantCulture);
        }

        /// <summary>取某段里「燃烧满 120 秒之后」的行：不足 120 秒就给空集（= 这一段没有平均值）。
        /// 曲线与表格不经过这里——它们只要该段有数据就照画照写。</summary>
        private static List<SampleRowModel> RowsAfterMinSeconds(IReadOnlyList<SampleRowModel> segmentRows, int minReportSeconds)
            => segmentRows.Where(row => row.TestSeconds >= minReportSeconds).ToList();

        /// <summary>
        /// 写「全量数据」页（只给样品检测报告用）：一共 15 列 —— 时间 | 1#~7# | 热流速率 | 热通量 |
        /// 进口水温 | 出口水温 | 流体压力 | 流体温度 | 流量。每一行都把 15 项全写出来，不留空列
        /// （2026-12-30 用户口径：多少项数据就多少列，不要再另开一块“全程数据”区）。
        /// 段与段之间只靠底色 + 一行段名分开：预热 / 温度段 / 热流段 / 样品段，数据本身一直连着。
        /// </summary>
        private static void WriteStageDataSheet(dynamic workbook,
                                               IReadOnlyList<SampleRowModel> preheatRows,
                                               IReadOnlyList<SampleRowModel> tempSegmentRows,
                                               IReadOnlyList<SampleRowModel> heatSegmentRows,
                                               IReadOnlyList<SampleRowModel> sampleSegmentRows)
        {
            dynamic stageSheet = workbook.Worksheets.Add(Type.Missing,
                                                         workbook.Worksheets(workbook.Worksheets.Count),
                                                         Type.Missing, Type.Missing);
            stageSheet.Name = StageDataSheetName;

            string[] stageHeaders =
            {
                "时间", "1#", "2#", "3#", "4#", "5#", "6#", "7#",
                "热流速率，W", "热通量，kW/m2", "进口水温，℃", "出口水温，℃",
                "流体压力，bar", "流体温度，℃", "流量，L/min"
            };
            for (int column = 0; column < stageHeaders.Length; column++)
                stageSheet.Cells.Item(1, column + 1).Value2 = stageHeaders[column];

            // stageSheet 是 dynamic，直接当实参会把整个调用变成动态调度、lambda 就编不过（CS1977），
            // 所以先落成 object 再传进去。
            object stageSheetForBlocks = stageSheet;
            int nextRow = WriteSegmentBlock(stageSheetForBlocks, 2,
                                            "预热段（" + preheatRows.Count + " 行，试验开始的常温读数）",
                                            preheatRows, FullRow,
                                            242, 242, 242, 217, 217, 217);

            nextRow = WriteSegmentBlock(stageSheetForBlocks, nextRow,
                                        "温度段（" + tempSegmentRows.Count + " 行）",
                                        tempSegmentRows, FullRow,
                                        219, 234, 254, 191, 219, 254);

            nextRow = WriteSegmentBlock(stageSheetForBlocks, nextRow,
                                        "热流段（" + heatSegmentRows.Count + " 行）",
                                        heatSegmentRows, FullRow,
                                        254, 243, 199, 253, 230, 138);

            WriteSegmentBlock(stageSheetForBlocks, nextRow,
                              "样品段（" + sampleSegmentRows.Count + " 行）",
                              sampleSegmentRows, FullRow,
                              220, 252, 231, 187, 247, 208);
        }

        /// <summary>一行数据的 15 项：时间 + 七路热电偶 + 热流两格 + 水温两格 + 压力 / 流体温度 / 流量。</summary>
        private static object?[] FullRow(SampleRowModel row) => new object?[]
        {
            Timestamp(row),
            Num(row.T1), Num(row.T2), Num(row.T3), Num(row.T4),
            Num(row.T5), Num(row.T6), Num(row.T7),
            Num(row.HeatRate), Num(row.HeatFlux),
            Num(row.WaterIn), Num(row.WaterOut),
            Num(row.Pressure), Num(row.FluidTemp), Num(row.Flow)
        };

        /// <summary>
        /// 写「全量数据」页里的一段：先一行段名，再整块 15 列数据（每一行都把 15 项写全），
        /// 段名行用深一点的底色、数据行用浅色，四段上下堆叠、颜色各自区分（用户 2026-12-30 口径）。
        /// Excel 的 Interior.Color 是 BGR 整数（蓝在高 16 位、红在低 8 位），所以这里按 红|绿&lt;&lt;8|蓝&lt;&lt;16 拼。
        /// 返回下一段该从哪一行开始（本段后面空一行）。
        /// </summary>
        private static int WriteSegmentBlock(object stageSheetObject, int titleRow, string title,
                                             IReadOnlyList<SampleRowModel> segmentRows,
                                             Func<SampleRowModel, object?[]> rowProjector,
                                             int bodyRed, int bodyGreen, int bodyBlue,
                                             int headRed, int headGreen, int headBlue)
        {
            // 形参收成 object、进来再拿 dynamic：否则 lambda 会被当成“动态调度的参数”，编译不过（CS1977）
            dynamic sheet = stageSheetObject;
            const int stageColumnCount = 15;   // A~O，三段共用这一组列
            int bodyColor = bodyRed | (bodyGreen << 8) | (bodyBlue << 16);
            int headColor = headRed | (headGreen << 8) | (headBlue << 16);
            int dataFirstRow = titleRow + 1;   // 段名行下面一行开始放数据

            // 段名行：只写 A 列一句说明，整行都上深色，三段之间一眼能分开
            sheet.Cells.Item(titleRow, 1).Value2 = title;
            try
            {
                sheet.Range("A" + titleRow + ":" + ColumnLetter(stageColumnCount) + titleRow).Interior.Color = headColor;
            }
            catch { }

            if (segmentRows.Count > 0)
            {
                var stageBlock = new object[segmentRows.Count, stageColumnCount];
                for (int index = 0; index < segmentRows.Count; index++)
                {
                    var projected = rowProjector(segmentRows[index]);
                    for (int column = 0; column < stageColumnCount; column++)
                        stageBlock[index, column] = projected[column] ?? "";
                }
                sheet.Range("A" + dataFirstRow).Resize(segmentRows.Count, stageColumnCount).Value2 = stageBlock;
                int dataLastRow = dataFirstRow + segmentRows.Count - 1;
                try
                {
                    sheet.Range("A" + dataFirstRow + ":" + ColumnLetter(stageColumnCount) + dataLastRow)
                         .Interior.Color = bodyColor;
                }
                catch { }
                return dataLastRow + 2;   // 空一行，再开始下一段的段名行
            }

            return dataFirstRow + 1;
        }

        /// <summary>
        /// 全量数据页的时间列：写试验记录里的真实时刻（日期 + 时分秒），不用段内秒数 1/2/3…
        /// 行里的 Time 带毫秒（14:24:19.559），这里截到秒，报告上按时间戳看。
        /// </summary>
        private static string Timestamp(SampleRowModel row)
        {
            var clock = row.Time ?? "";
            int dotIndex = clock.IndexOf('.');
            if (dotIndex > 0) clock = clock.Substring(0, dotIndex);
            return string.IsNullOrWhiteSpace(row.Date) ? clock : row.Date + " " + clock;
        }

        /// <summary>
        /// 把一张图的系列值直接按数组喂进去：点序号当 X（一秒一行），单元格只当值来源、不参与引用。
        /// 这么做的原因（2026-12-30）：数据页里段与段之间夹着段名行，行号不连续的话按列区引用会断线，
        /// 又不能为了图再挂一份“全程数据”列区（用户要求多少项就多少列）。数组赋值后页面结构随便排，
        /// 图始终是一条从头连到尾的曲线。seriesValues 的第 i 个数组对应第 i+1 条系列。
        /// </summary>
        private static void BindChartToValues(dynamic chart, object?[][] seriesValues)
        {
            int neededSeries = seriesValues.Length;
            int existingSeries = (int)chart.SeriesCollection().Count;
            // 多出来的系列先删掉（模板 7 条、目标只要 1 条时不能留着空线）
            for (int index = existingSeries; index > neededSeries; index--)
                chart.SeriesCollection(index).Delete();

            for (int index = 1; index <= neededSeries; index++)
            {
                var values = seriesValues[index - 1] ?? Array.Empty<object?>();
                if (index <= existingSeries)
                {
                    chart.SeriesCollection(index).Values = values;
                }
                else
                {
                    dynamic newSeries = chart.SeriesCollection().NewSeries();
                    newSeries.Values = values;
                }
            }

            // 段与段量级差别大（1100℃ / ±几百 W / 0~1 bar），Y 轴一律交给 Excel 按本图数据自己伸缩
            try
            {
                chart.Axes(2).MinimumScaleIsAuto = true;
                chart.Axes(2).MaximumScaleIsAuto = true;
            }
            catch { }
            try
            {
                chart.Axes(1).MinimumScaleIsAuto = true;
                chart.Axes(1).MaximumScaleIsAuto = true;
            }
            catch { }
        }

        /// <summary>在「分段曲线」页第 startRow 行位置新建一张折线图，系列值直接按数组喂进去（见 BindChartToValues）。</summary>
        private static void AddStageChart(dynamic curveSheet, int startRow, object?[][] seriesValues,
                                          int pointCount, string chartTitle, string axisTitle)
        {
            dynamic anchorCell = curveSheet.Range("A" + startRow);
            dynamic chartObject = curveSheet.ChartObjects().Add((double)anchorCell.Left + 6,
                                                              (double)anchorCell.Top + 6, 620, 250);
            dynamic chart = chartObject.Chart;
            try { chart.ChartType = 4; } catch { }     // 4 = xlLine，折线
            BindChartToValues(chart, seriesValues);
            try { chart.HasTitle = true; chart.ChartTitle.Text = chartTitle; } catch { }
            try { chart.Axes(1).HasTitle = true; chart.Axes(1).AxisTitle.Text = "测试时间 (s)"; } catch { }
            // 一分钟上百个点全标出来会挤成一排竖字，按行数把标签间距放到十来个刻度
            try { chart.Axes(1).TickLabelSpacing = Math.Max(1, pointCount / 12); } catch { }
            try { chart.Axes(2).HasTitle = true; chart.Axes(2).AxisTitle.Text = axisTitle; } catch { }
            if (seriesValues.Length > 1)
            {
                try { chart.HasLegend = true; chart.Legend.Position = -4152; } catch { }   // -4152 = 右侧
            }
            else
            {
                try { chart.HasLegend = false; } catch { }
            }
        }

        /// <summary>取全程行里某一项读数，拼成给图表用的数组（一秒一行，点序号即秒）。</summary>
        private static object?[] ColumnValues(IReadOnlyList<SampleRowModel> runRows, Func<SampleRowModel, double> selector)
        {
            var values = new object?[runRows.Count];
            for (int index = 0; index < runRows.Count; index++)
            {
                double reading = selector(runRows[index]);
                values[index] = double.IsFinite(reading) ? reading : 0.0;
            }
            return values;
        }

        /// <summary>
        /// 写「分段曲线」页（只给样品检测报告用）：三段各一节，先该段平均数据、后曲线。
        ///   第一节 七路热电偶：平均值（1#~7# + AVG）+ 七路曲线
        ///   第二节 热流速率 / 热通量：平均值 + 两张单线图（两者量级差 300 倍，不能同轴）
        ///   第三节 进出口水温 / 流体压力 / 流体温度 / 流量：平均值 + 四张图
        /// 口径（用户 2026-12-30）：**曲线一律取全程**（开始 ~ 样品段结束，回段不在里面，跟旧报告一致），
        /// 每段的平均值仍按原来那批行算（温度段 / 热流段 / 样品段都是倒计时满 120 秒之后的行）。
        /// </summary>
        private static void WriteStageCurveSheet(dynamic workbook,
                                                IReadOnlyList<SampleRowModel> runRows,
                                                IReadOnlyList<SampleRowModel> tempSegmentRows,
                                                IReadOnlyList<SampleRowModel> heatSegmentRows,
                                                IReadOnlyList<SampleRowModel> sampleSegmentRows,
                                                int minReportSeconds)
        {
            dynamic curveSheet = workbook.Worksheets.Add(Type.Missing, workbook.Worksheets(workbook.Worksheets.Count),
                                                         Type.Missing, Type.Missing);
            curveSheet.Name = StageCurveSheetName;

            var heatAverageRows = RowsAfterMinSeconds(heatSegmentRows, minReportSeconds);
            // 样品段同样按段内秒数筛“满 120 秒之后”的行（行的测试秒数就是段内真实秒数，不数行）。
            var sampleAverageRows = RowsAfterMinSeconds(sampleSegmentRows, minReportSeconds);
            // 温度段的平均值同样只认满 120 秒之后的行；不足 120 秒就是 0 行，平均值给 "--"。
            var tempAverageRows = RowsAfterMinSeconds(tempSegmentRows, minReportSeconds);

            // ---- 第一节：七路热电偶（曲线取全程，均值取温度段满 120 秒之后）----
            curveSheet.Range("A1").Value2 =
                "7 路热电偶（曲线取全程 " + runRows.Count + " 行：开始 ~ 样品段结束，回段不进）";
            var tempAverageParts = new List<string>(8);
            double tempFiveSum = 0;
            for (int channel = 0; channel < 7; channel++)
            {
                int channelIndex = channel;   // 闭包要按值捕，别在 lambda 里直接用循环变量
                double channelMean = MeanOf(tempAverageRows, row => ThermocoupleOf(row, channelIndex), false);
                tempAverageParts.Add((channelIndex + 1) + "#=" + Text2(channelMean));
                if (channelIndex >= 1 && channelIndex <= 5) tempFiveSum += channelMean;
            }
            curveSheet.Range("A2").Value2 = "平均值（温度段燃烧满 " + minReportSeconds + " 秒之后的 " +
                                            tempAverageRows.Count + " 行）：" + string.Join("   ", tempAverageParts) +
                                            "   AVG=" + Text2(tempFiveSum / 5.0);
            if (runRows.Count > 0)
            {
                var thermocoupleSeries = new object?[7][];
                for (int channel = 0; channel < 7; channel++)
                {
                    int channelIndex = channel;   // 闭包要按值捕，别在 lambda 里直接用循环变量
                    thermocoupleSeries[channel] = ColumnValues(runRows, row => ThermocoupleOf(row, channelIndex));
                }
                AddStageChart(curveSheet, 4, thermocoupleSeries, runRows.Count,
                              "七路热电偶 · 全程 (℃)", "℃");
            }

            // ---- 第二节：热流速率 + 热通量（曲线取全程，均值取热流段满 120 秒之后）----
            curveSheet.Range("A24").Value2 =
                "热流速率 / 热通量（曲线取全程 " + runRows.Count + " 行；均值取热流段 " + heatSegmentRows.Count +
                " 行里燃烧满 " + minReportSeconds + " 秒之后的 " + heatAverageRows.Count + " 行）";
            double heatRateMean = MeanOf(heatAverageRows, row => row.HeatRate, true);
            double heatFluxMean = MeanOf(heatAverageRows, row => row.HeatFlux, true);
            curveSheet.Range("A25").Value2 = "平均值：热流速率=" + Text2(heatRateMean) + " W   " +
                                            "热通量=" + Text2(heatFluxMean) + " kW/m2";
            if (runRows.Count > 0)
            {
                AddStageChart(curveSheet, 27, new[] { ColumnValues(runRows, row => row.HeatRate) }, runRows.Count,
                              "热流速率 · 全程 (W)", "W");
                AddStageChart(curveSheet, 47, new[] { ColumnValues(runRows, row => row.HeatFlux) }, runRows.Count,
                              "热通量 · 全程 (kW/m2)", "kW/m2");
            }

            // ---- 第三节：进出口水温 / 流体压力 / 流体温度 / 流量（曲线取全程，均值取样品段全部）----
            curveSheet.Range("A67").Value2 =
                "进出口水温 / 流体压力 / 流体温度 / 流量（曲线取全程 " + runRows.Count +
                " 行；均值取样品段 " + sampleAverageRows.Count + " 行）";
            double waterInMean = MeanOf(sampleAverageRows, row => row.WaterIn, false);
            double waterOutMean = MeanOf(sampleAverageRows, row => row.WaterOut, false);
            double pressureMean = MeanOf(sampleAverageRows, row => row.Pressure, false);
            double fluidTempMean = MeanOf(sampleAverageRows, row => row.FluidTemp, false);
            double flowMean = MeanOf(sampleAverageRows, row => row.Flow, false);
            curveSheet.Range("A68").Value2 =
                "平均值：进口水温=" + Text2(waterInMean) + " ℃   出口水温=" + Text2(waterOutMean) + " ℃   " +
                "进口压力=" + Text2(pressureMean) + " bar   出口压力=--（本机只接一路压力）   " +
                "流体温度=" + Text2(fluidTempMean) + " ℃   流量=" + Text2(flowMean) + " L/min";
            if (runRows.Count > 0)
            {
                AddStageChart(curveSheet, 70,
                              new[] { ColumnValues(runRows, row => row.WaterIn),
                                      ColumnValues(runRows, row => row.WaterOut) },
                              runRows.Count, "进出口水温 · 全程 (℃)", "℃");
                AddStageChart(curveSheet, 90, new[] { ColumnValues(runRows, row => row.Pressure) }, runRows.Count,
                              "流体压力 · 全程 (bar)", "bar");
                AddStageChart(curveSheet, 110, new[] { ColumnValues(runRows, row => row.FluidTemp) }, runRows.Count,
                              "流体温度 · 全程 (℃)", "℃");
                AddStageChart(curveSheet, 130, new[] { ColumnValues(runRows, row => row.Flow) }, runRows.Count,
                              "流量 · 全程 (L/min)", "L/min");
            }
        }

        /// <summary>取某行的第 channelIndex 路热电偶（0..6 对应 T1..T7）。</summary>
        private static double ThermocoupleOf(SampleRowModel row, int channelIndex) => channelIndex switch
        {
            0 => row.T1,
            1 => row.T2,
            2 => row.T3,
            3 => row.T4,
            4 => row.T5,
            5 => row.T6,
            _ => row.T7
        };

        private static object Num(double v) => double.IsFinite(v) ? Math.Round(v, 2) : "";

        /// <summary>
        /// 把报告原始数据页里数值列（C 列起）的空单元格按前后有效值线性插值补齐。
        /// 为什么要有它：折线图遇到空单元格会断开，抽掉一拍数据（换段、定位那一瞬间）图上就看着断成几段。
        /// 规则：中间空点按序号在前后两个有效值之间线性插值；开头空点借用后面第一个有效值，
        /// 结尾空点借用前面最后一个有效值；整列都没有有效值的列（如热流校准没有热电偶的 C~I）保持空，不造数。
        /// </summary>
        private static void FillBlanksByInterpolation(object[,] block, int firstNumericColumn = 2)
        {
            int rowCount = block.GetLength(0);
            int columnCount = block.GetLength(1);
            // 默认第 0 列是日期、第 1 列是时间（原始数据页的版式），都不是数值，从 C 列（索引 2）开始；
            // 全程数据块的第 0 列是秒，所以那边传 1，从 1# 热电偶开始补。
            for (int column = firstNumericColumn; column < columnCount; column++)
            {
                var numericValues = new double[rowCount];
                var hasValue = new bool[rowCount];
                for (int row = 0; row < rowCount; row++)
                {
                    // 单元格里是 Num 写进去的 double，或者空字符串；两种都要能识别
                    var cellValue = block[row, column];
                    double parsedValue = 0;
                    bool parsedOk = false;
                    if (cellValue is double boxedValue)
                    {
                        parsedValue = boxedValue;
                        parsedOk = double.IsFinite(boxedValue);
                    }
                    else if (cellValue is string cellText)
                    {
                        parsedOk = double.TryParse(cellText, NumberStyles.Float, CultureInfo.InvariantCulture, out parsedValue)
                            && double.IsFinite(parsedValue);
                    }
                    if (parsedOk)
                    {
                        numericValues[row] = parsedValue;
                        hasValue[row] = true;
                    }
                }
                int firstValid = Array.FindIndex(hasValue, flag => flag);
                if (firstValid < 0) continue;    // 整列都空（热流校准的热电偶列），保持空
                int lastValid = Array.FindLastIndex(hasValue, flag => flag);
                for (int row = 0; row < rowCount; row++)
                {
                    if (hasValue[row]) continue;
                    // 往前找一个有效点、往后找一个有效点，夹在中间就用这两点插值
                    int previousValid = row - 1;
                    while (previousValid >= 0 && !hasValue[previousValid]) previousValid--;
                    int nextValid = row + 1;
                    while (nextValid < rowCount && !hasValue[nextValid]) nextValid++;
                    double filledValue;
                    if (previousValid < 0)
                    {
                        filledValue = numericValues[nextValid];          // 开头空：用后面第一个有效值
                    }
                    else if (nextValid >= rowCount)
                    {
                        filledValue = numericValues[previousValid];      // 结尾空：用前面最后一个有效值
                    }
                    else
                    {
                        // 线性插值：按行号在两点的距离上按比例取中间值
                        double positionRatio = (double)(row - previousValid) / (nextValid - previousValid);
                        filledValue = numericValues[previousValid]
                            + (numericValues[nextValid] - numericValues[previousValid]) * positionRatio;
                    }
                    block[row, column] = Math.Round(filledValue, 2);
                }
            }
        }


        /// <summary>第一列“时间”：日期 + 时刻，原样照抄（与 ps1 的 "$TDATE $clock" 一致；
        /// 没有时刻的行就留空，不要用测试秒去顶替）。</summary>
        private static string Stamp(SampleRowModel r) => ((r.Date ?? "") + " " + (r.Time ?? "")).Trim();

        /// <summary>读 IniSetting.ini 的 [Parameter] 段（文件是 GBK：用 Win32 转码，不依赖 Encoding.CodePages 包）。</summary>
        private static Dictionary<string, string> IniValues(string path)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return map;
                var text = GbkToText(File.ReadAllBytes(path));
                var inParam = false;
                foreach (var raw in text.Replace("\r", "").Split('\n'))
                {
                    var t = raw.Trim();
                    if (t.StartsWith("[") && t.EndsWith("]"))
                    {
                        inParam = t.Substring(1, t.Length - 2).Trim() == "Parameter";
                        continue;
                    }
                    if (!inParam) continue;
                    var eq = t.IndexOf('=');
                    if (eq <= 0) continue;
                    map[t.Substring(0, eq).Trim()] = t.Substring(eq + 1).Trim();
                }
            }
            catch (Exception ex) { LogSafe("读 IniSetting.ini 失败（报告用）：" + ex.Message); }
            return map;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern int MultiByteToWideChar(int codePage, uint flags, byte[] bytes, int byteCount,
            [Out] char[]? chars, int charCount);

        /// <summary>GBK(936) → Unicode；失败就按 UTF-8 解（不至于把报告卡死）。</summary>
        private static string GbkToText(byte[] bytes)
        {
            if (bytes.Length == 0) return "";
            var n = MultiByteToWideChar(936, 0, bytes, bytes.Length, null, 0);
            if (n <= 0) return System.Text.Encoding.UTF8.GetString(bytes);
            var chars = new char[n];
            MultiByteToWideChar(936, 0, bytes, bytes.Length, chars, n);
            return new string(chars);
        }

        /// <summary>写日志；控件没起来（比如单元测试/自检）时静默，别让日志本身抛异常。</summary>
        private static void LogSafe(string message)
        {
            try { AppHost.Current.Log.Append(message); } catch { }
        }
    }
}
