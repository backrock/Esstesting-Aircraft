using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using WpfAppUI.Controls.Ui;
using WpfAppUI.Navigation;
using WpfAppUI.Services;
using WpfAppUI.ViewModels;
using WpfAppUI.ViewModels.Pages;

namespace WpfAppUI.Views
{
    /// <summary>
    /// 旧 Form1B：十项测试基本信息。现场手填后点“保存”写回 IniSetting.ini
    /// （键 SCANSHUC1..10，语义按旧 Form1B.cs），下次启动 CoreBridge 自动带入；
    /// 报告生成时由 ReportService 取 EnvironmentViewModel.BasicInfo，直接写进 检测报告.xlsx。
    ///
    /// 2026-12-23：九项“试验边界条件”（SCANSHUC21..29）从样品测试 / 热流校准 / 热电偶校准
    /// 三页收拢到本页，所以本页的“保存”一次写两批键：基本信息 + 边界条件。
    /// 数据仍是同一份实例（AppHost.Current.Env.BasicInfo / AppHost.Current.Cond），
    /// 三个试验页只是不再显示这些框，读写通道没变。
    /// </summary>
    public partial class PageBasicInfo : Page
    {
        // 页面只持自己的 VM，运行时数据从 AppHost 的窄模型取，不再直接读窗口数据。
        
        
        private string _item = "hose";
        /// <summary>当前这条试验实例编号（由导航 run= 参数带进来；没有就是没有实例）。</summary>
        private string _runId = "";

        /// <summary>页头卡的接线器（只读填值 + 页签跳转），页面卸载时退订。</summary>
        private ExpHeadBinder? _expHead;

        public PageBasicInfo()
        {
            InitializeComponent();
            // 页面由 Nav 缓存，状态在本页自己的 VM 里，不跨页污染。
            // 本页要同时绑基本信息（BasicInfo）和边界条件（Cond）两块，见 BasicInfoPageVm。
            DataContext = new BasicInfoPageVm(AppHost.Current.Env.BasicInfo, AppHost.Current.Cond);
            Loaded += (_, _) =>
            {
                var it = AppHost.Current.Nav.Get("item");
                _item = string.IsNullOrEmpty(it) ? "hose" : it;
                _runId = AppHost.Current.Nav.Get("run");
                AdoptRun();
                SyncArchiveButton();
                if (!_runsHooked) { AppHost.Current.Runs.Changed += OnRunsChanged; _runsHooked = true; }
                // ini 载入可能晚于本页 Loaded（启动是异步的）：载入完成后再盖一次本实例的样品名称。
                AppHost.Current.Bridge.IniLoaded -= OnIniLoaded;
                AppHost.Current.Bridge.IniLoaded += OnIniLoaded;
                ExpHead.TabClicked += OnExpTab;
                _expHead?.Dispose();
                _expHead = ExpHeadBinder.Attach(ExpHead, _item, "info");
                // 检测依据的“统一成国标”已在 CoreBridge 载入 ini 时做一次（见 CoreBridge.cs），
                // 本页不再重复写值，只保证下拉回显与保存写回用的是同一份内存值。
            };
            Unloaded += (_, _) =>
            {
                ExpHead.TabClicked -= OnExpTab;
                _expHead?.Dispose();
                _expHead = null;
                AppHost.Current.Runs.Changed -= OnRunsChanged;
                _runsHooked = false;
                AppHost.Current.Bridge.IniLoaded -= OnIniLoaded;
            };
        }

        private bool _runsHooked;

        private void OnRunsChanged() => SyncArchiveButton();

        private void OnIniLoaded()
        {
            AdoptRun();
            SyncArchiveButton();
        }

        /// <summary>当前这条实例：导航带了 run= 就按编号找，没带就回到「进行中 / 草稿」那条。</summary>
        private TestRun? CurrentRun()
        {
            var runs = AppHost.Current.Runs;
            if (!string.IsNullOrEmpty(_runId))
                return runs.Items.FirstOrDefault(r => string.Equals(r.RunId, _runId, StringComparison.Ordinal));
            return runs.Current;
        }

        /// <summary>打开某条实例的信息页时，把它的样品名称带进基本信息（页头/样品字段跟这条走）。</summary>
        private void AdoptRun()
        {
            var run = CurrentRun();
            if (run is null || string.IsNullOrWhiteSpace(run.Sample)) return;
            AppHost.Current.Env.BasicInfo.SampleName = run.Sample;
        }

