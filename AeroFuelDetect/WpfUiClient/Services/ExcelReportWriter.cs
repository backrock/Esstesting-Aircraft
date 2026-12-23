using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using WpfAppUI.ViewModels;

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
    public sealed class ExcelReportWriter : IDisposable
    {
        private static readonly object Gate = new();
        private static ExcelReportWriter? _instance;

        /// <summary>全局单例：整个程序复用同一个隐藏 Excel 实例。</summary>
        public static ExcelReportWriter Instance
        {
            get
            {
                if (_instance != null) return _instance;
                lock (Gate) return _instance ??= new ExcelReportWriter();
            }
        }

        private readonly ManualResetEventSlim _ready = new(false);
        private readonly Thread _thread;
        private System.Windows.Threading.Dispatcher? _disp;   // 只在 _thread 上创建
        private dynamic? _app;          // 只在 _thread 上创建/使用/释放

        private ExcelReportWriter()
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
        public Task<(bool Ok, string Error)> WriteSimpleTableAsync(IReadOnlyList<SampleRow> rows, string mode, string outPath)
        {
            // 只取本页对应的列，顺序与 ps1 的 $fields 完全一致。
            (string Head, Func<SampleRow, double> Get)[] fields = mode switch
            {
                "thermo" => new (string, Func<SampleRow, double>)[]
                {
                    ("1#热电偶，℃", r => r.T1), ("2#热电偶，℃", r => r.T2), ("3#热电偶，℃", r => r.T3),
                    ("4#热电偶，℃", r => r.T4), ("5#热电偶，℃", r => r.T5), ("6#热电偶，℃", r => r.T6),
                    ("7#热电偶，℃", r => r.T7),
                },
                "heat" => new (string, Func<SampleRow, double>)[]
                {
                    ("进口水温，℃", r => r.WaterIn), ("出口水温，℃", r => r.WaterOut),
                    ("水流量，L/min", r => r.WaterRate), ("热流速率，W", r => r.HeatRate),
                    ("热通量，kW/m2", r => r.HeatFlux), ("流体压力，kPa", r => r.PressureKpa),
                    ("流体温度，℃", r => r.FluidTemp), ("流体流量，L/min", r => r.Flow),
                },
                _ => new (string, Func<SampleRow, double>)[]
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
                    var block = new object[rows.Count, cols];
                    for (int i = 0; i < rows.Count; i++)
                    {
                        var r = rows[i];
                        block[i, 0] = Stamp(r);
                        for (int c = 0; c < fields.Length; c++)
                        {
                            var v = fields[c].Get(r);
                            block[i, c + 1] = double.IsFinite(v) ? v : null;
                        }
                        if (isThermo)
                        {
                            // 热电偶平均值 = (T2+..+T6)/5（ps1 里的 thermo 口径）
                            var sum = 0.0; var cnt = 0;
                            foreach (var v in new[] { r.T2, r.T3, r.T4, r.T5, r.T6 })
                                if (double.IsFinite(v)) { sum += v; cnt++; }
                            block[i, cols - 1] = cnt > 0 ? sum / cnt : null;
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
            IReadOnlyList<SampleRow> rows, string templatePath, string outPath, string mode,
            IReadOnlyDictionary<string, string> basicMap, IReadOnlyDictionary<string, string> testMap,
            IReadOnlyList<double>? tcAverages, string iniPath)
        {
            return ExecuteAsync(() =>
            {
                dynamic? wb = null;
                try
                {
                    int n = rows.Count;
                    // 段均值：CSV 里没有“阶段”列，全部走前后 20% 窗口
                    // 注意取整口径：ps1 是 [int]($n*0.2)，PowerShell 的 [int] 是“四舍五入”不是截断
                    // （283 行 → 56.6 → 57），这里必须一样，否则前/后段均值会差 0.1 左右。
                    int seg = (int)Math.Round(n * 0.2, MidpointRounding.ToEven);
                    if (seg < 3) seg = 3;
                    if (seg * 2 > n) seg = (int)Math.Round(n / 2.0, MidpointRounding.ToEven);
                    if (seg < 1) seg = 1;

                    double Avg(Func<SampleRow, double> sel, int from, int to)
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

                    double PreAvg(Func<SampleRow, double> sel) => Avg(sel, 0, seg - 1);
                    double PostAvg(Func<SampleRow, double> sel) => Avg(sel, n - seg, n - 1);

                    var ini = IniValues(iniPath);
                    string IniOr(string key, string dflt) =>
                        ini.TryGetValue(key, out var s) && s.Length > 0 ? s : dflt;
                    string BasicOr(string key, string dflt) =>
                        basicMap.TryGetValue(key, out var s) ? (s ?? "").Trim() : IniOr(key, dflt);
                    string TiOr(string key) => testMap.TryGetValue(key, out var s) ? (s ?? "").Trim() : "";

                    double coef = 227.0;
                    double.TryParse(IniOr("SCANSHUC18", "227"), NumberStyles.Float, CultureInfo.InvariantCulture, out coef);
                    double fireSec = 300.0;
                    double.TryParse(BasicOr("SCANSHUC40", IniOr("SCANSHUC40", "300")), NumberStyles.Float,
                                    CultureInfo.InvariantCulture, out fireSec);

                    double preIn = PreAvg(r => r.WaterIn), preOut = PreAvg(r => r.WaterOut);
                    double postIn = PostAvg(r => r.WaterIn), postOut = PostAvg(r => r.WaterOut);

                    // ---- 报告页单元格对位（与 ps1 的 $cells 一字不差）----
                    var cells = new Dictionary<string, object?>();
                    cells["B2"] = BasicOr("SCANSHUC1", "");       // 样品名称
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
                    cells["E10"] = preIn.ToString("F1", CultureInfo.InvariantCulture);
                    cells["G10"] = preOut.ToString("F1", CultureInfo.InvariantCulture);
                    cells["D11"] = (coef * (preOut - preIn)).ToString("F1", CultureInfo.InvariantCulture);
                    cells["G11"] = 0;

                    var preCells = new[] { "B14", "D14", "E14", "F14", "G14", "H14", "I14" };
                    var tc = new[] { "T1", "T2", "T3", "T4", "T5", "T6", "T7" };
                    for (int i = 0; i < 7; i++)
                    {
                        double v = tc[i] switch
                        {
                            "T1" => PreAvg(r => r.T1), "T2" => PreAvg(r => r.T2), "T3" => PreAvg(r => r.T3),
                            "T4" => PreAvg(r => r.T4), "T5" => PreAvg(r => r.T5), "T6" => PreAvg(r => r.T6),
                            _ => PreAvg(r => r.T7)
                        };
                        cells[preCells[i]] = v.ToString("F1", CultureInfo.InvariantCulture);
                    }
                    // F15 = T2..T6 的平均（旧 Form1D.cs:1407 PJT8）
                    cells["F15"] = MeanFive(cells, "D14", "E14", "F14", "G14", "H14");

                    // 界面冻结的 T1..T7 + AVG 优先：报告与界面必须是同一组数
                    if (tcAverages is { Count: 7 })
                    {
                        for (int i = 0; i < 7; i++)
                            cells[preCells[i]] = tcAverages[i].ToString("F1", CultureInfo.InvariantCulture);
                        var five = (tcAverages[1] + tcAverages[2] + tcAverages[3] + tcAverages[4] + tcAverages[5]) / 5.0;
                        cells["F15"] = five.ToString("F1", CultureInfo.InvariantCulture);
                    }

                    // 校准页只有热电偶段，后段那组留空不动
                    if (mode != "cal")
                    {
                        cells["D16"] = (coef * (postOut - postIn)).ToString("F1", CultureInfo.InvariantCulture);
                        cells["G16"] = 0;
                        var postCells = new[] { "B19", "D19", "E19", "F19", "G19", "H19", "I19" };
                        for (int i = 0; i < 7; i++)
                        {
                            double v = tc[i] switch
                            {
                                "T1" => PostAvg(r => r.T1), "T2" => PostAvg(r => r.T2), "T3" => PostAvg(r => r.T3),
                                "T4" => PostAvg(r => r.T4), "T5" => PostAvg(r => r.T5), "T6" => PostAvg(r => r.T6),
                                _ => PostAvg(r => r.T7)
                            };
                            cells[postCells[i]] = v.ToString("F1", CultureInfo.InvariantCulture);
                        }
                        cells["F20"] = MeanFive(cells, "D19", "E19", "F19", "G19", "H19");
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
                        block[i, 2] = Num(r.T1); block[i, 3] = Num(r.T2); block[i, 4] = Num(r.T3);
                        block[i, 5] = Num(r.T4); block[i, 6] = Num(r.T5); block[i, 7] = Num(r.T6);
                        block[i, 8] = Num(r.T7); block[i, 9] = Num(r.WaterIn); block[i, 10] = Num(r.WaterOut);
                        block[i, 11] = Num(r.WaterRate); block[i, 12] = Num(r.HeatRate);
                        block[i, 13] = Num(r.HeatFlux); block[i, 14] = Num(r.PressureKpa);
                        block[i, 15] = Num(r.FluidTemp); block[i, 16] = Num(r.Flow);
                    }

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
                        try
                        {
                            foreach (dynamic co in wsRpt.ChartObjects())
                            {
                                dynamic ch = co.Chart;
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
                                // 7 条曲线的温度图图例挪到右侧竖排，别压住曲线
                                if ((int)ch.SeriesCollection().Count >= 6)
                                    try { ch.Legend.Position = -4152; } catch { }
                            }
                        }
                        catch (Exception ex) { LogSafe("报告图表修正跳过：" + ex.Message); }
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
        // 3) 热流校准报告（不套模板，页面自己搭）：
        //    报告页 = 抬头 + 基本信息 + 检测信息 + 各测点平均值（0 当假值不参与）；
        //    原始数据页 = 测试秒 + 8 个水量物理量 + 记录时刻（不含热电偶）；
        //    隐藏页“曲线数据” = 每 5/10 秒一个块均值，给进口/出口水温两条折线当数据源。
        //    对应 make_report.ps1 的 $Mode -eq 'heatreport' 分支。
        // ------------------------------------------------------------------
        public Task<(bool Ok, string Error)> WriteHeatReportAsync(
            IReadOnlyList<SampleRow> rows, string outPath, string mode,
            IReadOnlyDictionary<string, string> basicMap, IReadOnlyDictionary<string, string> testMap, string iniPath)
        {
            return ExecuteAsync(() =>
            {
                dynamic? wb = null;
                try
                {
                    int n = rows.Count;
                    var ini = IniValues(iniPath);
                    string IniOr(string key, string dflt) =>
                        ini.TryGetValue(key, out var s) && s.Length > 0 ? s : dflt;
                    string BasicOr(string key, string dflt) =>
                        basicMap.TryGetValue(key, out var s) ? (s ?? "").Trim() : IniOr(key, dflt);
                    string TiOr(string key) => testMap.TryGetValue(key, out var s) ? (s ?? "").Trim() : "";

                    var fields = new (string Head, Func<SampleRow, double> Get)[]
                    {
                        ("进口水温，℃", r => r.WaterIn), ("出口水温，℃", r => r.WaterOut),
                        ("水流量，L/min", r => r.WaterRate), ("热流速率，W", r => r.HeatRate),
                        ("热通量，kW/m2", r => r.HeatFlux), ("流体压力，kPa", r => r.PressureKpa),
                        ("流体温度，℃", r => r.FluidTemp), ("流体流量，L/min", r => r.Flow),
                    };

                    // 各测点平均值：0 是假值，不参与平均；整列没有效值就留空
                    var avgs = new object?[fields.Length];
                    for (int c = 0; c < fields.Length; c++)
                    {
                        double sum = 0; int cnt = 0;
                        for (int i = 0; i < n; i++)
                        {
                            var v = fields[c].Get(rows[i]);
                            if (!double.IsFinite(v) || v == 0) continue;
                            sum += v; cnt++;
                        }
                        avgs[c] = cnt > 0 ? sum / cnt : null;
                    }

                    double fireSec = 300;
                    double.TryParse(IniOr("SCANSHUC40", "300"), NumberStyles.Float, CultureInfo.InvariantCulture, out fireSec);
                    double burnMin = n > 0 ? rows[n - 1].TestSeconds / 60.0 : n / 60.0;

                    wb = NewWorkbook();
                    dynamic ws = wb.Worksheets.Item(1);
                    ws.Name = "热流校准报告";
                    dynamic wsData = wb.Worksheets.Add();
                    wsData.Name = "原始数据";
                    ws.Move(wb.Worksheets.Item(1));     // 报告页排第一，原始数据页第二
                    ws.Activate();

                    // 版式：整页宋体 10，别用默认 Calibri 11 显得又黑又重
                    ws.Cells.Font.Name = "宋体";
                    ws.Cells.Font.Size = 10;
                    ws.Range("A1:H1").Merge();
                    ws.Cells.Item(1, 1).Value2 = "热流校准报告";
                    ws.Cells.Item(1, 1).Font.Size = 14;
                    ws.Cells.Item(1, 1).Font.Bold = true;
                    ws.Cells.Item(1, 1).HorizontalAlignment = -4108;
                    ws.Rows.Item(1).RowHeight = 24;

                    // 数值能解析成数字就按数字写，样品名称这类才留文本（别让 Excel 打绿三角）
                    void WriteVal(string addr, string value)
                    {
                        var t = (value ?? "").Trim();
                        if (t.Length == 0) return;
                        if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                            ws.Range(addr).Value2 = d;
                        else
                            ws.Range(addr).Value2 = t;
                    }

                    // 基本信息三行四组：标签格 + 值跨列
                    var head3 = new (string Label, string Text, string ValAddr, string Val)[]
                    {
                        ("A2", "样品名称", "B2:C2", BasicOr("SCANSHUC1", "")),
                        ("D2", "规格型号", "E2", BasicOr("SCANSHUC3", "")),
                        ("F2", "设备编号", "G2:H2", BasicOr("SCANSHUC6", "")),
                        ("A3", "报告编号", "B3:C3", BasicOr("SCANSHUC8", "")),
                        ("D3", "检测日期", "E3", BasicOr("SCANSHUC9", "")),
                        ("F3", "燃烧时长 min", "G3:H3", Math.Round(burnMin, 1).ToString("F1", CultureInfo.InvariantCulture)),
                        ("A4", "防火时间 min", "B4:C4", Math.Round(fireSec / 60.0, 1).ToString("F1", CultureInfo.InvariantCulture)),
                        ("D4", "报告数据行数", "E4", n.ToString(CultureInfo.InvariantCulture)),
                    };
                    foreach (var p in head3)
                    {
                        ws.Range(p.Label).Merge();
                        ws.Range(p.ValAddr).Merge();
                        ws.Range(p.Label).Value2 = p.Text;
                        ws.Range(p.Label).Font.Bold = true;
                        ws.Range(p.Label).HorizontalAlignment = -4108;
                        WriteVal(p.ValAddr, p.Val);
                        ws.Range(p.ValAddr).Font.Bold = false;
                        ws.Range(p.ValAddr).HorizontalAlignment = -4108;
                    }

                    // 检测信息：九项边界条件，三段一组
                    ws.Range("A6:H6").Merge();
                    ws.Range("A6").Value2 = "检测信息";
                    ws.Range("A6").Font.Bold = true;
                    ws.Range("A6").HorizontalAlignment = -4108;
                    ws.Range("A6:H6").Interior.Color = 15921906;
                    var info = new (string Label, string Text, string ValAddr, string Val)[]
                    {
                        ("A7", "燃烧器方向", "B7:C7", "水平"), ("D7", "气流速度 m/s", "E7:F7", TiOr("SCANSHUC21")), ("G7", "加速度 g", "H7", TiOr("SCANSHUC25")),
                        ("A8", "振动频率 Hz", "B8:C8", TiOr("SCANSHUC23")), ("D8", "振幅 mm", "E8:F8", TiOr("SCANSHUC24")), ("G8", "管道内径 mm", "H8", TiOr("SCANSHUC22")),
                        ("A9", "流体压力 kPa", "B9:C9", TiOr("SCANSHUC26")), ("D9", "流体流量 L/min", "E9:F9", TiOr("SCANSHUC27")), ("G9", "流体温度 ℃", "H9", TiOr("SCANSHUC28")),
                    };
                    foreach (var p in info)
                    {
                        ws.Range(p.Label).Value2 = p.Text;
                        ws.Range(p.Label).Font.Bold = true;
                        ws.Range(p.Label).HorizontalAlignment = -4108;
                        ws.Range(p.ValAddr).Merge();
                        WriteVal(p.ValAddr, p.Val);
                        ws.Range(p.ValAddr).Font.Bold = false;
                        ws.Range(p.ValAddr).HorizontalAlignment = -4108;
                    }
                    ws.Range("A10").Value2 = "水流速率 L/min";
                    ws.Range("A10").Font.Bold = true;
                    ws.Range("A10").HorizontalAlignment = -4108;
                    ws.Range("B10:C10").Merge();
                    WriteVal("B10:C10", TiOr("SCANSHUC29"));
                    ws.Range("B10:C10").HorizontalAlignment = -4108;
                    ws.Range("D10:H10").Merge();

                    // 各测点平均值表
                    ws.Range("A12:H12").Merge();
                    ws.Range("A12").Value2 = "各测点平均值";
                    ws.Range("A12").Font.Bold = true;
                    ws.Range("A12").HorizontalAlignment = -4108;
                    ws.Range("A12:H12").Interior.Color = 15921906;
                    for (int c = 0; c < fields.Length; c++)
                    {
                        var letter = (char)('A' + c);
                        dynamic hc = ws.Range(letter + "13");
                        hc.Value2 = fields[c].Head;
                        hc.Font.Bold = true;
                        hc.WrapText = true;
                        hc.HorizontalAlignment = -4108;
                        if (avgs[c] is double av)
                        {
                            dynamic vc = ws.Range(letter + "14");
                            vc.Value2 = double.Parse(av.ToString("F2", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
                            vc.HorizontalAlignment = -4108;
                        }
                    }

                    // 边框 + 行高列宽（老报告的口气）
                    foreach (var addr in new[] { "A2:H4", "A7:H10", "A12:H14" })
                    {
                        dynamic b = ws.Range(addr).Borders;
                        b.LineStyle = 1;
                        b.Weight = 2;
                    }
                    ws.Rows.Item(6).RowHeight = 18;
                    ws.Rows.Item(12).RowHeight = 18;
                    ws.Rows.Item(13).RowHeight = 28;
                    ws.Rows.Item(14).RowHeight = 22;
                    for (int c = 1; c <= 9; c++) ws.Columns.Item(c).ColumnWidth = 12;
                    ws.Columns.Item(1).ColumnWidth = 14;

                    // ---- 原始数据页 ----
                    wsData.Range("A1").Value2 = "测试秒，s";
                    for (int c = 0; c < fields.Length; c++)
                        wsData.Range(((char)('B' + c)) + "1").Value2 = fields[c].Head;
                    wsData.Range("J1").Value2 = "记录时刻";
                    wsData.Rows.Item(1).Font.Bold = true;
                    wsData.Rows.Item(1).WrapText = true;
                    wsData.Rows.Item(1).RowHeight = 34;
                    wsData.Columns.Item(10).NumberFormat = "@";

                    if (n > 0)
                    {
                        // 空值和 0 都留空格（0 是假值，别让曲线从 0 起跳）
                        var block = new object[n, 10];
                        for (int i = 0; i < n; i++)
                        {
                            var r = rows[i];
                            block[i, 0] = i + 1;
                            for (int c = 0; c < fields.Length; c++)
                            {
                                var v = fields[c].Get(r);
                                block[i, c + 1] = double.IsFinite(v) && v != 0 ? v : "";
                            }
                            block[i, 9] = Stamp(r);
                        }
                        dynamic rng = wsData.Range("A2").Resize(n, 10);
                        rng.Value2 = block;
                    }
                    wsData.Columns.Item(1).ColumnWidth = 10;
                    for (int c = 2; c <= fields.Length + 1; c++) wsData.Columns.Item(c).ColumnWidth = 13;
                    wsData.Columns.Item(10).ColumnWidth = 22;

                    // ---- 曲线：进口 / 出口水温两条折线 ----
                    ws.Range("A16:H16").Merge();
                    ws.Range("A16").Value2 = "进口 / 出口水温 曲线";
                    ws.Range("A16").Font.Bold = true;
                    ws.Range("A16").HorizontalAlignment = -4108;
                    ws.Range("A16:H16").Interior.Color = 15921906;
                    ws.Rows.Item(16).RowHeight = 18;

                    // 绘图数据：1 秒 1 点太“皱”，按块均值降采样（短数据用原值）
                    int stepSec = n <= 120 ? 1 : (n <= 400 ? 5 : 10);
                    int mPts = (int)Math.Ceiling(n / (double)stepSec);
                    if (mPts < 1) mPts = 1;
                    var cv = new object[mPts, 3];
                    for (int i = 0; i < mPts; i++)
                    {
                        int s0 = i * stepSec, s1 = Math.Min(n - 1, s0 + stepSec - 1);
                        double s1Sum = 0, s2Sum = 0; int c1 = 0, c2 = 0;
                        for (int k = s0; k <= s1 && k < n; k++)
                        {
                            var a = rows[k].WaterIn; var b2 = rows[k].WaterOut;
                            if (double.IsFinite(a) && a != 0) { s1Sum += a; c1++; }
                            if (double.IsFinite(b2) && b2 != 0) { s2Sum += b2; c2++; }
                        }
                        cv[i, 0] = (double)(s0 + 1);
                        cv[i, 1] = c1 > 0 ? s1Sum / c1 : "";
                        cv[i, 2] = c2 > 0 ? s2Sum / c2 : "";
                    }

                    dynamic wsCurve = wb.Worksheets.Add();
                    wsCurve.Name = "曲线数据";
                    // 先写表头，再把整块数据一次写到 A2:C(mPts+1)
                    wsCurve.Range("A1").Value2 = "秒";
                    wsCurve.Range("B1").Value2 = fields[0].Head;
                    wsCurve.Range("C1").Value2 = fields[1].Head;
                    dynamic body = wsCurve.Range("A2").Resize(mPts, 3);
                    body.Value2 = cv;
                    wsCurve.Visible = 0;                       // 只给图表当数据源
                    wsCurve.Move(wsData);

                    // 散点图源数据要连 A 列（秒）一起给：第一列当 X，后两列各成一条系列
                    dynamic rngChart = wsCurve.Range(string.Format(CultureInfo.InvariantCulture, "A1:C{0}", mPts + 1));
                    dynamic rngXAxis = wsCurve.Range(string.Format(CultureInfo.InvariantCulture, "A2:A{0}", mPts + 1));
                    double chartTop = (double)ws.Range("A17").Top;
                    double chartLeft = (double)ws.Range("A1").Left;
                    double chartW = (double)ws.Range("A1:H1").Width;
                    dynamic shp = ws.Shapes.AddChart2(-1, 73, chartLeft, chartTop, chartW, 360);  // 73 = 平滑散点线、无点标记
                    dynamic ch = shp.Chart;
                    ch.SetSourceData(rngChart, 2);
                    for (int si = 1; si <= (int)ch.SeriesCollection().Count; si++)
                    {
                        dynamic sr = ch.SeriesCollection(si);
                        sr.XValues = rngXAxis;
                        try
                        {
                            sr.Format.Line.Weight = 1.25;
                            sr.MarkerStyle = -4142;
                            sr.Smooth = true;               // 平滑线，1 秒 1 点连折线看着“皱”
                        }
                        catch { }
                    }
                    ch.HasTitle = true;
                    ch.ChartTitle.Text = "进口 / 出口水温";
                    try { ch.ChartTitle.Font.Size = 10; ch.ChartTitle.Font.Bold = true; } catch { }
                    ch.Axes(1).HasTitle = true;
                    ch.Axes(1).AxisTitle.Text = "测试时间 (s)";
                    ch.Axes(2).HasTitle = true;
                    ch.Axes(2).AxisTitle.Text = "℃";
                    try { ch.Axes(1).AxisTitle.Font.Size = 9; ch.Axes(2).AxisTitle.Font.Size = 9; } catch { }

                    // X 轴（散点图 X 是数值轴）：1 秒到 n 秒，短数据 10 秒一档，长数据 50 秒一档
                    int xUnit = n <= 120 ? 10 : 50;
                    try { ch.Axes(1).TickLabelPosition = -4134; } catch { }
                    try { ch.Axes(1).MajorTickMark = -4132; } catch { }
                    try
                    {
                        ch.Axes(1).TickLabels.Font.Size = 8;
                        ch.Axes(1).TickLabels.Font.Name = "宋体";
                        ch.Axes(1).TickLabels.Font.Color = 0;
                    }
                    catch { }
                    try
                    {
                        ch.Axes(1).MinimumScale = 1;
                        ch.Axes(1).MaximumScale = Math.Max(1, n);
                        ch.Axes(1).MajorUnit = xUnit;
                        ch.Axes(1).HasMajorGridlines = false;
                    }
                    catch { }

                    // Y 轴：按实测水温定上下限（取整各留 1 度，最上面的刻度不会被图边切掉）
                    double lo = 1e9, hi = -1e9;
                    for (int i = 0; i < n; i++)
                    {
                        foreach (var v in new[] { rows[i].WaterIn, rows[i].WaterOut })
                        {
                            if (!double.IsFinite(v) || v == 0) continue;
                            if (v < lo) lo = v;
                            if (v > hi) hi = v;
                        }
                    }
                    if (lo > hi) { lo = 22; hi = 26; }
                    double axLo = Math.Floor(lo) - 1, axHi = Math.Ceiling(hi) + 1;
                    int axUnit = (axHi - axLo) <= 8 ? 1 : 2;
                    try
                    {
                        ch.Axes(2).MinimumScale = axLo;
                        ch.Axes(2).MaximumScale = axHi;
                        ch.Axes(2).MajorUnit = axUnit;
                    }
                    catch { }
                    try
                    {
                        ch.Axes(2).TickLabels.Font.Size = 8;
                        ch.Axes(2).TickLabels.Font.Name = "宋体";
                        ch.Axes(2).HasMajorGridlines = true;
                        ch.Axes(2).MajorGridlines.Format.Line.ForeColor.RGB = 15132390;   // #E6E6E6 浅灰
                        ch.Axes(2).MajorGridlines.Format.Line.Weight = 0.75;
                    }
                    catch { }
                    try { ch.HasLegend = true; ch.Legend.Position = -4152; } catch { }   // 图例放右侧，别压刻度
                    try { ch.Legend.Font.Size = 9; } catch { }

                    var dir = Path.GetDirectoryName(outPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    if (File.Exists(outPath)) File.Delete(outPath);
                    wb.SaveAs(outPath, 51);
                    wb.Close(false);
                    wb = null;
                    return (true, "");
                }
                catch (Exception ex)
                {
                    try { if (wb != null) wb.Close(false); } catch { }
                    return (false, ex.ToString());
                }
            });
        }

        // ------------------------------------------------------------------
        // 工具
        // ------------------------------------------------------------------

        /// <summary>写进 Excel 的数值：没有效值（NaN/∞）给空字符串，别让 Excel 显示 #NUM!。</summary>
        private static object Num(double v) => double.IsFinite(v) ? v : "";

        /// <summary>第一列“时间”：日期 + 时刻，原样照抄（与 ps1 的 "$TDATE $clock" 一致；
        /// 没有时刻的行就留空，不要用测试秒去顶替）。</summary>
        private static string Stamp(SampleRow r) => ((r.Date ?? "") + " " + (r.Time ?? "")).Trim();

        /// <summary>T2..T6 的平均，用于 F15 / F20；cells 里存的是 F1 字符串。</summary>
        private static string MeanFive(Dictionary<string, object?> cells, params string[] keys)
        {
            double sum = 0;
            foreach (var k in keys)
                if (cells.TryGetValue(k, out var o) && o is string s &&
                    double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                    sum += d;
            return (sum / keys.Length).ToString("F1", CultureInfo.InvariantCulture);
        }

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
