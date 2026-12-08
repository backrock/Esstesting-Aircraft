using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using WpfAppUI.Interop;
using WpfAppUI.ViewModels;
using WpfAppUI.Navigation;
using WpfAppUI.Services;

namespace WpfAppUI.Views
{
    /// <summary>
    /// 热电偶校准：独立页面，只写本页 ThermoRows，不与样品测试/热流校准共用表格。
    /// </summary>
    public partial class PageThermoCal : Page
    {
        private const string FlowId = "TEMP_CAL";
        private string _item = "hose";

        public PageThermoCal()
        {
            InitializeComponent();
            Loaded += (_, _) =>
            {
                var it = Nav.Get("item");
                _item = string.IsNullOrEmpty(it) ? "hose" : it;
                if (DataContext is MainViewModel vm) vm.SetActiveRows("thermo");
            };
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
        private async void Origin(object s, RoutedEventArgs e)
        {
            if (TestFlowEngine.Instance.RequestStop())
            {
                if (DataContext is MainViewModel vm) vm.AppendLog("流程停止：回原点");
                return;
            }
            await ActAsync((Button)s, "STOP_TEST", "回原点", true);
        }

        private async void StartTest(object s, RoutedEventArgs e)
        {
            if (DataContext is not MainViewModel vm) return;
            await UiCommandRunner.RunAsync((Button)s, vm, async () =>
            {
                vm.ThermoRows.Clear();
                vm.SetActiveRows("thermo");
                var result = await CoreApi.RunAsync(() =>
                {
                    var testStarted = TestFlowEngine.Instance.Start(FlowId, vm, out var testDetail);
                    return (testStarted, testDetail);
                });
                if (!IsLoaded) return;
                vm.ReportArmed = false;
                vm.AppendLog(result.testStarted ? $"开始试验：{result.testDetail}" : $"开始试验失败：{result.testDetail}");
                if (result.testStarted)
                    vm.AppendLog("到位后开始按秒记录 T1~T7；回原点或关火后自动导出本页 Excel（不出检测报告）。");
            });
        }

        /// <summary>手动导出按钮已取消：导出全自动，这里只把产物目录打开给人看。</summary>
        private async void OpenReport(object s, RoutedEventArgs e)
        {
            if (DataContext is not MainViewModel vm) return;
            await UiCommandRunner.RunAsync((Button)s, vm, () =>
            {
                var ok = ReportService.OpenFolder(ReportService.DataDir, out var detail);
                vm.AppendLog(ok ? "已打开数据表目录：" + detail : "打开数据表目录失败：" + detail);
                return Task.CompletedTask;
            });
        }

        private async void BtnSaveConditions_Click(object s, RoutedEventArgs e)
        {
            if (DataContext is not MainViewModel vm) return;
            await UiCommandRunner.RunAsync((Button)s, vm, () => SaveConditionsAsync(vm));
        }

        private async Task SaveConditionsAsync(MainViewModel vm)
        {
            // 与样品测试页共用同一份边界条件：校验和写盘都走 TestConditions，
            // 不再从本页 TextBox 取值，避免三页各写一遍同一批 SCANSHUC 键。
            var error = Services.TestConditions.Validate(vm);
            if (error != null)
            {
                CondResult.Foreground = System.Windows.Media.Brushes.Firebrick;
                CondResult.Text = error;
                return;
            }

            var result = await CoreApi.RunAsync(() =>
            {
                try
                {
                    var count = Services.TestConditions.Save(vm);
                    return (saved: true, count, detail: "已写入 Ui\\config\\IniSetting.ini");
                }
                catch (Exception ex)
                {
                    return (saved: false, count: 0, detail: ex.Message);
                }
            });
            if (!IsLoaded) return;
            if (result.saved)
            {
                CondResult.Foreground = System.Windows.Media.Brushes.DimGray;
                CondResult.Text = "已保存 " + result.count + " 项到 Ui\\config\\IniSetting.ini。";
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
