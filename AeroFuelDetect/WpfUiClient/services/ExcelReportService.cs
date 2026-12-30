using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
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

        /// <summary>打开工作簿（模板）：同样失败换新实例重试一次。</summary>
        private dynamic OpenWorkbook(string path, bool readOnly)
        {
            try
            {
                return App().Workbooks.Open(path, 0, readOnly);
            }
            catch (COMException ex)
            {
                LogSafe("打开工作簿失败，重建 Excel 实例后重试：" + ex.Message + "  " + path);
                RecreateApp();
                return App().Workbooks.Open(path, 0, readOnly);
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
                    return (false, ex.Message);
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
            IReadOnlyList<double>? tcAverages, string iniPath)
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
                        // 实验前热流速率：同样取报告行前 20% 窗口的逐秒真实热流速率均值。
                        var ratePre = MeanHeatRate(0, seg - 1);
                        cells["D11"] = double.IsFinite(ratePre) ? ratePre.ToString("F2", CultureInfo.InvariantCulture) : "";
                        cells["G11"] = 0;
                    }

                    // 热流校准没有热电偶，两块热电偶表整块隐藏（下面的 12~15、16~20 行），这里不填数
                    var preCells = new[] { "B14", "D14", "E14", "F14", "G14", "H14", "I14" };
                    if (!isHeat)
                    {
                        // 「实验前校准数据」的七路平均只认温度段那组（界面冻结的 T1..T7）：
                        // 温度段燃烧满 120 秒才算这组数，不足 120 秒没有值——整块写字面空串，
                        // 不再拿报告行前后 20% 窗口凑数（用户 2026-12-25 口径）。
                        for (int i = 0; i < 7; i++) cells[preCells[i]] = "";
                        cells["F15"] = "";
                        if (tcAverages is { Count: 7 })
                        {
                            for (int i = 0; i < 7; i++)
                                cells[preCells[i]] = tcAverages[i].ToString("F2", CultureInfo.InvariantCulture);
                            var five = (tcAverages[1] + tcAverages[2] + tcAverages[3] + tcAverages[4] + tcAverages[5]) / 5.0;
                            cells["F15"] = five.ToString("F2", CultureInfo.InvariantCulture);
                        }
                    }

                    // 「试验后校准数据」整块留空：回热流段 / 回温度段的数据按口径丢弃（只实时显示与曲线缓存，
                    // 不落盘、不进报告），所以没有可填的试验后均值，不再拿报告行末 20% 窗口凑数。
                    if (mode != "cal" && !isHeat)
                    {
                        cells["D16"] = "";
                        cells["G16"] = "";
                        var postCells = new[] { "B19", "D19", "E19", "F19", "G19", "H19", "I19" };
                        for (int i = 0; i < 7; i++) cells[postCells[i]] = "";
                        cells["F20"] = "";
                    }

                    // ---- 原始数据页：17 列整块一次写（与 CSV 同样的字符串口径）----
                    var block = new object[Math.Max(n, 1), 17];
                    for (int i = 0; i < n; i++)
                    {
                        var r = rows[i];
                        block[i, 0] = r.Date ?? "";
                        block[i, 1] = string.IsNullOrWhiteSpace(r.Time)
                            ? r.TestSeconds.ToString(CultureInfo.InvariantCulture)
                            : r.Time;
                        // 热流校准没有热电偶，C~I 七列留空（列头仍是模板的 1#~7#，版式不跟另两种不一样）
                        block[i, 2] = isHeat ? "" : Num(r.T1); block[i, 3] = isHeat ? "" : Num(r.T2);
                        block[i, 4] = isHeat ? "" : Num(r.T3);
                        block[i, 5] = isHeat ? "" : Num(r.T4); block[i, 6] = isHeat ? "" : Num(r.T5);
                        block[i, 7] = isHeat ? "" : Num(r.T6);
                        block[i, 8] = isHeat ? "" : Num(r.T7); block[i, 9] = Num(r.WaterIn); block[i, 10] = Num(r.WaterOut);
                        block[i, 11] = Num(r.WaterRate); block[i, 12] = Num(r.HeatRate);
                        block[i, 13] = Num(r.HeatFlux); block[i, 14] = Num(r.PressureKpa);
                        block[i, 15] = Num(r.FluidTemp); block[i, 16] = Num(r.Flow);
                    }

                    // 空值按前后有效值线性插值补齐：报告曲线遇到空单元格会断线，抽掉一拍就看着断成几段，
                    // 这里把 C~Q 数值列的空点填上（首尾借用最近的有效值，整列都空的列保持空、不造数）。
                    FillBlanksByInterpolation(block);

                    wb = OpenWorkbook(templatePath, true);
                    dynamic wsData = wb.Worksheets.Item(2);
                    if (n > 0)
                    {
                        dynamic rng = wsData.Range("A2").Resize(n, 17);
                        rng.Value2 = block;
                    }
                    else
                    {
                        wsData.Cells.Item(2, 1).Value2 = "无采集数据（试验开始后即停止，未形成有效数据行）";
                    }

                    dynamic wsRpt = wb.Worksheets.Item(1);
                    foreach (var kv in cells)
                    {
                        if (kv.Value is null) continue;
                        wsRpt.Range(kv.Key).Value2 = kv.Value;
                    }

                    // 模板图表数据源写死到第 1800 行：数据不足时删掉多余行，图表引用会跟着收缩
                    dynamic lastCell = wsData.Cells.Item(wsData.Rows.Count, 2);
                    int tplLastRow = (int)lastCell.End(-4162).Row;      // -4162 = xlUp
                    if (tplLastRow > n + 1)
                    {
                        wsData.Rows.Item((n + 2) + ":" + tplLastRow).Delete();
                    }
                    if (n > 0)
                    {
                        // 热流速率图的 Y 轴按原始数据 M 列实测值定：模板写死 0~400，
                        // 实测 +350 → -376，负的半段被裁成“掉到 0”，看着像没有数据（用户 2026-12-25 反馈）。
                        double vLo = double.MaxValue, vHi = double.MinValue;
                        for (int i = 0; i < n; i++)
                        {
                            var q = rows[i].HeatRate;
                            if (double.IsFinite(q)) { if (q < vLo) vLo = q; if (q > vHi) vHi = q; }
                        }

                        try
                        {
                            foreach (dynamic co in wsRpt.ChartObjects())
                            {
                                dynamic ch = co.Chart;
                                int seriesCount = (int)ch.SeriesCollection().Count;
                                foreach (dynamic s in ch.SeriesCollection())
                                {
                                    string f = (string)s.Formula;
                                    if (f.Contains("1800")) s.Formula = f.Replace("1800", (n + 1).ToString(CultureInfo.InvariantCulture));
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
                                ser.Formula = "=SERIES(原始数据!$M$1,,原始数据!$M$2:$M$" + (n + 1) + ",1)";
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
                                try { ch.Axes(1).TickLabelSpacing = Math.Max(1, n / 10); } catch { }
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
                            int lastRow = n + 1;
                            string col = "原始数据!";
                            // 两张图的 Y 轴按数据定上下限：模板把水温图写死 0~30、热流图写死 0~1，
                            // 实测水温 24 上下会被压成直线，热流速率 -270 也出界。
                            double tLo = 1e9, tHi = -1e9, qLo = 1e9, qHi = -1e9;
                            for (int i = 0; i < n; i++)
                            {
                                foreach (var v in new[] { rows[i].WaterIn, rows[i].WaterOut })
                                    if (double.IsFinite(v) && v != 0) { if (v < tLo) tLo = v; if (v > tHi) tHi = v; }
                                // 热流速率 0 也要算进轴范围：原来这里 q != 0 把 0 排除了，报告最小非零值
                                // 25.11 → 轴下界算成 20，0 的点全落到图外被裁掉，曲线看着断成几段。
                                var q = rows[i].HeatRate;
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

                    if (File.Exists(outPath)) File.Delete(outPath);
                    wb.SaveAs(outPath, 51);      // 51 = xlOpenXMLWorkbook
                    CloseWorkbook(ref wb);
                    return (true, "");
                }
                catch (Exception ex)
                {
                    CloseWorkbook(ref wb);
                    return (false, ex.ToString());
                }
            });
        }


        // ------------------------------------------------------------------
        // 工具
        // ------------------------------------------------------------------

        /// <summary>写进 Excel 的数值：没有效值（NaN/∞）给空字符串，别让 Excel 显示 #NUM!；
        /// 有效值一律 2 位小数。</summary>
        private static object Num(double v) => double.IsFinite(v) ? Math.Round(v, 2) : "";

        /// <summary>
        /// 把报告原始数据页里数值列（C 列起）的空单元格按前后有效值线性插值补齐。
        /// 为什么要有它：折线图遇到空单元格会断开，抽掉一拍数据（换段、定位那一瞬间）图上就看着断成几段。
        /// 规则：中间空点按序号在前后两个有效值之间线性插值；开头空点借用后面第一个有效值，
        /// 结尾空点借用前面最后一个有效值；整列都没有有效值的列（如热流校准没有热电偶的 C~I）保持空，不造数。
        /// </summary>
        private static void FillBlanksByInterpolation(object[,] block)
        {
            int rowCount = block.GetLength(0);
            int columnCount = block.GetLength(1);
            // 第 0 列是日期、第 1 列是时间，都不是数值，从 C 列（索引 2）开始
            for (int column = 2; column < columnCount; column++)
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
