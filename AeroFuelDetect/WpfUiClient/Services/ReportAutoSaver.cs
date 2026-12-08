using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Services
{
    /// <summary>
    /// 试验停止即自动导出，不再需要人点按钮：
    ///   数据来源 = 界面每秒平均追加的那份行（vm.ActiveRows），不读 C++ 的任何 CSV。
    ///   热电偶校准 / 热流校准 → 只出本页 Excel（时间 + 本页那几列）。
    ///   样品测试 → 完整跑完（流程 Done）才出检测报告 + 数据 Excel；中途停止/关火/异常只出数据 Excel。
    /// 触发点有三个：流程结束、回原点、手动关火（都由 CoreBridge / TestFlowEngine 送进来）。
    /// </summary>
    public static class ReportAutoSaver
    {
        private static int _busy;

        public static void OnRunStopped(MainViewModel vm, string why = "")
        {
            if (vm is null || !vm.ReportArmed) return;
            vm.ReportArmed = false;
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;
            _ = ExportAsync(vm, why);
        }

        /// <summary>
        /// 旧 Form1D 手填九项（SCANSHUC21..29）→ 检测报告。
        /// 流体压力 / 流体流量 / 流体温度三路只认曲线（网口 I/O 模块实测）；
        /// 曲线没值（断线、通道无效）回落到界面手填，再没值就留空。
        /// 不从 PLC 50 字块取（那三个字旧工程就没当温度/流量用）。ini 里的手填值照旧保留不删。
        /// </summary>
        private static Dictionary<string, string> BuildTestInfo(MainViewModel vm)
        {
            static string T(string? s) => string.IsNullOrWhiteSpace(s) ? "" : s!.Trim();
            static string Curve(double v, string fmt) =>
                double.IsFinite(v) && Math.Abs(v) > 1e-9 ? v.ToString(fmt, CultureInfo.InvariantCulture) : "";

            // 26 流体压力：曲线是 bar，报告字段写 kPa（与表格列一致）。
            var press = Curve(vm.TrendP * 100.0, "F0");
            if (press.Length == 0) press = T(vm.BC6);
            // 28 流体温度：曲线 ℃。
            var temp = Curve(vm.TrendT, "F1");
            if (temp.Length == 0) temp = T(vm.BC8);
            // 27 流体流量：曲线 L/min。
            var flow = Curve(vm.TrendF, "F2");
            if (flow.Length == 0) flow = T(vm.BC7);

            return new Dictionary<string, string>
            {
                ["SCANSHUC21"] = T(vm.BC1),        // 气流速度 m/s
                ["SCANSHUC22"] = T(vm.BC2),        // 管道内径 mm
                ["SCANSHUC23"] = T(vm.BC3),        // 振动频率 Hz
                ["SCANSHUC24"] = T(vm.BC4),        // 振幅 mm
                ["SCANSHUC25"] = T(vm.BC5),        // 加速度 g
                ["SCANSHUC26"] = press,            // 流体压力 kPa（曲线实测）
                ["SCANSHUC27"] = flow,             // 流体流量 L/min（曲线实测）
                ["SCANSHUC28"] = temp,             // 流体温度 ℃（曲线实测）
                ["SCANSHUC29"] = T(vm.BC9)         // 水流速率 L/min（设定值，PLC 无对应字）
            };
        }

        private static async Task ExportAsync(MainViewModel vm, string why)
        {
            try
            {
                var mode = vm.ActiveReportMode;
                var rows = vm.ActiveRows.ToList();
                if (rows.Count == 0)
                {
                    vm.AppendLog("试验结束（" + why + "）：本段没有采到数据行，不出文件。");
                    return;
                }

                var flowId = mode == "thermo" ? "TEMP_CAL" : mode == "heat" ? "HEATFLUX_CAL" : "MAIN";
                var fullSuccess = TestFlowEngine.Instance.GetState(flowId).Phase == TestFlowPhase.Done;

                vm.AppendLog($"试验结束（{why}）：本段 {rows.Count} 行，开始导出…");

                // 1) 数据 Excel：三个页面都出（样品页用 17 列纯数据表，字段与检测报告原始数据页一致）
                var tableMode = mode == "sample" ? "data" : mode;
                var table = await Task.Run(() => ReportService.ExportTable(rows, tableMode));
                vm.AppendLog(table.Ok ? "Excel 已导出：" + table.Path : "Excel 导出失败：" + table.Error);

                // 2) 检测报告：只有样品测试、且流程完整跑完才出
                if (mode == "sample")
                {
                    if (fullSuccess)
                    {
                        var report = await Task.Run(() => ReportService.GenerateReport(rows, vm.BasicInfo, BuildTestInfo(vm)));
                        vm.AppendLog(report.Ok ? "检测报告已生成：" + report.Path : "检测报告生成失败：" + report.Error);
                    }
                    else
                    {
                        vm.AppendLog("本次没有完整跑完（停止 / 关火 / 异常），按口径只出 Excel 数据，不出检测报告。");
                    }
                }
            }
            catch (Exception ex)
            {
                vm.AppendLog("自动导出失败：" + ex.Message);
            }
            finally
            {
                Volatile.Write(ref _busy, 0);
            }
        }
    }
}
