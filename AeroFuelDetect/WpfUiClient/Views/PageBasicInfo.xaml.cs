using System;
using System.Globalization;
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
                ExpHead.TabClicked += OnExpTab;
                _expHead?.Dispose();
                _expHead = ExpHeadBinder.Attach(ExpHead, _item, "info");

                // 检测依据：原型是置灰下拉、默认只选国标。ini 里若为空或是旧版自由填的文本，
                // 这里统一规范成国标项，保证下拉回显与保存写回的是同一个口径
                // （美式 AC 20-135 的温度联动本期不做，项保留但不可选）。
                if (AppHost.Current.Env.BasicInfo.TestBasis != "GB/T 29592-2013")
                    AppHost.Current.Env.BasicInfo.TestBasis = "GB/T 29592-2013";
            };
            Unloaded += (_, _) =>
            {
                ExpHead.TabClicked -= OnExpTab;
                _expHead?.Dispose();
                _expHead = null;
            };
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

        private void GoBack(object s, RoutedEventArgs e) => AppHost.Current.Nav.Go(this, "PageForm1A", "item=" + _item);

        /// <summary>原型 exp/info 底部「定位 →」：直接跳本试验的定位页。</summary>
        private void GoLoc(object s, RoutedEventArgs e) => AppHost.Current.Nav.Go(this, "PageLocation", "item=" + _item);
    }
}
