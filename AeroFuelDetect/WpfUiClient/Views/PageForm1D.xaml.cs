using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using WpfAppUI.Interop;
using WpfAppUI.ViewModels;
using WpfAppUI.Navigation;

namespace WpfAppUI.Views
{
    /// <summary>
    /// Original Form1D: sample test screen, now in the same three bands as the old
    /// form — 上 试验边界条件(8 个可编辑输入, SCANSHUC21..28) / 中 读取设备数据 /
    /// 下 16 列采集表（测试时间 + 1#~7# 热电偶 + 进/出水温 + 水流量 + 热流速率 +
    /// 热通量 + 流体压力 + 流体温度 + 流体流量）。Every button only sends a named
    /// action; the register and the frame are decided in C++.
    /// </summary>
    public partial class PageForm1D : Page
    {
        private string _item = "hose";

        public PageForm1D()
        {
            InitializeComponent();
            Loaded += (_, _) => { var it = Nav.Get("item"); _item = string.IsNullOrEmpty(it) ? "hose" : it; };
        }

        private Task<bool> ActAsync(Button button, string act, string label, bool safetyCommand = false)
        {
            var vm = DataContext as MainViewModel;
            if (vm is null) return Task.FromResult(false);
            return UiCommandRunner.RunAsync(button, vm, async () =>
            {
                var result = await CoreApi.RunAsync(() =>
                {
                    var ok = CoreApi.Action(act, null, out var detail);
                    return (ok, detail);
                });
                if (!IsLoaded) return;
                var (ok, detail) = result;
                vm.AppendLog(ok ? $"{label}：{detail}" : $"{label} 失败：{detail}");
            }, safetyCommand);
        }

        private async void GasOn(object s, RoutedEventArgs e) => await ActAsync((Button)s, "OUT1_ON", "供气 开");
        private async void GasOff(object s, RoutedEventArgs e) => await ActAsync((Button)s, "OUT1_OFF", "供气 关", true);
        private async void IgniteOn(object s, RoutedEventArgs e) => await ActAsync((Button)s, "OUT2_ON", "点火 开");
        private async void IgniteOff(object s, RoutedEventArgs e) => await ActAsync((Button)s, "OUT2_OFF", "点火 关", true);
        private async void OilOn(object s, RoutedEventArgs e) => await ActAsync((Button)s, "OUT3_ON", "喷油 开");
        private async void OilOff(object s, RoutedEventArgs e) => await ActAsync((Button)s, "OUT3_OFF", "喷油 关", true);
        private async void Origin(object s, RoutedEventArgs e) => await ActAsync((Button)s, "STOP_TEST", "回原点", true);

        private async void StartTest(object s, RoutedEventArgs e)
        {
            if (DataContext is not MainViewModel vm) return;
            await UiCommandRunner.RunAsync((Button)s, vm, async () =>
            {
                vm.Rows.Clear();
                var result = await CoreApi.RunAsync(() =>
                {
                    var testStarted = CoreApi.StartTest(out var testDetail);
                    var reportStarted = CoreApi.StartReport(out var csv, out var reportDetail);
                    return (testStarted, testDetail, reportStarted, csv, reportDetail);
                });
                if (!IsLoaded) return;
                vm.AppendLog(result.testStarted ? $"开始试验：{result.testDetail}" : $"开始试验失败：{result.testDetail}");
                if (result.reportStarted)
                    vm.AppendLog("报告 CSV 记录中：" + result.csv);
                else
                    vm.AppendLog("报告 CSV 没开起来：" + result.reportDetail);
            });
        }

        private async void StopTest(object s, RoutedEventArgs e)
        {
            if (DataContext is not MainViewModel vm) return;
            await UiCommandRunner.RunAsync((Button)s, vm, async () =>
            {
                var stop = await CoreApi.RunAsync(() =>
                {
                    var ok = CoreApi.StopTest(out var detail);
                    return (ok, detail);
                });
                if (!IsLoaded) return;
                var (ok, detail) = stop;
                vm.AppendLog(ok ? $"停止试验：{detail}" : $"停止试验失败：{detail}");

                var report = await CoreApi.RunAsync(() =>
                {
                    var stopped = CoreApi.StopReport(out var csv, out var reportDetail);
                    return (stopped, csv, reportDetail);
                });
                if (!report.stopped)
                {
                    vm.AppendLog("报告 CSV 停止失败：" + report.reportDetail);
                    return;
                }
                vm.AppendLog("报告 CSV 已关闭：" + report.csv);
                if (report.csv.Length == 0) return;

                // Excel COM 要几秒，放后台线程；界面不卡。填表规则与旧 Form1D 的
                // Button1_Click 一致（Sheets(2) 贴原始数据，Sheets(1) 逐格填，另存新文件）。
                vm.AppendLog("正在生成 Excel 报告…");
                var result = await Task.Run(() =>
                {
                    var mok = CoreApi.MakeReport(report.csv, out var xlsx, out var mdetail);
                    return (mok, xlsx, mdetail);
                });
                vm.AppendLog(result.mok
                    ? "Excel 报告已生成：" + result.xlsx
                    : "Excel 报告生成失败：" + result.mdetail);

                // 继续留一份记录，操作员接着手动操作也能随时再存。
                await RestartRecordAsync(vm);
            }, safetyCommand: true);
        }

