using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using WpfAppUI.Navigation;
using WpfAppUI.Services;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Views
{
    /// <summary>
    /// 旧 Form1B：十项测试基本信息。现场手填后点“保存”写回 IniSetting.ini
    /// （键 SCANSHUC1..10，语义按旧 Form1B.cs），下次启动 CoreBridge 自动带入；
    /// 报告生成时由 ReportService 取 EnvironmentViewModel.BasicInfo 传给 make_report.ps1。
    /// </summary>
    public partial class PageForm1B : Page
    {
        // 页面只持自己的 VM，运行时数据从 AppHost 的窄模型取，不再直接读窗口数据。
        
        
        private string _item = "hose";

        public PageForm1B()
        {
            InitializeComponent();
            // 页面由 Nav 缓存，状态在本页自己的 VM 里，不跨页污染。

            DataContext = AppHost.Current.Env;         // 本页只编辑 Env（基本信息）
            Loaded += (_, _) => { var it = AppHost.Current.Nav.Get("item"); _item = string.IsNullOrEmpty(it) ? "hose" : it; };
        }

        private void Save(object s, RoutedEventArgs e)
        {
            var env = AppHost.Current.Env;
            try
            {
                var count = BasicInfoStore.Save(env.BasicInfo);
                // 防火时间（秒）= 样品测试页的样品段时长（SCANSHUC40），顺手同步给流程用。
                if (int.TryParse(env.BasicInfo.FireSeconds, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sec)
                    && sec > 0)
                    AppHost.Current.Cond.SampleSeconds = sec;      // 分钟视图由 SampleSeconds setter 自己同步
                SaveHint.Text = Localization.Lang.Pick($"已保存到 IniSetting.ini（{count} 项），下次打开自动带入。",
                    $"Saved to IniSetting.ini ({count} item(s)); loaded automatically next time.");
                AppHost.Current.Status.AppendLog($"Form1B 基本信息已写回 IniSetting.ini：{count} 项");
            }
            catch (Exception ex)
            {
                SaveHint.Text = Localization.Lang.Pick("保存失败：" + ex.Message, "Save failed: " + ex.Message);
                AppHost.Current.Status.AppendLog("Form1B 基本信息保存失败：" + ex.Message);
            }
        }

        private void GoBack(object s, RoutedEventArgs e) => AppHost.Current.Nav.Go(this, "PageForm1A", "item=" + _item);
    }
}





