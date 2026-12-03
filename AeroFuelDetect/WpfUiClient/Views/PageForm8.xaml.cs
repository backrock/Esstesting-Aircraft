using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Navigation;
using WpfAppUI.Interop;
using WpfAppUI.Navigation;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Views
{
    /// <summary>
    /// Form8A..Form8F: parameter / calibration / sample / report pages. They share
    /// one host with six tabs so every original page has a place of its own.
    /// </summary>
    public partial class PageForm8 : Page
    {
        public PageForm8()
        {
            InitializeComponent();
            Loaded += (_, _) => { FillFromIni(); ReadTabQuery(); };
            LoadReportList();
        }

        private void ReadTabQuery()
        {
            var tab = Nav.Get("tab");
            if (string.IsNullOrEmpty(tab)) return;
            if (int.TryParse(tab, out var idx) && idx >= 0 && idx < Tabs.Items.Count)
            {
                Tabs.SelectedIndex = idx;
            }
        }

        private void FillFromIni()
        {
            if (CoreApi.Ini() is not { } ini) return;
            if (!ini.TryGetProperty("values", out var v)) return;
            Set(v, "CANSHUA14", P14); Set(v, "CANSHUA15", P15);
            Set(v, "CANSHUA16", P16); Set(v, "CANSHUA17", P17);
            Set(v, "CANSHUA18", P18); Set(v, "CANSHUA19", P19);
            Set(v, "CANSHUA40", P40); Set(v, "CANSHUA41", P41);
            Set(v, "CANSHUA42", P42); Set(v, "CANSHUA47", P47);
        }

        private static void Set(System.Text.Json.JsonElement values, string key, TextBox box)
        {
            if (!values.TryGetProperty(key, out var p)) return;
            box.Text = p.ValueKind == System.Text.Json.JsonValueKind.String
                ? p.GetString()
                : p.ToString();
        }

        private void LoadReportList()
        {
            try
            {
                var dir = Path.Combine(AppContext.BaseDirectory, "Assets", "Legacy");
                if (Directory.Exists(dir))
                {
                    foreach (var f in Directory.GetFiles(dir, "*.xlsx"))
                        ReportList.Items.Add(Path.GetFileName(f));
                }
                else
                {
                    ReportList.Items.Add("（Assets\\Legacy 未随程序复制，模板目录：" + dir + "）");
                }
            }
            catch (Exception ex)
            {
                ReportList.Items.Add("报告模板目录读取失败：" + ex.Message);
            }
        }

        private void TabChanged(object s, SelectionChangedEventArgs e) { }

        private void Act(string act, string label)
        {
            if (DataContext is not MainViewModel vm) return;
            var ok = CoreApi.Action(act, null, out var detail);
            vm.AppendLog(ok ? $"{label}：{detail}" : $"{label} 失败：{detail}");
        }

        private void SendFour(object s, RoutedEventArgs e) => Act("SEND_POSITION_4", "下发 4 个参数");
        private void SubA(object s, RoutedEventArgs e) => Act("SUB_A", "子过程 A");
        private void SubB(object s, RoutedEventArgs e) => Act("SUB_B", "子过程 B");
        private void SubC(object s, RoutedEventArgs e) => Act("SUB_C", "子过程 C");
        private void SubD(object s, RoutedEventArgs e) => Act("SUB_D", "子过程 D");
        private void ModeTempCal(object s, RoutedEventArgs e) => Act("MODE_TEMP_CAL", "温度校准模式");
        private void ModeHeatCal(object s, RoutedEventArgs e) => Act("MODE_HEAT_CAL", "热流校准模式");
        private void ModeSample(object s, RoutedEventArgs e) => Act("MODE_SAMPLE_TEST", "样品测试模式");
        // Same three outputs the old Form8E wrote, i.e. exactly what Form1D sends.
        private void GasOn(object s, RoutedEventArgs e) => Act("OUT1_ON", "供气 开");
        private void GasOff(object s, RoutedEventArgs e) => Act("OUT1_OFF", "供气 关");
        private void IgniteOn(object s, RoutedEventArgs e) => Act("OUT2_ON", "点火 开");
        private void IgniteOff(object s, RoutedEventArgs e) => Act("OUT2_OFF", "点火 关");
        private void OilOn(object s, RoutedEventArgs e) => Act("OUT3_ON", "喷油 开");
        private void OilOff(object s, RoutedEventArgs e) => Act("OUT3_OFF", "喷油 关");
        private void BurnerOn(object s, RoutedEventArgs e) => Act("BURNER_ON", "燃烧器组 开");
        private void BurnerOff(object s, RoutedEventArgs e) => Act("BURNER_OFF", "燃烧器组 关");

        private void StartTest(object s, RoutedEventArgs e)
        {
            if (DataContext is not MainViewModel vm) return;
            var ok = CoreApi.StartTest(out var detail);
            vm.AppendLog(ok ? $"开始试验：{detail}" : $"开始试验失败：{detail}");
        }

        private void StopTest(object s, RoutedEventArgs e)
        {
            if (DataContext is not MainViewModel vm) return;
            var ok = CoreApi.StopTest(out var detail);
            vm.AppendLog(ok ? $"停止试验：{detail}" : $"停止试验失败：{detail}");
        }

        private void GoBack(object s, RoutedEventArgs e) => Nav.Go(this, "PageAForm4");
    }
}