        /// <summary>
        /// 手动校准 / 点火这一轮不进「试验」，也要能存一份报告：
        /// 把当前记录收起 → 生成 Excel → 立刻开下一份，不用点「开始记录」。
        /// </summary>
        private async void SaveRecord(object s, RoutedEventArgs e)
        {
            if (DataContext is not MainViewModel vm) return;
            await UiCommandRunner.RunAsync((Button)s, vm, async () =>
            {
                var report = await CoreApi.RunAsync(() =>
                {
                    var stopped = CoreApi.StopReport(out var csv, out var reportDetail);
                    return (stopped, csv, reportDetail);
                });
                if (!report.stopped)
                {
                    vm.AppendLog("收起记录失败：" + report.reportDetail);
                    return;
                }
                if (report.csv.Length == 0)
                {
                    vm.AppendLog("当前没有在记录，先点「开始试验」。");
                    return;
                }
                vm.AppendLog("记录已收起：" + report.csv);

                vm.AppendLog("正在生成 Excel 报告…");
                var result = await Task.Run(() =>
                {
                    var mok = CoreApi.MakeReport(report.csv, out var xlsx, out var mdetail);
                    return (mok, xlsx, mdetail);
                });
                vm.AppendLog(result.mok
                    ? "Excel 报告已生成：" + result.xlsx
                    : "Excel 报告生成失败：" + result.mdetail);

                await RestartRecordAsync(vm);
            });
        }

        /// <summary>开一份新的 rpt CSV，操作员接着操作时数据不会丢。</summary>
        private async Task RestartRecordAsync(MainViewModel vm)
        {
            var result = await CoreApi.RunAsync(() =>
            {
                var started = CoreApi.StartReport(out var next, out var detail);
                return (started, next, detail);
            });
            if (result.started)
                vm.AppendLog("新记录已开始：" + result.next);
            else
                vm.AppendLog("续开记录失败：" + result.detail);
        }

        /// <summary>
        /// 上段「试验边界条件」保存：8 个输入框 → IniSetting.ini [Parameter] SCANSHUC21..28。
        /// 与旧 Form1C 的 BAOCHUN3 一样，只有按保存才写盘；试验界面本身不发 PLC 指令。
        /// </summary>
        private async void BtnSaveConditions_Click(object s, RoutedEventArgs e)
        {
            if (DataContext is not MainViewModel vm) return;
            await UiCommandRunner.RunAsync((Button)s, vm, () => SaveConditionsAsync(vm));
        }

        private async Task SaveConditionsAsync(MainViewModel vm)
        {
            var boxes = new[] { Bc1, Bc2, Bc3, Bc4, Bc5, Bc6, Bc7, Bc8 };
            var names = new[]
            {
                "试件位置气流速度", "软管内径", "振动频率", "振幅",
                "加速度", "流体压力", "流量", "温度"
            };
            var kvs = new System.Collections.Generic.Dictionary<string, string>();
            for (var i = 0; i < boxes.Length; i++)
            {
                var text = boxes[i].Text.Trim();
                if (!double.TryParse(text, System.Globalization.NumberStyles.Float,
                                     System.Globalization.CultureInfo.InvariantCulture, out _))
                {
                    CondResult.Foreground = System.Windows.Media.Brushes.Firebrick;
                    CondResult.Text = names[i] + " 不是有效数字，未保存。";
                    return;
                }
                kvs["SCANSHUC" + (21 + i)] = text;
            }

            var result = await CoreApi.RunAsync(() =>
            {
                var saved = CoreApi.SaveIni(kvs, out var detail);
                return (saved, detail);
            });
            if (!IsLoaded) return;
            if (result.saved)
            {
                CondResult.Foreground = System.Windows.Media.Brushes.DimGray;
                CondResult.Text = "已保存 " + kvs.Count + " 项到 IniSetting.ini。";
                vm.AppendLog("试验边界条件已保存：" + result.detail);
            }
            else
            {
                CondResult.Foreground = System.Windows.Media.Brushes.Firebrick;
                CondResult.Text = "保存失败：" + result.detail;
                vm.AppendLog("试验边界条件保存失败：" + result.detail);
            }
        }

        private void GoBack(object s, RoutedEventArgs e) => Nav.Go(this, "PageForm1A", "item=" + _item);
    }
}
