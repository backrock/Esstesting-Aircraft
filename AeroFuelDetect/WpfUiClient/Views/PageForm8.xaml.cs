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
            var ini = await CoreApi.RunAsync(
                () => (System.Text.Json.JsonElement?)Services.IniSettingStore.LoadView());
            if (!IsLoaded || ini is null) return;
            if (!ini.Value.TryGetProperty("values", out var v)) return;
            Set(v, "CANSHUA14", P14); Set(v, "CANSHUA15", P15);
            Set(v, "CANSHUA16", P16); Set(v, "CANSHUA17", P17);
            Set(v, "CANSHUA18", P18); Set(v, "CANSHUA19", P19);
            Set(v, "CANSHUA40", P40); Set(v, "CANSHUA41", P41);
            Set(v, "CANSHUA42", P42); Set(v, "CANSHUA47", P47);
            // 旧 Form8A 的四个位置量：CANSHUA4=样品、5=温度、6=热流、7=铜管。
            Set(v, "CANSHUA4", BoxSample); Set(v, "CANSHUA5", BoxTemp);
            Set(v, "CANSHUA7", BoxCopper); Set(v, "CANSHUA6", BoxHeat);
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

        private async void SendFour(object s, RoutedEventArgs e)
        {
            if (DataContext is not MainViewModel vm) return;
            var boxes = new[] { BoxSample, BoxTemp, BoxCopper, BoxHeat };
            var names = new[] { "样品位置", "温度位置", "铜管位置", "热流位置" };
            var values = new int[boxes.Length];
            for (var i = 0; i < boxes.Length; i++)
            {
                var text = boxes[i].Text.Trim();
                if (!int.TryParse(text, System.Globalization.NumberStyles.Integer,
                                  System.Globalization.CultureInfo.InvariantCulture, out var v) ||
                    v < 0 || v > 65535)
                {
                    vm.AppendLog($"下发 4 个参数失败：{names[i]} 不是 0..65535 的十进制整数。");
                    return;
                }
                values[i] = v;
            }

            await UiCommandRunner.RunAsync((Button)s, vm, async () =>
            {
                var result = await CoreApi.RunAsync(() =>
                {
                    var ok = CoreApi.Action("SEND_POSITION_4", new { values }, out var detail);
                    return (ok, detail);
                });
                if (!IsLoaded) return;
                var (ok, detail) = result;
                if (!ok)
                {
                    vm.AppendLog("下发 4 个参数失败：" + detail);
                    return;
                }
                vm.AppendLog($"保存：D002D..D0030 = [{string.Join(",", values)}]。{detail}");

                var keys = new System.Collections.Generic.Dictionary<string, string>
                {
                    // Old Form8A sent the raw box values; its 12000 clamp only refilled
                    // the boxes later and is not used by control logic. Store what was sent.
                    ["CANSHUA4"] = values[0].ToString(),
                    ["CANSHUA5"] = values[1].ToString(),
                    ["CANSHUA7"] = values[2].ToString(),
                    ["CANSHUA6"] = values[3].ToString()
                };
                var iniDetail = "";
                var saved = await CoreApi.RunAsync(() =>
                {
                    try
                    {
                        Services.IniSettingStore.Save(keys);
                        return true;
                    }
                    catch (Exception ex)
                    {
                        iniDetail = ex.Message;
                        return false;
                    }
                });
                vm.AppendLog(saved ? "Ui\\config\\IniSetting.ini 已保存。" : "参数保存失败：" + iniDetail);
            });
        }
        private async void SubA(object s, RoutedEventArgs e) => await ActAsync((Button)s, "SUB_A", "子过程 A");
        private async void SubB(object s, RoutedEventArgs e) => await ActAsync((Button)s, "SUB_B", "子过程 B");
        private async void SubC(object s, RoutedEventArgs e) => await ActAsync((Button)s, "SUB_C", "子过程 C");
        private async void SubD(object s, RoutedEventArgs e) => await ActAsync((Button)s, "SUB_D", "子过程 D");
        // Same three outputs the old Form8E wrote, i.e. exactly what Form1D sends.
        private async void GasOn(object s, RoutedEventArgs e) => await ActAsync((Button)s, "OUT1_ON", "供气 开");
        private async void GasOff(object s, RoutedEventArgs e) => await ActAsync((Button)s, "OUT1_OFF", "供气 关", true);
        private async void IgniteOn(object s, RoutedEventArgs e) => await ActAsync((Button)s, "OUT2_ON", "点火 开");
        private async void IgniteOff(object s, RoutedEventArgs e) => await ActAsync((Button)s, "OUT2_OFF", "点火 关", true);
        private async void OilOn(object s, RoutedEventArgs e) => await ActAsync((Button)s, "OUT3_ON", "喷油 开");
        private async void OilOff(object s, RoutedEventArgs e) => await ActAsync((Button)s, "OUT3_OFF", "喷油 关", true);
        private async void ReturnHome(object s, RoutedEventArgs e) => await ActAsync((Button)s, "STOP_TEST", "回原点", true);
        private async void StopEnd(object s, RoutedEventArgs e) => await ActAsync((Button)s, "TEST_END", "停止", true);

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

        private void GoBack(object s, RoutedEventArgs e) => Nav.Go(this, "PageAForm4");
    }
}
