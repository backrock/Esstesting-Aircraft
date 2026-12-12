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
    /// 样品测试（旧 Form1D）。只走完整样品测试这一条，不再用 mode 复用；
    /// 热电偶校准、热流校准各自独立页面，避免表格/流程/数据串台。
    ///
    /// 表格（SampleGrid）的规则：
    ///   - 行由 CoreBridge 按秒生成（只在试验段：温度段/热流段/样品段），本页被动接收；
    ///   - 新增行时自动 ScrollIntoView 到最后一行（进度条/最新数据始终在最底部）；
    ///   - 段与段之间插一行文字分隔（IsNote=true 的橙底加粗行），不参与平均值；
    ///   - 「查看报告」只打开固定的报告目录（ReportService.ReportDir），不判断有没有报告。
    /// </summary>
    public partial class PageForm1D : Page
    {
        private const string FlowId = "MAIN";
        private string _item = "hose";

        public PageForm1D()
        {
            InitializeComponent();
            Loaded += (_, _) =>
            {
                var it = Nav.Get("item");
                _item = string.IsNullOrEmpty(it) ? "hose" : it;
                if (DataContext is MainViewModel vm)
                {
                    vm.SetActiveRows("sample");
                    LoadConditionsFromIni(vm);
                    // 表格永远停在最后一行：新数据一到就把滚动条拉到最底部。
                    vm.SampleRows.CollectionChanged -= RowsChanged;
                    vm.SampleRows.CollectionChanged += RowsChanged;
                }
            };
            Unloaded += (_, _) =>
            {
                if (DataContext is MainViewModel vm) vm.SampleRows.CollectionChanged -= RowsChanged;
            };
        }

        private void RowsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (e.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Add) return;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                var items = SampleGrid.Items;
                if (items.Count > 0) SampleGrid.ScrollIntoView(items[items.Count - 1]);
            }), System.Windows.Threading.DispatcherPriority.Background);
        }

        /// <summary>
        /// 试验边界条件十项只在第一次进页面时从 WPF 自己的 Ui\config\IniSetting.ini 取初值；
        /// 之后以现场手填为准，C++ 的 ini 快照不再回写这些框。
        /// </summary>
        private void LoadConditionsFromIni(MainViewModel vm)
        {
            if (!string.IsNullOrWhiteSpace(vm.BC1)) return;
            // 三项试验页共用这一份边界条件，载入/保存都走 Services.TestConditions。
            Services.TestConditions.LoadInto(vm);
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
                // 先把关（WPF 这一层）：另一条流程（热电偶校准）还在跑时，连"清表 / 清平均值"
                // 都不许做，否则会把那条流程正在用的表格和冻结平均值一起清掉。
                if (TestFlowEngine.Instance.IsBusy)
                {
                    var busy = Localization.Lang.Pick(
                        "启动被拒绝：另一条试验流程（热电偶校准）还没结束。请等它跑完或先停止，再来做样品测试。",
                        "Start refused: the other test flow is still running. Wait for it to finish or stop it first.");
                    vm.AppendLog(busy);
                    Hmi.Themes.MessageDialog.Show(Window.GetWindow(this), Localization.Lang.Pick("试验流程", "Test flow"),
                busy, Hmi.Themes.DialogKind.Warning, Localization.Lang.Pick("确定", "OK"));
                    return;
                }

                vm.ResetAverages();
                vm.SampleRows.Clear();
                vm.SetActiveRows("sample");
                var result = await CoreApi.RunAsync(() =>
                {
                    var testStarted = TestFlowEngine.Instance.Start(FlowId, vm, out var testDetail);
                    return (testStarted, testDetail);
                });
                if (!IsLoaded) return;
                vm.ReportArmed = false;
                vm.AppendLog(result.testStarted ? $"开始试验：{result.testDetail}" : $"开始试验失败：{result.testDetail}");
                if (result.testStarted)
                    vm.AppendLog("到位后开始按秒记录数据；结束（回原点 / 关火）后自动导出数据表 + 检测报告。");
                else
                    Hmi.Themes.MessageDialog.Show(Window.GetWindow(this), Localization.Lang.Pick("试验流程", "Test flow"),
                result.testDetail, Hmi.Themes.DialogKind.Warning, Localization.Lang.Pick("确定", "OK"));
            });
        }

        /// <summary>手动导出按钮已取消：导出全自动，这里只把报告目录打开给人看。</summary>
        private async void OpenReport(object s, RoutedEventArgs e)
        {
            if (DataContext is not MainViewModel vm) return;
            await UiCommandRunner.RunAsync((Button)s, vm, () =>
            {
                var ok = ReportService.OpenFolder(ReportService.ReportDir, out var detail);
                vm.AppendLog(ok ? "已打开检测报告目录：" + detail : "打开检测报告目录失败：" + detail);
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
                // 样品段时长对外仍写 SCANSHUC10（分钟），基本信息页那份“防火时间”同步成四舍五入后的分钟数。
                vm.TestMinutes = Math.Max(0, (int)Math.Round(vm.SampleSeconds / 60.0, MidpointRounding.AwayFromZero));
                vm.BasicInfo.FireMinutes = vm.TestMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture);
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
