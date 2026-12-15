using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using WpfAppUI.Interop;
using WpfAppUI.Navigation;
using WpfAppUI.Services;
using WpfAppUI.ViewModels;
using WpfAppUI.ViewModels.Pages;

namespace WpfAppUI.Views
{
    /// <summary>
    /// 两条自动化试验页的公共骨架：按钮 → 动作 → 日志 → 失败提示、表格贴底、回原点、
    /// 开始试验的双边把关、边界条件保存、打开产物目录、返回。
    /// 相同的东西只实现一次；差异由子类用几行声明（流程标识、表集合、控件引用、文案）。
    ///
    /// 注意：这**不是**把两条流程合成一条 —— 两条流程各有自己的 ID、自己的表、
    /// 自己的 FlowTable 和报告口径，互斥仍由引擎把关；这里只共享“页面壳子”的代码。
    /// 页面数据只经 FlowPageVm 拿（Live/Avg/Cond/Flows/Status 五个窄模型的引用），
    /// 不再有任何“外壳 VM”或转发层。
    /// </summary>
    public abstract class FlowTestPageBase : Page
    {
        private string _item = "hose";

        // ---- 子类必须声明的差异 ----
        protected abstract string FlowId { get; }          // MAIN / CAL
        protected abstract string ViewMode { get; }        // sample / cal：只用于切显示
        protected abstract string SelfName { get; }        // 本页叫什么（弹窗文案用）
        protected abstract string OtherName { get; }       // 另一条流程叫什么
        protected abstract string StartHint { get; }       // 启动成功后的说明
        protected abstract DataGrid FlowGrid { get; }       // 本页的数据表
        protected abstract TextBlock ConditionsText { get; }// 边界条件保存结果那一行字
        protected abstract ObservableCollection<SampleRow> RowsOf(FlowPageVm page);
        protected abstract void OpenReportTarget(FlowPageVm page);

        // ---- 可选挂钩 ----
        protected virtual void OnPageLoaded(FlowPageVm page) { }
        protected virtual void OnConditionsSaved(FlowPageVm page) { }

        protected FlowPageVm? Vm => DataContext as FlowPageVm;

        /// <summary>在子类的构造函数里 InitializeComponent() 之后调用一次。</summary>
        protected void HookPageLifecycle()
        {
            Loaded += (_, _) =>
            {
                var it = AppHost.Current.Nav.Get("item");
                _item = string.IsNullOrEmpty(it) ? "hose" : it;
                if (DataContext is not FlowPageVm page) return;
                page.Flows.SetActiveRows(ViewMode);
                // 表格永远停在最后一行：新数据一到就把滚动条拉到最底部。
                var rows = RowsOf(page);
                rows.CollectionChanged -= RowsChanged;
                rows.CollectionChanged += RowsChanged;
                OnPageLoaded(page);
            };
            Unloaded += (_, _) =>
            {
                if (DataContext is FlowPageVm page) RowsOf(page).CollectionChanged -= RowsChanged;
            };
        }