        /// <summary>「存档」按钮：只有未开始的草稿可点；存档后变「已存档」禁用。</summary>
        private void SyncArchiveButton()
        {
            if (ArchiveBtn is null) return;
            var run = CurrentRun();
            var canArchive = run is not null && run.Draft;
            ArchiveBtn.IsEnabled = canArchive;
            ArchiveBtn.Content = run is not null && !run.Draft && run.State == RunState.New
                ? Localization.Lang.Pick("已存档", "Archived")
                : Localization.Lang.Pick("存档", "Archive");
        }

        private void Archive(object s, RoutedEventArgs e)
        {
            var run = CurrentRun();
            if (run is null)
            {
                SaveHint.Foreground = Hmi.Themes.ThemeBrushes.Get("Gray.Text.Brush");
                SaveHint.Text = Localization.Lang.Pick("当前没有试验实例，无需存档。", "No run instance to archive.");
                return;
            }
            if (!AppHost.Current.Runs.Archive(run)) { SyncArchiveButton(); return; }
            SaveHint.Foreground = Hmi.Themes.ThemeBrushes.Get("Gray.Text.Brush");
            SaveHint.Text = Localization.Lang.Pick(
                $"已存档：试验 {run.RunId} 状态仍是「未开始」，之后新建不会再覆盖它。",
                $"Archived: run {run.RunId} stays Not started and will no longer be overwritten by a new test.");
            SyncArchiveButton();
        }

        /// <summary>页头卡四个页签：信息 / 定位 / 运行 / 结果（结果页下一批接入，本批只提示）。</summary>
        private void OnExpTab(object? sender, string tab)
            => ExpHeadBinder.Navigate(this, tab, _item, "PageBasicInfo");

        private void Save(object s, RoutedEventArgs e)
        {
            var env = AppHost.Current.Env;
            var cond = AppHost.Current.Cond;
            try
            {
                // 防火时间（秒）= 样品测试页的样品段时长（SCANSHUC40），先同步给流程，
                // 再落盘，保证“防火时间 s”和 SCANSHUC40 写下去是同一个数。
                if (int.TryParse(env.BasicInfo.FireSeconds, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sec)
                    && sec > 0)
                    cond.SampleSeconds = sec;      // 分钟视图由 SampleSeconds setter 自己同步

                // 边界条件九项只在本页填报，所以校验只在本页做（三个试验页保存时不再校验这九项）。
                var error = TestConditions.Validate(cond);
                if (error != null)
                {
                    SaveHint.Foreground = Hmi.Themes.ThemeBrushes.Get("Error.State.Brush");
                    SaveHint.Text = error;
                    AppHost.Current.Status.AppendLog("基本信息保存失败：" + error);
                    return;
                }

                var basicCount = BasicInfoStore.Save(env.BasicInfo);
                var condCount = TestConditions.Save(cond);
                // 这条实例自己的数据也跟着更新（试验是实例，绑定自己的信息快照）。
                AppHost.Current.Runs.UpdateBasic(CurrentRun());
                SaveHint.Foreground = Hmi.Themes.ThemeBrushes.Get("Gray.Text.Brush");
                SaveHint.Text = Localization.Lang.Pick(
                    $"已保存到 IniSetting.ini（基本信息 {basicCount} 项 + 边界条件 {condCount} 项），下次打开自动带入。",
                    $"Saved to IniSetting.ini ({basicCount} basic + {condCount} condition item(s)); loaded automatically next time.");
                AppHost.Current.Status.AppendLog($"Form1B 已写回 IniSetting.ini：基本信息 {basicCount} 项、边界条件 {condCount} 项");
            }
            catch (Exception ex)
            {
                SaveHint.Foreground = Hmi.Themes.ThemeBrushes.Get("Error.State.Brush");
                SaveHint.Text = Localization.Lang.Pick("保存失败：" + ex.Message, "Save failed: " + ex.Message);
                AppHost.Current.Status.AppendLog("Form1B 保存失败：" + ex.Message);
            }
        }

        private void GoBack(object s, RoutedEventArgs e) => AppHost.Current.Nav.Go(this, "PageRunList", "item=" + _item);

        /// <summary>原型 exp/info 底部「定位 →」：直接跳本试验的定位页。</summary>
        private void GoLoc(object s, RoutedEventArgs e) => AppHost.Current.Nav.Go(this, "PageLocation", "item=" + _item);
    }
}
