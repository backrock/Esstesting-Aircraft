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
    /// 报告生成时由 ReportService 取 MainViewModel.BasicInfo 传给 make_report.ps1。
    /// </summary>
    public partial class PageForm1B : Page
    {
        private string _item = "hose";

        public PageForm1B()
        {
            InitializeComponent();
            Loaded += (_, _) => { var it = Nav.Get("item"); _item = string.IsNullOrEmpty(it) ? "hose" : it; };
        }

        private void Save(object s, RoutedEventArgs e)
        {
            if (DataContext is not MainViewModel vm) return;
            try
            {
                var count = BasicInfoStore.Save(vm.BasicInfo);
                // 防火时间就是旧工程的试验时长（SCANSHUC10），顺手同步给流程用。
                if (int.TryParse(vm.BasicInfo.FireMinutes, NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes)
                    && minutes > 0)
                    vm.TestMinutes = minutes;
                SaveHint.Text = Localization.Lang.Pick($"已保存到 IniSetting.ini（{count} 项），下次打开自动带入。",
                    $"Saved to IniSetting.ini ({count} item(s)); loaded automatically next time.");
                vm.AppendLog($"Form1B 基本信息已写回 IniSetting.ini：{count} 项");
            }
            catch (Exception ex)
            {
                SaveHint.Text = Localization.Lang.Pick("保存失败：" + ex.Message, "Save failed: " + ex.Message);
                vm.AppendLog("Form1B 基本信息保存失败：" + ex.Message);
            }
        }

        private void GoBack(object s, RoutedEventArgs e) => Nav.Go(this, "PageForm1A", "item=" + _item);
    }
}
