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
    /// 校准测试（热电偶 + 热流合并）：一条 CAL 流程、一张 CalRows 表。
    /// 热电偶段烧完弹窗问「继续热流校准 / 回原点」，选继续就跑热流段，跑完自动回原点。
    /// </summary>
    public partial class PageThermoCal : Page
    {
        private const string FlowId = "CAL";
        private string _item = "hose";

        public PageThermoCal()
        {
            InitializeComponent();
            Loaded += (_, _) =>
            {
                var it = Nav.Get("item");
                _item = string.IsNullOrEmpty(it) ? "hose" : it;
                if (DataContext is MainViewModel vm)
                {
                    vm.SetActiveRows("cal");
                    // 表格永远停在最后一行：新数据一到就把滚动条拉到最底部。
                    vm.CalRows.CollectionChanged -= RowsChanged;
                    vm.CalRows.CollectionChanged += RowsChanged;
                }
            };
        }

        /// <summary>新行一进来就把表格滚到最新一行，滚动条始终贴底（和样品测试页同一套做法）。</summary>
        private void RowsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (e.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Add) return;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                var items = SampleGrid.Items;
                if (items.Count > 0) SampleGrid.ScrollIntoView(items[items.Count - 1]);
            }), System.Windows.Threading.DispatcherPriority.Background);
        }

        // 「继续热流校准 / 回原点」的弹窗已移到 MainWindow（全工程只订阅一次），
        // 不再挂在页面上：页面每次导航都 new 实例，旧实例不退订就会弹两个框。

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
                // 先把关（WPF 这一层）：另一条流程（样品测试）还在跑时，连"清表 / 清平均值"
                // 都不许做，否则会把那条流程正在用的表格和冻结平均值一起清掉。
                if (TestFlowEngine.Instance.IsBusy)
                {
                    var busy = Localization.Lang.Pick(
                        "启动被拒绝：另一条试验流程（样品测试）还没结束。请等它跑完或先停止，再来做热电偶校准。",
                        "Start refused: the other test flow is still running. Wait for it to finish or stop it first.");
                    vm.AppendLog(busy);
                    Hmi.Themes.MessageDialog.Show(Window.GetWindow(this), Localization.Lang.Pick("试验流程", "Test flow"),
                busy, Hmi.Themes.DialogKind.Warning, Localization.Lang.Pick("确定", "OK"));
                    return;
                }

                vm.ResetAverages();          // 新一次试验：清掉上一轮冻结的 2 分钟平均值
                vm.CalRows.Clear();
                vm.SetActiveRows("cal");
                var result = await CoreApi.RunAsync(() =>
                {
                    var testStarted = TestFlowEngine.Instance.Start(FlowId, vm, out var testDetail);
                    return (testStarted, testDetail);
                });
                if (!IsLoaded) return;
                vm.ReportArmed = false;
                vm.AppendLog(result.testStarted ? $"开始试验：{result.testDetail}" : $"开始试验失败：{result.testDetail}");
                if (result.testStarted)
                    vm.AppendLog("定位到位后按秒记录整表数据（热电偶段 / 热流段同一张表，中间插分隔行）；回原点或关火后自动导出数据表 + 检测报告。");
                else
                    Hmi.Themes.MessageDialog.Show(Window.GetWindow(this), Localization.Lang.Pick("试验流程", "Test flow"),
                result.testDetail, Hmi.Themes.DialogKind.Warning, Localization.Lang.Pick("确定", "OK"));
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
                CondResult.Foreground = Hmi.Themes.ThemeBrushes.Get("Error.State.Brush");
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
                CondResult.Foreground = Hmi.Themes.ThemeBrushes.Get("Gray.Text.Brush");
                CondResult.Text = Localization.Lang.Pick(
                    "已保存 " + result.count + " 项到 Ui\\config\\IniSetting.ini。",
                    "Saved " + result.count + " item(s) to Ui\\config\\IniSetting.ini.");
                vm.AppendLog("试验边界条件已保存：" + result.detail);
            }
            else
            {
                CondResult.Foreground = Hmi.Themes.ThemeBrushes.Get("Error.State.Brush");
                CondResult.Text = Localization.Lang.Pick("保存失败：" + result.detail, "Save failed: " + result.detail);
                vm.AppendLog("试验边界条件保存失败：" + result.detail);
            }
        }

        private void GoBack(object s, RoutedEventArgs e) => Nav.Go(this, "PageForm1A", "item=" + _item);
    }
}