        private void RowsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (e.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Add) return;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                var items = FlowGrid.Items;
                if (items.Count > 0) FlowGrid.ScrollIntoView(items[items.Count - 1]);
            }), System.Windows.Threading.DispatcherPriority.Background);
        }

        /// <summary>一个按钮动作：抢命令槽 → 提交动作 → 写日志 → 失败时占状态栏 5 秒。</summary>
        private Task<bool> ActAsync(Button button, string act, string label, bool safetyCommand = false)
        {
            return AppHost.Current.Ui.RunAsync(button, AppHost.Current.Status, async () =>
            {
                var result = await AppHost.Current.Core.SubmitActionAsync(act, null, 15000);
                if (!IsLoaded) return;
                var (ok, detail) = result;
                var text = ok ? $"{label}：{detail}" : $"{label} 失败：{detail}";
                AppHost.Current.Status.AppendLog(text);
                // 失败同时占状态栏 5 秒（ShowMessage 自带清屏），成功不打扰状态栏。
                if (!ok) AppHost.Current.Nav.Host?.ShowMessage(text);
            }, safetyCommand);
        }

        // 供 XAML 直接绑定的处理函数（方法名与两个页面的 XAML 保持一致）。
        protected async void GasOn(object s, RoutedEventArgs e) => await ActAsync((Button)s, "OUT1_ON", "供气 开");
        protected async void GasOff(object s, RoutedEventArgs e) => await ActAsync((Button)s, "OUT1_OFF", "供气 关", true);
        protected async void IgniteOn(object s, RoutedEventArgs e) => await ActAsync((Button)s, "OUT2_ON", "点火 开");
        protected async void IgniteOff(object s, RoutedEventArgs e) => await ActAsync((Button)s, "OUT2_OFF", "点火 关", true);
        protected async void OilOn(object s, RoutedEventArgs e) => await ActAsync((Button)s, "OUT3_ON", "喷油 开");
        protected async void OilOff(object s, RoutedEventArgs e) => await ActAsync((Button)s, "OUT3_OFF", "喷油 关", true);

        protected async void Origin(object s, RoutedEventArgs e)
        {
            // 流程在跑 → 先停流程；没有流程 → 发 STOP_TEST（安全队列，300 ms）。
            if (AppHost.Current.Engine.RequestStop())
            {
                AppHost.Current.Status.AppendLog("流程停止：回原点");
                return;
            }
            await ActAsync((Button)s, "STOP_TEST", "回原点", true);
        }

        protected async void StartTest(object s, RoutedEventArgs e)
        {
            var page = Vm;
            if (page is null) return;
            await AppHost.Current.Ui.RunAsync((Button)s, AppHost.Current.Status, async () =>
            {
                // 先把关（WPF 这一层）：另一条流程还在跑时，连"清表 / 清平均值"都不许做，
                // 否则会把那条流程正在用的表格和冻结平均值一起清掉。
                if (AppHost.Current.Engine.IsBusy)
                {
                    var busy = Localization.Lang.Pick(
                        $"启动被拒绝：另一条试验流程（{OtherName}）还没结束。请等它跑完或先停止，再来做{SelfName}。",
                        "Start refused: the other test flow is still running. Wait for it to finish or stop it first.");
                    AppHost.Current.Status.AppendLog(busy);
                    Hmi.Themes.MessageDialog.Show(Window.GetWindow(this), Localization.Lang.Pick("试验流程", "Test flow"),
                        busy, Hmi.Themes.DialogKind.Warning, Localization.Lang.Pick("确定", "OK"));
                    return;
                }

                // “开始试验”这一刻只清本流程自己的数据：热电偶均值、顶部五格、本流程的表格。
                page.Avg.ResetAverages();
                page.Top.Reset();
                RowsOf(page).Clear();
                page.Flows.SetActiveRows(ViewMode);
                var result = await AppHost.Current.Core.RunAsync(() =>
                {
                    var testStarted = AppHost.Current.Engine.Start(FlowId, out var testDetail);
                    return (testStarted, testDetail);
                });
                if (!IsLoaded) return;
                page.Flows.ReportArmed = false;
                AppHost.Current.Status.AppendLog(result.testStarted
                    ? $"开始试验：{result.testDetail}"
                    : $"开始试验失败：{result.testDetail}");
                if (result.testStarted)
                    AppHost.Current.Status.AppendLog(StartHint);
                else
                    Hmi.Themes.MessageDialog.Show(Window.GetWindow(this), Localization.Lang.Pick("试验流程", "Test flow"),
                        result.testDetail, Hmi.Themes.DialogKind.Warning, Localization.Lang.Pick("确定", "OK"));
            });
        }

        /// <summary>手动导出按钮已取消：导出全自动，这里只把产物目录打开给人看。</summary>
        protected async void OpenReport(object s, RoutedEventArgs e)
        {
            var page = Vm;
            if (page is null) return;
            await AppHost.Current.Ui.RunAsync((Button)s, AppHost.Current.Status, () =>
            {
                OpenReportTarget(page);
                return Task.CompletedTask;
            });
        }

        protected async void BtnSaveConditions_Click(object s, RoutedEventArgs e)
        {
            var page = Vm;
            if (page is null) return;
            await AppHost.Current.Ui.RunAsync((Button)s, AppHost.Current.Status, () => SaveConditionsAsync(page));
        }

        private async Task SaveConditionsAsync(FlowPageVm page)
        {
            // 三个试验页共用同一份边界条件：校验和写盘都走 TestConditions，
            // 不再从各页 TextBox 取值，避免各写一遍同一批 SCANSHUC 键。
            var error = Services.TestConditions.Validate(page.Cond);
            if (error != null)
            {
                ConditionsText.Foreground = Hmi.Themes.ThemeBrushes.Get("Error.State.Brush");
                ConditionsText.Text = error;
                return;
            }

            var result = await AppHost.Current.Core.RunAsync(() =>
            {
                try
                {
                    var count = Services.TestConditions.Save(page.Cond);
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
                ConditionsText.Foreground = Hmi.Themes.ThemeBrushes.Get("Gray.Text.Brush");
                ConditionsText.Text = Localization.Lang.Pick(
                    "已保存 " + result.count + " 项到 Ui\\config\\IniSetting.ini。",
                    "Saved " + result.count + " item(s) to Ui\\config\\IniSetting.ini.");
                AppHost.Current.Status.AppendLog("试验边界条件已保存：" + result.detail);
                OnConditionsSaved(page);
            }
            else
            {
                ConditionsText.Foreground = Hmi.Themes.ThemeBrushes.Get("Error.State.Brush");
                ConditionsText.Text = Localization.Lang.Pick("保存失败：" + result.detail, "Save failed: " + result.detail);
                AppHost.Current.Status.AppendLog("试验边界条件保存失败：" + result.detail);
            }
        }

        protected void GoBack(object s, RoutedEventArgs e) => AppHost.Current.Nav.Go(this, "PageForm1A", "item=" + _item);
    }
}
