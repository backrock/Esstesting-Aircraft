using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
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
    ///
    /// 中文补充（最容易出错的地方）：
    ///   界面和 IniSetting.ini 里的坐标是"十进制数"（50 单位 = 1 mm，例 4220 = 84.4 mm），
    ///   不是 16 进制。旧工程的 HEX4W2 只是把这个十进制数转成 4 位 16 进制字符拿去组帧，
    ///   数值本身没变。日志里显示坐标时仍按十进制，地址/指令字才按 16 进制。
    ///   写定位字前必须先有"白名单 + 边界"两层校验，由 C++ 侧完成，本页不做任何钳位。
    /// </summary>
    public partial class PageLocation : Page
    {
        private string _item = "hose";
        private bool? _lastDmOk;
        private int _lastDmRaw;
        private string _lastDmError = "";

        public PageLocation()
        {
            InitializeComponent();
            Loaded += (_, _) =>
            {
                var it = Nav.Get("item");
                _item = string.IsNullOrEmpty(it) ? "hose" : it;
                CoreBridge.SnapshotUpdated += OnSnapshotUpdated;
                ProbeDm0024("进入页面", force: true);
            };
            Unloaded += (_, _) =>
            {
                CoreBridge.SnapshotUpdated -= OnSnapshotUpdated;
            };
        }

        private void OnSnapshotUpdated(JsonElement snapshot)
            => ProbeDm0024("持续读取", force: false, snapshot);

        private MainViewModel? Vm => DataContext as MainViewModel;

        // ---- DM0024 探针：只读全局快照，不发任何写帧 ----
        // 取位照旧工程 Form1D.Timer1_Tick：4 位十进制串，Mid(str,N,1) 从左取。
        //   第1位（千位）= 0098 样品定位
        //   第2位（百位）= 0097 热流定位
        //   第3位（十位）= 0096 温度定位
        //   第4位（个位）= 旧工程不取
        // 原始值、每一位实际值和引擎给的 ack 位全部打出来，不做省略。
        // 快照统一由 CoreBridge 每秒发布一次，本页不再单独调用 CoreApi.Snapshot。
        // 值不变不重复打日志；每次人工操作（保存 / 定位 / 回原点）后强制打一条。
        private void ProbeDm0024(string moment, bool force, JsonElement? snapshot = null)
        {
            var vm = Vm;
            if (vm is null || !IsLoaded) return;
            var (ok, raw, text) = DescribeDm0024(moment, snapshot ?? CoreBridge.LatestSnapshot);
            if (ok)
            {
                if (force || _lastDmOk != true || _lastDmRaw != raw)
                {
                    vm.AppendLog(text);
                    _lastDmOk = true;
                    _lastDmRaw = raw;
                    _lastDmError = "";
                }
            }
            else
            {
                if (force || _lastDmOk != false || _lastDmError != text)
                {
                    vm.AppendLog(text);
                    _lastDmOk = false;
                    _lastDmError = text;
                }
            }
        }

        private static (bool Ok, int Raw, string Text) DescribeDm0024(string moment, JsonElement? snap)
        {
            if (snap is null)
                return (false, 0, $"探针[{moment}] 读取 DM0018 失败：快照为空（PLC 可能未通讯）。");

            var root = snap.Value;
            if (!root.TryGetProperty("status_limit_raw", out var rawElement) ||
                rawElement.ValueKind != JsonValueKind.Number)
                return (false, 0, $"探针[{moment}] 读取 DM0018 失败：快照里没有 status_limit_raw。");

            var raw = rawElement.GetInt32();
            var low4 = (raw % 10000 + 10000) % 10000;
            var digits = low4.ToString("D4");
            var d1 = digits[0];   // 千位 -> 样品
            var d2 = digits[1];   // 百位 -> 热流
            var d3 = digits[2];   // 十位 -> 温度
            var d4 = digits[3];   // 个位 -> 旧工程不取

            string Judge(char c) => c == '1'
                ? Localization.Lang.Pick("到位", "in place")
                : Localization.Lang.Pick("未到位（判据只认1）", "not in place (only 1 counts)");
            string Ack(string name)
            {
                if (!root.TryGetProperty(name, out var e)) return Localization.Lang.Pick("未提供", "not provided");
                return e.ValueKind == JsonValueKind.True ? "true" : e.ValueKind == JsonValueKind.False ? "false" : e.ToString();
            }

            var text = Localization.Lang.IsEnglish
                ? $"Probe [{moment}] DM0018 raw=0x{raw:X4} (hex) / {raw} (decimal); "
                  + $"four decimal digits={digits} (legacy bit picking): "
                  + $"digit1={d1}-> 0098 sample locate [{Judge(d1)}]; "
                  + $"digit2={d2}-> 0097 heat-flux locate [{Judge(d2)}]; "
                  + $"digit3={d3}-> 0096 temp locate [{Judge(d3)}]; "
                  + $"digit4={d4} (not used by the legacy project); "
                  + $"engine ack_temp={Ack("ack_temp")}, ack_heat={Ack("ack_heat")}, ack_sample={Ack("ack_sample")}."
                : $"探针[{moment}] DM0018 原始值=0x{raw:X4}（十六进制）/{raw}（十进制）；"
                  + $"四位十进制={digits}（旧工程取位）："
                  + $"第1位={d1}→0098样品定位[{Judge(d1)}]；"
                  + $"第2位={d2}→0097热流定位[{Judge(d2)}]；"
                  + $"第3位={d3}→0096温度定位[{Judge(d3)}]；"
                  + $"第4位={d4}（旧工程不取）；"
                  + $"引擎ack_temp={Ack("ack_temp")}, ack_heat={Ack("ack_heat")}, ack_sample={Ack("ack_sample")}。";
            return (true, raw, text);
        }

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

                if (!ok) return;

                // 下发后强制打一条；持续读取循环不重启，后面只打变化值。
                ProbeDm0024($"{name} 下发后 0s", force: true);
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
                var text = ok
                    ? Localization.Lang.Pick($"回原点 / 停止：D001F=0001 已下发。{detail}", $"Origin / stop: D001F=0001 sent. {detail}")
                    : Localization.Lang.Pick($"回原点失败：{detail}", $"Origin failed: {detail}");
                vm.AppendLog(text);
                Show(text, ok);
                ProbeDm0024("回原点后", force: true);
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

            // Old Form1C computed D_Data4 from the raw box first and sent it. The
            // 12000 clamp only refilled the box on the next launch; it is not used
            // by any control logic, so the ini now stores exactly what was sent.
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

            // 坐标是操作员本地维护的工艺参数：PLC 是否在线，都不能把新坐标丢掉。
            // 先写 Ui\config\IniSetting.ini，再推送引擎内存；下发成功与否只影响后面的探针和提示。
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
                try
                {
                    Services.IniSettingStore.Save(keys);
                    return (FileSaved: true, Detail: "");
                }
                catch (Exception ex)
                {
                    return (FileSaved: false, Detail: ex.Message);
                }
            });
            if (!IsLoaded) return;

            string text;
            // C++ 的 Core_SendPosition 在“动作已受理”时就返回 true，串口没开时 detail 里才带失败原因。
            // 这里必须以 detail 为准，否则会出现“已下发”和“指令未下发”同时出现的矛盾提示。
            var sendFailed = sent && (detail.Contains("失败") ||
                                      detail.Contains("未打开") ||
                                      detail.Contains("未下发") ||
                                      detail.Contains("err="));
            if (sent && !sendFailed && saveResult.FileSaved)
                text = Localization.Lang.Pick(
                    $"保存：D006E..D0075 已下发 [{string.Join(",", values)}]；IniSetting.ini 已保存。{detail}",
                    $"Save: D006E..D0075 sent [{string.Join(",", values)}]; IniSetting.ini saved. {detail}");
            else if (sent && !sendFailed)
                text = Localization.Lang.Pick(
                    $"保存：D006E..D0075 已下发，但 IniSetting.ini 写入失败：{saveResult.Detail}",
                    $"Save: D006E..D0075 sent, but writing IniSetting.ini failed: {saveResult.Detail}");
            else if (saveResult.FileSaved && sent)
                text = Localization.Lang.Pick(
                    $"保存：坐标已写入 IniSetting.ini；D006E..D0075 下发未成功：{detail}",
                    $"Save: coordinates written to IniSetting.ini; D006E..D0075 not sent: {detail}");
            else if (saveResult.FileSaved)
                text = Localization.Lang.Pick(
                    $"保存：坐标已写入 IniSetting.ini；下发失败（PLC 未应答）：{detail}",
                    $"Save: coordinates written to IniSetting.ini; sending failed (no PLC reply): {detail}");
            else
                text = Localization.Lang.Pick(
                    $"保存失败：坐标未下发（{detail}），IniSetting.ini 也未写入（{saveResult.Detail}）。",
                    $"Save failed: coordinates not sent ({detail}) and IniSetting.ini not written ({saveResult.Detail}).");

            vm.AppendLog(text);
            if (!saveResult.FileSaved)
                vm.AppendLog("IniSetting.ini 写入失败：" + saveResult.Detail);
            Show(text, saveResult.FileSaved);

            if (sent && !sendFailed)
            {
                // 坐标刚写到寄存器，按现场要求立刻读一次 DM0024。
                ProbeDm0024("保存定位后", force: true);
            }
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
                ? AeroFuelDetect.Themes.ThemeBrushes.Get("Gray.Text.Brush")
                : AeroFuelDetect.Themes.ThemeBrushes.Get("Error.State.Brush");
        }

        private void GoBack(object sender, RoutedEventArgs e) => Nav.Go(this, "PageForm1A", "item=" + _item);
    }
}
