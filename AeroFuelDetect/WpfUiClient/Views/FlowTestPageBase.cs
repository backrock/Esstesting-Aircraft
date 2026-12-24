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
        /// <summary>本页的数据表；没有表格的页面（样品测试改成阶段看板）返回 null，贴底逻辑自动失效。</summary>
        protected virtual DataGrid? FlowGrid => null;
        protected abstract TextBlock ConditionsText { get; }// 边界条件保存结果那行字（现在放在气泡里）
        protected abstract ObservableCollection<SampleRow> RowsOf(FlowPageVm page);
        protected abstract void OpenReportTarget(FlowPageVm page);

        // ---- 可选挂钩 ----
        protected virtual void OnPageLoaded(FlowPageVm page) { }
        protected virtual void OnConditionsSaved(FlowPageVm page) { }

        /// <summary>
        /// 保存结果气泡（子类把 XAML 里那个 Popup 交进来）。为空时退回“文字留在原位常驻”的老做法。
        /// 用气泡而不是行内文字，是为了不占布局：文字一出现会把“保存”按钮挤到左边。
        /// </summary>
        protected virtual System.Windows.Controls.Primitives.Popup? ConditionsToast => null;

        /// <summary>气泡自动收起的计时器；每次弹出都换新的，避免连点两次留下两个计时。</summary>
        private System.Windows.Threading.DispatcherTimer? _toastTimer;

        /// <summary>弹出保存结果气泡，dwell 到点自动收起；再次调用立即重置计时。</summary>
        private void ShowConditionsToast(TimeSpan dwell)
        {
            var popup = ConditionsToast;
            if (popup is null) return;
            // 连点保存时先收再开，保证气泡每次都重新出现（IsOpen 已是 true 时再置 true 不会重绘）。
            popup.IsOpen = false;
            popup.IsOpen = true;
            _toastTimer?.Stop();
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = dwell };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (ReferenceEquals(_toastTimer, timer)) _toastTimer = null;
                popup.IsOpen = false;
            };
            _toastTimer = timer;
            timer.Start();
        }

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
                // TEMP-SHOT 取证钩子：AFD_CAL_TAB=loc 时直接落在「定位」页签（截图用，正常不设该变量）
                if (FindName("LocBody") is UIElement && Environment.GetEnvironmentVariable("AFD_CAL_TAB") == "loc")
                    SelectCalTab(true);
            };
            Unloaded += (_, _) =>
            {
                if (DataContext is FlowPageVm page) RowsOf(page).CollectionChanged -= RowsChanged;
                // 离开页面时把还在显示的气泡连计时一起收掉，免得气泡飘在别的页上。
                _toastTimer?.Stop();
                _toastTimer = null;
                if (ConditionsToast is { } toast) toast.IsOpen = false;
            };
        }

        private void RowsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (e.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Add) return;
            var grid = FlowGrid;
            if (grid is null) return;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                var items = grid.Items;
                if (items.Count > 0) grid.ScrollIntoView(items[items.Count - 1]);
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

        // ---- 单按钮版（样品测试页用）：按钮文字就是当前状态，点一下切到相反状态 ----
        // 判据一律用 DM001A 的回读（Out1/Out2/Out3），不用“上一次点了什么”：
        // 回读是通 → 发关（走安全队列）；回读是断 → 发开。回读每秒刷一次，文字跟它走。
        protected async void GasToggle(object s, RoutedEventArgs e)
        {
            var on = AppHost.Current.Status.Out1;
            await ActAsync((Button)s, on ? "OUT1_OFF" : "OUT1_ON", on ? "供气 关" : "供气 开", on);
        }

        protected async void IgniteToggle(object s, RoutedEventArgs e)
        {
            var on = AppHost.Current.Status.Out2;
            await ActAsync((Button)s, on ? "OUT2_OFF" : "OUT2_ON", on ? "点火 关" : "点火 开", on);
        }

        protected async void OilToggle(object s, RoutedEventArgs e)
        {
            var on = AppHost.Current.Status.Out3;
            await ActAsync((Button)s, on ? "OUT3_OFF" : "OUT3_ON", on ? "喷油 关" : "喷油 开", on);
        }

        /// <summary>
        /// 停止按钮：只把本页的自动流程终止掉，不发任何 PLC 指令（与旧工程的停止按钮同义）。
        /// 设备停在原地，火/供油如仍开着，由操作员另行处理。
        /// </summary>
        protected void StopTest(object s, RoutedEventArgs e)
        {
            if (AppHost.Current.Engine.RequestStop(sendStopCommand: false))
            {
                AppHost.Current.Status.AppendLog("流程已终止（未下发停止指令，设备保持当前状态）");
                return;
            }
            AppHost.Current.Status.AppendLog("流程已终止：当前没有在跑的试验");
        }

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
                // 2026-12-17：开始试验就立刻允许保存。原来这里先关、等“进入试验段”才开，
                // 导致开试验后马上停止（还没进段）时一行都不存；现在只要这一轮产生过数据就落 Excel。
                // 同时复位本轮结算标记，否则上一轮的结算会把这一轮导出挡掉。
                AppHost.Current.Bridge.BeginSettlementRound();
                page.Flows.ReportArmed = result.testStarted;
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
            await AppHost.Current.Ui.RunAsync((Button)s, AppHost.Current.Status, async () =>
            {
                // 导出在进程内跑（直接调 Excel COM，一两秒）。极少数没落完就点进来时，
                // 先给一句“正在生成报告”，等它落完再打开目录，免得目录里看着是空的。
                var saver = AppHost.Current.Saver;
                if (saver.IsBusy)
                {
                    AppHost.Current.Status.AppendLog("正在生成报告，请稍候……生成完成后自动打开报告目录。");
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    while (saver.IsBusy && sw.Elapsed < TimeSpan.FromSeconds(10))
                        await Task.Delay(200);
                    if (!IsLoaded) return;
                    AppHost.Current.Status.AppendLog(saver.IsBusy
                        ? "报告仍在生成（Excel 落盘较慢），稍后可在报告目录查看。"
                        : "报告已生成，已打开报告目录。");
                }
                OpenReportTarget(page);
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
            // 2026-12-23：九个边界条件框已移到“基本信息”页，本页只校验流程时长，不校验那九项。
            var error = Services.TestConditions.Validate(page.Cond, checkBoundary: false);
            if (error != null)
            {
                ConditionsText.Foreground = Hmi.Themes.ThemeBrushes.Get("Error.State.Brush");
                ConditionsText.Text = error;
                ShowConditionsToast(TimeSpan.FromSeconds(3));   // 失败留 3 秒，够看清原因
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
                ShowConditionsToast(TimeSpan.FromSeconds(1.8)); // 成功只闪一下就走
                AppHost.Current.Status.AppendLog("试验边界条件已保存：" + result.detail);
                OnConditionsSaved(page);
            }
            else
            {
                ConditionsText.Foreground = Hmi.Themes.ThemeBrushes.Get("Error.State.Brush");
                ConditionsText.Text = Localization.Lang.Pick("保存失败：" + result.detail, "Save failed: " + result.detail);
                ShowConditionsToast(TimeSpan.FromSeconds(3));   // 失败留 3 秒
                AppHost.Current.Status.AppendLog("试验边界条件保存失败：" + result.detail);
            }
        }

        protected void GoBack(object s, RoutedEventArgs e) => AppHost.Current.Nav.Go(this, "PageRunList", "item=" + _item);

        // ---- 页签：校准 ｜ 定位（2026-12-24 批 6-4）----
        // 校准页顶部两个页签，切到「定位」时把校准正文收起来、露出同一块定位面板
        // （Controls\LocationPanel，与定位页是同一个控件、同一份坐标）。流程本体一条没动。
        protected void TabCal_Click(object s, RoutedEventArgs e) => SelectCalTab(false);
        protected void TabLoc_Click(object s, RoutedEventArgs e) => SelectCalTab(true);

        private void SelectCalTab(bool loc)
        {
            if (FindName("CalBody") is UIElement cal)
                cal.Visibility = loc ? Visibility.Collapsed : Visibility.Visible;
            if (FindName("LocBody") is UIElement panel)
                panel.Visibility = loc ? Visibility.Visible : Visibility.Collapsed;
            if (FindName("TabCal") is Button calTab && FindName("TabLoc") is Button locTab)
            {
                calTab.Style = (Style)FindResource(loc ? "UiBtnGhost" : "UiBtnPrimary");
                locTab.Style = (Style)FindResource(loc ? "UiBtnPrimary" : "UiBtnGhost");
            }
        }
    }
}
