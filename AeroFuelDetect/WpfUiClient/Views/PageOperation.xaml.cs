using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using WpfAppUI.Interop;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Views
{
    /// <summary>
    /// Operation page (original Form1D). Contains NO protocol knowledge: it only names
    /// the action. Register addresses, values, frames and side effects (stop session,
    /// abort sequence, ...) are decided by the C++ engine in CommonLib.dll.
    /// </summary>
    public partial class PageOperation : Page
    {
        public PageOperation()
        {
            InitializeComponent();
        }

        private MainViewModel? Vm => DataContext as MainViewModel;

        private Task ExecuteAsync(
            Button button,
            Func<(bool Ok, string Detail)> call,
            Func<bool, string, string> message,
            bool safetyCommand = false)
        {
            return UiCommandRunner.RunAsync(button, Vm, async () =>
            {
                var result = await CoreApi.RunAsync(call);
                Vm?.AppendLog(message(result.Ok, result.Detail));
            }, safetyCommand);
        }

        private Task SendAct(Button button, string act)
            => ExecuteAsync(button, () =>
            {
                var ok = CoreApi.Action(act, null, out var detail);
                return (ok, detail);
            }, (ok, detail) => ok
                ? $"下发动作 {act}：{detail}"
                : $"下发动作 {act} 失败：{detail}", act.EndsWith("_OFF", StringComparison.Ordinal));

        private Task StartTestAsync(Button button)
            => ExecuteAsync(button, () =>
            {
                var ok = CoreApi.StartTest(out var detail);
                return (ok, detail);
            }, (ok, detail) => ok
                ? $"开始试验（会话 / CSV / 时序由 C++ 执行）：{detail}"
                : $"开始试验失败：{detail}");

        private Task StopTestAsync(Button button)
            => ExecuteAsync(button, () =>
            {
                var ok = CoreApi.StopTest(out var detail);
                return (ok, detail);
            }, (ok, detail) => ok ? $"停止试验：{detail}" : $"停止试验失败：{detail}", safetyCommand: true);

        private async void BtnStartTest_Click(object sender, RoutedEventArgs e)
        {
            await StartTestAsync((Button)sender);
        }

        private async void BtnStopTest_Click(object sender, RoutedEventArgs e)
        {
            await StopTestAsync((Button)sender);
        }

        private async void BtnOut1On_Click(object sender, RoutedEventArgs e) => await SendAct((Button)sender, "OUT1_ON");
        private async void BtnOut1Off_Click(object sender, RoutedEventArgs e) => await SendAct((Button)sender, "OUT1_OFF");

        private async void BtnOut2On_Click(object sender, RoutedEventArgs e) => await SendAct((Button)sender, "OUT2_ON");
        private async void BtnOut2Off_Click(object sender, RoutedEventArgs e) => await SendAct((Button)sender, "OUT2_OFF");

        private async void BtnOut3On_Click(object sender, RoutedEventArgs e) => await SendAct((Button)sender, "OUT3_ON");
        private async void BtnOut3Off_Click(object sender, RoutedEventArgs e) => await SendAct((Button)sender, "OUT3_OFF");

        private async void BtnModeTempCal_Click(object sender, RoutedEventArgs e) => await SendAct((Button)sender, "MODE_TEMP_CAL");
        private async void BtnModeHeatCal_Click(object sender, RoutedEventArgs e) => await SendAct((Button)sender, "MODE_HEAT_CAL");
        private async void BtnModeSampleTest_Click(object sender, RoutedEventArgs e) => await SendAct((Button)sender, "MODE_SAMPLE_TEST");
    }
}
