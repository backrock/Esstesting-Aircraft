using System;
using System.IO;
using System.Threading.Tasks;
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
            Loaded += async (_, _) => { await FillFromIniAsync(); ReadTabQuery(); };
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

        private async Task FillFromIniAsync()
        {
            var ini = await CoreApi.RunAsync(CoreApi.Ini);
            if (!IsLoaded || ini is null) return;
            if (!ini.Value.TryGetProperty("values", out var v)) return;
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

        private async void SendFour(object s, RoutedEventArgs e) => await ActAsync((Button)s, "SEND_POSITION_4", "下发 4 个参数");
        private async void SubA(object s, RoutedEventArgs e) => await ActAsync((Button)s, "SUB_A", "子过程 A");
        private async void SubB(object s, RoutedEventArgs e) => await ActAsync((Button)s, "SUB_B", "子过程 B");
        private async void SubC(object s, RoutedEventArgs e) => await ActAsync((Button)s, "SUB_C", "子过程 C");
        private async void SubD(object s, RoutedEventArgs e) => await ActAsync((Button)s, "SUB_D", "子过程 D");
        private async void ModeTempCal(object s, RoutedEventArgs e) => await ActAsync((Button)s, "MODE_TEMP_CAL", "温度校准模式");
        private async void ModeHeatCal(object s, RoutedEventArgs e) => await ActAsync((Button)s, "MODE_HEAT_CAL", "热流校准模式");
        private async void ModeSample(object s, RoutedEventArgs e) => await ActAsync((Button)s, "MODE_SAMPLE_TEST", "样品测试模式");
        // Same three outputs the old Form8E wrote, i.e. exactly what Form1D sends.
        private async void GasOn(object s, RoutedEventArgs e) => await ActAsync((Button)s, "OUT1_ON", "供气 开");
        private async void GasOff(object s, RoutedEventArgs e) => await ActAsync((Button)s, "OUT1_OFF", "供气 关", true);
        private async void IgniteOn(object s, RoutedEventArgs e) => await ActAsync((Button)s, "OUT2_ON", "点火 开");
        private async void IgniteOff(object s, RoutedEventArgs e) => await ActAsync((Button)s, "OUT2_OFF", "点火 关", true);
        private async void OilOn(object s, RoutedEventArgs e) => await ActAsync((Button)s, "OUT3_ON", "喷油 开");
        private async void OilOff(object s, RoutedEventArgs e) => await ActAsync((Button)s, "OUT3_OFF", "喷油 关", true);
        private async void BurnerOn(object s, RoutedEventArgs e) => await ActAsync((Button)s, "BURNER_ON", "燃烧器组 开");
        private async void BurnerOff(object s, RoutedEventArgs e) => await ActAsync((Button)s, "BURNER_OFF", "燃烧器组 关", true);

        private async void StartTest(object s, RoutedEventArgs e)
        {
            if (DataContext is not MainViewModel vm) return;
            await UiCommandRunner.RunAsync((Button)s, vm, async () =>
            {
                var result = await CoreApi.RunAsync(() =>
                {
                    var ok = CoreApi.StartTest(out var detail);
                    return (ok, detail);
                });
                if (IsLoaded) vm.AppendLog(result.ok ? $"开始试验：{result.detail}" : $"开始试验失败：{result.detail}");
            });
        }

        private async void StopTest(object s, RoutedEventArgs e)
        {
            if (DataContext is not MainViewModel vm) return;
            await UiCommandRunner.RunAsync((Button)s, vm, async () =>
            {
                var result = await CoreApi.RunAsync(() =>
                {
                    var ok = CoreApi.StopTest(out var detail);
                    return (ok, detail);
                });
                if (IsLoaded) vm.AppendLog(result.ok ? $"停止试验：{result.detail}" : $"停止试验失败：{result.detail}");
            }, safetyCommand: true);
        }

        private void GoBack(object s, RoutedEventArgs e) => Nav.Go(this, "PageAForm4");
    }
}
