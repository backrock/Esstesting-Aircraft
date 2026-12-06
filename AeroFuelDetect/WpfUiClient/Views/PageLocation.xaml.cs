using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using WpfAppUI.Interop;
using WpfAppUI.Navigation;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Views
{
    /// <summary>
    /// Positioning page (original Form1C).
    ///   「定位」(3 buttons) -> one mode word each: D0096 / D0097 / D0098 = 0001.
    ///   「保存」            -> 8 words at D006E (last word always 0000) + IniSetting.ini.
    ///   「原点」            -> D001F = 0001 (same register as 停止 / flame out).
    /// Coordinates are DECIMAL (50 units = 1 mm); the engine turns them into hex for
    /// the FINS frame, exactly like the old HEX4W2() did.
    /// </summary>
    public partial class PageLocation : Page
    {
        private string _item = "hose";

        public PageLocation()
        {
            InitializeComponent();
            Loaded += (_, _) => { var it = Nav.Get("item"); _item = string.IsNullOrEmpty(it) ? "hose" : it; };
        }

        private MainViewModel? Vm => DataContext as MainViewModel;

        // ---- three locate buttons: one mode word each, nothing else ----

        private async void BtnLocateTemp_Click(object sender, RoutedEventArgs e) => await LocateAsync((Button)sender, "MODE_TEMP_CAL", "温度校准定位", "D0096");
        private async void BtnLocateHeat_Click(object sender, RoutedEventArgs e) => await LocateAsync((Button)sender, "MODE_HEAT_CAL", "热流校准定位", "D0097");
        private async void BtnLocateSample_Click(object sender, RoutedEventArgs e) => await LocateAsync((Button)sender, "MODE_SAMPLE_TEST", "样品测试定位", "D0098");

        private Task LocateAsync(Button button, string action, string name, string register)
        {
            var vm = Vm;
            if (vm is null) return Task.CompletedTask;
            return UiCommandRunner.RunAsync(button, vm, async () =>
            {
                var result = await CoreApi.RunAsync(() =>
                {
                    var ok = CoreApi.Action(action, null, out var detail);
                    return (ok, detail);
                });
                if (!IsLoaded) return;
                var (ok, detail) = result;
                var text = ok
                    ? $"{name}：{register}=0001 已下发。{detail}"
                    : $"{name}失败（{register}=0001 未发出）：{detail}";
                vm.AppendLog(text);
                Show(text, ok);
            });
        }

        private async void BtnOrigin_Click(object sender, RoutedEventArgs e)
        {
            var vm = Vm;
            if (vm is null) return;
            await UiCommandRunner.RunAsync((Button)sender, vm, async () =>
            {
                var result = await CoreApi.RunAsync(() =>
                {
                    var ok = CoreApi.Action("STOP_TEST", null, out var detail);
                    return (ok, detail);
                });
                if (!IsLoaded) return;
                var (ok, detail) = result;
                var text = ok ? $"回原点 / 停止：D001F=0001 已下发。{detail}" : $"回原点失败：{detail}";
                vm.AppendLog(text);
                Show(text, ok);
            }, safetyCommand: true);
        }

        // ---- 保存: 8 words to D006E + write the coordinates back to ini ----

        private async void BtnSave_Click(object sender, RoutedEventArgs e)
        {
            var vm = Vm;
            if (vm is null) return;
            await UiCommandRunner.RunAsync((Button)sender, vm, () => SaveAsync(vm));
        }

        private async Task SaveAsync(MainViewModel vm)
        {
            if (!TryWord(vm.D_Data1, out var w1, out var bad) || !TryWord(vm.D_Data2, out var w2, out bad) ||
                !TryWord(vm.D_Data3, out var w3, out bad) || !TryWord(vm.D_Data4, out var w4, out bad) ||
                !TryWord(vm.D_Data5, out var w5, out bad) || !TryWord(vm.D_Data6, out var w6, out bad) ||
                !TryWord(vm.D_Data7, out var w7, out bad))
            {
                var t = $"保存失败：{bad} 不是有效的十进制整数（坐标请填 0..65535，50 = 1 毫米）。";
                vm.AppendLog(t);
                Show(t, false);
                return;
            }

            // Old Form1C BAOCHUN3 clamped the fourth box (热流距离) to 12000 before
            // it was sent and before it was written to the ini.
            if (w4 > 12000) { w4 = 12000; vm.D_Data4 = "12000"; }

            var heat = (int)Math.Round(vm.HeatCapacity);
            var values = new[]
            {
                w1.ToString(), w2.ToString(), w3.ToString(), w4.ToString(),
                w5.ToString(), w6.ToString(), w7.ToString(), "0"
            };

            var sendResult = await CoreApi.RunAsync(() =>
            {
                var sent = CoreApi.SendPosition(values, out var detail);
                return (sent, detail);
            });
            if (!IsLoaded) return;
            var (sent, detail) = sendResult;
            var text = sent
                ? $"保存：D006E..D0075 已下发 [{string.Join(",", values)}]。{detail}"
                : $"保存失败（坐标未下发）：{detail}";

            if (sent)
            {
                var keys = new Dictionary<string, string>
                {
                    ["SCANSHUC11"] = w1.ToString(),
                    ["SCANSHUC12"] = w2.ToString(),
                    ["SCANSHUC13"] = w3.ToString(),
                    ["SCANSHUC14"] = w4.ToString(),
                    ["SCANSHUC15"] = w5.ToString(),
                    ["SCANSHUC16"] = w6.ToString(),
                    ["SCANSHUC17"] = w7.ToString(),
                    ["SCANSHUC18"] = heat.ToString()
                };
                var saveResult = await CoreApi.RunAsync(() =>
                {
                    var saved = CoreApi.SaveIni(keys, out var iniDetail);
                    return (saved, iniDetail);
                });
                text += saveResult.saved ? " IniSetting.ini 已回写。" : " 但 ini 回写失败：" + saveResult.iniDetail;
            }

            vm.AppendLog(text);
            Show(text, sent);
        }

        private static bool TryWord(string? text, out int value, out string bad)
        {
            bad = text ?? "";
            value = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;
            if (!int.TryParse(text.Trim(), System.Globalization.NumberStyles.Integer,
                              System.Globalization.CultureInfo.InvariantCulture, out var v)) return false;
            if (v < 0 || v > 65535) return false;
            value = v;
            bad = "";
            return true;
        }

        private void Show(string text, bool ok)
        {
            ResultText.Text = text;
            ResultText.Foreground = ok
                ? System.Windows.Media.Brushes.DimGray
                : System.Windows.Media.Brushes.Firebrick;
        }

        private void GoBack(object sender, RoutedEventArgs e) => Nav.Go(this, "PageForm1A", "item=" + _item);
    }
}
