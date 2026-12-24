using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using WpfAppUI.Controls.Ui;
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
    /// Coordinates are DECIMAL (50 units = 1 cm); the engine turns them into hex for
    /// the FINS frame, exactly like the old HEX4W2() did.
    ///
    /// 中文补充（最容易出错的地方）：
    ///   界面和 IniSetting.ini 里的坐标是"十进制数"（50 单位 = 1 厘米，例 4220 = 84.4 厘米），
    ///   不是 16 进制。旧工程的 HEX4W2 只是把这个十进制数转成 4 位 16 进制字符拿去组帧，
    ///   数值本身没变。日志里显示坐标时仍按十进制，地址/指令字才按 16 进制。
    ///   写定位字前必须先有"白名单 + 边界"两层校验，由 C++ 侧完成，本页不做任何钳位。
    /// </summary>
    public partial class PageLocation : Page
    {
        // 本页自己的 VM 实例：运行时数据走 Shell，页面不再直接读窗口 VM。
        
        private WpfAppUI.ViewModels.EnvironmentViewModel Env => AppHost.Current.Env;
        private string _item = "hose";
        private bool? _lastDmOk;
        private int _lastDmRaw;
        private string _lastDmError = "";

        /// <summary>页头卡的接线器（只读填值 + 页签跳转），页面卸载时退订。</summary>
        private ExpHeadBinder? _expHead;

        public PageLocation()
        {
            InitializeComponent();
            // 本页自己的 VM：运行时数据经 Shell 取；页面由 Nav 缓存，状态不跨页污染。

            DataContext = AppHost.Current.Env;         // 本页只编辑 Env（定位坐标 / 热容）
            Loaded += (_, _) =>
            {
                var it = AppHost.Current.Nav.Get("item");
                _item = string.IsNullOrEmpty(it) ? "hose" : it;
                AppHost.Current.Bridge.SnapshotUpdated += OnSnapshotUpdated;
                ProbeDm0024("进入页面", force: true);
                // TEMP-SHOT 取证钩子：AFD_LOC_TARGET=1 时把「温度校准位置」行回填到目标位置，
                // 与点「定位」成功后的回填走同一条 Env.SetTarget 路径（截图用，正常不设该变量）。
                if (Environment.GetEnvironmentVariable("AFD_LOC_TARGET") == "1")
                {
                    // ini 坐标要等 CoreBridge 灌进来，故延后一点再回填（500 ms，赶在整窗截图前）
                    _ = Task.Delay(500).ContinueWith(_ => Dispatcher.BeginInvoke(new Action(() =>
                    {
                        var e = AppHost.Current.Env;
                        e.SetTarget(e.D_Data1, e.D_Data2);
                    })));
                }
                ExpHead.TabClicked += OnExpTab;
                _expHead?.Dispose();
                _expHead = ExpHeadBinder.Attach(ExpHead, _item, "loc");
            };
            Unloaded += (_, _) =>
            {
                AppHost.Current.Bridge.SnapshotUpdated -= OnSnapshotUpdated;
                ExpHead.TabClicked -= OnExpTab;
                _expHead?.Dispose();
                _expHead = null;
            };
        }

        /// <summary>页头卡四个页签：信息 / 定位 / 运行 / 结果（结果页下一批接入，本批只提示）。</summary>
        private void OnExpTab(object? sender, string tab)
            => ExpHeadBinder.Navigate(this, tab, _item, "PageLocation");

        private void OnSnapshotUpdated(JsonElement snapshot)
            => ProbeDm0024("持续读取", force: false, snapshot);

        // ---- DM0018 探针：只读全局快照，不发任何写帧 ----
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
            if (!IsLoaded) return;
            var (ok, raw, text) = DescribeDm0024(moment, snapshot ?? AppHost.Current.Bridge.LatestSnapshot);
            if (ok)
            {
                if (force || _lastDmOk != true || _lastDmRaw != raw)
                {
                    AppHost.Current.Status.AppendLog(text);
                    _lastDmOk = true;
                    _lastDmRaw = raw;
                    _lastDmError = "";
                }
            }
            else
            {
                if (force || _lastDmOk != false || _lastDmError != text)
                {
                    AppHost.Current.Status.AppendLog(text);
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
            // 取位只走 Interop\PlcCoord（C# 侧唯一一份）：千 百 十 个，place 1=个…4=千。
            var digits = Interop.PlcCoord.Digits(raw);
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
                ? $"In-place check [{moment}]: temperature segment = {Judge(d3)}, heat-flux segment = {Judge(d2)}, "
                  + $"sample segment = {Judge(d1)} (the 4th digit is unused); "
                  + $"engine confirms temp={Ack("ack_temp")}, heat={Ack("ack_heat")}, sample={Ack("ack_sample")}."
                : $"到位判据[{moment}]：温度段={Judge(d3)}，热流段={Judge(d2)}，样品段={Judge(d1)}（第 4 位不参与判定）；"
                  + $"引擎确认：温度={Ack("ack_temp")}，热流={Ack("ack_heat")}，样品={Ack("ack_sample")}。";
            return (true, raw, text);
        }

        // ---- three locate buttons: one mode word each, nothing else ----
        // 点下时顺带把该行的高度/距离回填到右栏「目标位置」（用户 2026-12-24 口径），
        // 下发失败就不回填，避免目标位置显示一个没下发的坐标。

        private async void BtnLocateTemp_Click(object sender, RoutedEventArgs e)
            => await LocateAsync((Button)sender, "MODE_TEMP_CAL", "温度校准定位", "D0096",
                                 () => (Env.D_Data1, Env.D_Data2));

        private async void BtnLocateHeat_Click(object sender, RoutedEventArgs e)
            => await LocateAsync((Button)sender, "MODE_HEAT_CAL", "热流校准定位", "D0097",
                                 () => (Env.D_Data3, Env.D_Data4));

        private async void BtnLocateSample_Click(object sender, RoutedEventArgs e)
            => await LocateAsync((Button)sender, "MODE_SAMPLE_TEST", "样品测试定位", "D0098",
                                 () => (Env.D_Data5, Env.D_Data6));

        private Task LocateAsync(Button button, string action, string name, string register,
                                 Func<(string? Height, string? Dist)> target)
        {
            return AppHost.Current.Ui.RunAsync(button, AppHost.Current.Status, async () =>
            {
                // 点击瞬间取这一行的坐标（后面下发成功再回填，中途改格子不影响这次的目标显示）
                var (tgtHeight, tgtDist) = target();

                var result = await AppHost.Current.Core.SubmitActionAsync(action, null, 15000);
                if (!IsLoaded) return;
                var (ok, detail) = result;
                var text = ok
                    ? $"{name}：{register}=0001 已下发。{detail}"
                    : $"{name}失败（{register}=0001 未发出）：{detail}";
                AppHost.Current.Status.AppendLog(text);
                Show(text, ok);
                // 下发失败：页面红字之外，状态栏再亮 5 秒（本页可能被切走/被日志盖住）。
                if (!ok) AppHost.Current.Nav.Host?.ShowMessage(text);

                if (!ok) return;

                // 下发成功：把这一行的高度/距离回填到右栏「目标位置」（原型 lc.target 同一口径）。
                Env.SetTarget(tgtHeight, tgtDist);

                // 定位动作成功了：登记“该等哪个回读灯”（DM0018 的十/百/千位）。
                AppHost.Current.Watch.ArmModeWatch(action);

                // 下发后强制打一条；持续读取循环不重启，后面只打变化值。
                ProbeDm0024($"{name} 下发后 0s", force: true);
            });
        }

        // ---- 读当前位置：只读一次 A 区（P3 低优先级，不动机构）----
        private async void BtnReadAr_Click(object sender, RoutedEventArgs e)
        {
            await AppHost.Current.Ui.RunAsync((Button)sender, AppHost.Current.Status, async () =>
            {
                var result = await AppHost.Current.Core.RunAsync(() =>
                {
                    var ok = AppHost.Current.Core.ArRead("once", out var d);
                    return (Ok: ok, Detail: d);
                });
                if (!IsLoaded) return;
                var text = result.Ok
                    ? "读当前位置：已请求读一次 A 区（结果见上方三格与 AR 原始报文）。"
                    : "读当前位置失败：" + result.Detail;
                AppHost.Current.Status.AppendLog(text);
                if (!result.Ok) AppHost.Current.Nav.Host?.ShowMessage(text);
            });
        }

        private async void BtnOrigin_Click(object sender, RoutedEventArgs e)
        {
            await AppHost.Current.Ui.RunAsync((Button)sender, AppHost.Current.Status, async () =>
            {
                // 停止是安全命令：走 DevBus 安全队列，排在所有普通写之前；
                // 这一帧正常几十毫秒就回，超时只给 300 ms，失败当场提示而不是让人干等。
                var result = await AppHost.Current.Core.SubmitActionAsync("STOP_TEST", null, 300);
                if (!IsLoaded) return;
                var (ok, detail) = result;
                var text = ok
                    ? Localization.Lang.Pick($"回原点 / 停止：D001F=0001 已下发。{detail}", $"Origin / stop: D001F=0001 sent. {detail}")
                    : Localization.Lang.Pick($"回原点失败：{detail}", $"Origin failed: {detail}");
                AppHost.Current.Status.AppendLog(text);
                Show(text, ok);
                if (!ok) AppHost.Current.Nav.Host?.ShowMessage(text);
                ProbeDm0024("回原点后", force: true);
            }, safetyCommand: true);
        }

        // ---- 下发坐标：只写 D006E..D0075 八连字，IniSetting.ini 一个字都不动 ----

        private async void BtnSend_Click(object sender, RoutedEventArgs e)
        {
            await AppHost.Current.Ui.RunAsync((Button)sender, AppHost.Current.Status, () => SendAsync(AppHost.Current.Env));
        }

        private async Task SendAsync(EnvironmentViewModel env)
        {
            if (!ReadWords(env, out var values, out var bad))
            {
                var t = $"下发失败：{bad} 不是有效的十进制整数（坐标请填 0..65535，50 = 1 厘米）。";
                AppHost.Current.Status.AppendLog(t);
                Show(t, false);
                return;
            }

            var sendResult = await AppHost.Current.Core.SubmitActionAsync("SEND_POSITION", new { values }, 15000);
            if (!IsLoaded) return;
            var sent = sendResult.Ok;
            var detail = sendResult.Detail;

            string text = sent
                ? Localization.Lang.Pick(
                    $"下发：D006E..D0075 已下发 [{string.Join(",", values)}]。{detail}",
                    $"Send: D006E..D0075 sent [{string.Join(",", values)}]. {detail}")
                : Localization.Lang.Pick(
                    $"下发失败：坐标未下发（{detail}）。IniSetting.ini 未改动。",
                    $"Send failed: coordinates not sent ({detail}). IniSetting.ini untouched.");

            AppHost.Current.Status.AppendLog(text);
            Show(text, sent);
            if (!sent) AppHost.Current.Nav.Host?.ShowMessage(text);
            if (sent) ProbeDm0024("下发坐标后", force: true);
            // 下发成功就把这 8 个字原样留一份：判到位之后那段"续读 2 秒"拿它当目标（不做单位换算）。
            if (sent) env.LastPosWords = values;
        }

        // ---- 读取 ini：把 SCANSHUC11..18 读回界面（只填格子，不下发、不回写）----

        private void BtnReadIni_Click(object sender, RoutedEventArgs e)
        {
            Dictionary<string, string> all;
            try
            {
                all = Services.IniSettingStore.Load();
            }
            catch (Exception ex)
            {
                var t0 = $"读取 ini 失败：{ex.Message}";
                AppHost.Current.Status.AppendLog(t0);
                Show(t0, false);
                return;
            }

            var env = AppHost.Current.Env;
            string Key(string name, string fallback) =>
                all.TryGetValue(name, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : fallback;

            env.D_Data1 = Key("SCANSHUC11", env.D_Data1 ?? "");
            env.D_Data2 = Key("SCANSHUC12", env.D_Data2 ?? "");
            env.D_Data3 = Key("SCANSHUC13", env.D_Data3 ?? "");
            env.D_Data4 = Key("SCANSHUC14", env.D_Data4 ?? "");
            env.D_Data5 = Key("SCANSHUC15", env.D_Data5 ?? "");
            env.D_Data6 = Key("SCANSHUC16", env.D_Data6 ?? "");
            env.D_Data7 = Key("SCANSHUC17", env.D_Data7 ?? "");
            var heatText = Key("SCANSHUC18", "");
            if (double.TryParse(heatText, out var heatVal)) env.HeatCapacity = heatVal;

            var text = Localization.Lang.Pick(
                $"已读取 ini：SCANSHUC11..17 = [{env.D_Data1},{env.D_Data2},{env.D_Data3},{env.D_Data4},{env.D_Data5},{env.D_Data6},{env.D_Data7}]，SCANSHUC18（热容系数）= {env.HeatCapacity}。只填界面，未下发 PLC。",
                $"Loaded from ini: SCANSHUC11..17 = [{env.D_Data1},{env.D_Data2},{env.D_Data3},{env.D_Data4},{env.D_Data5},{env.D_Data6},{env.D_Data7}], SCANSHUC18 (heat capacity) = {env.HeatCapacity}. UI only, nothing sent to PLC.");
            AppHost.Current.Status.AppendLog(text);
            Show(text, true);
        }
        // ---- 只存 ini：坐标 + 热容系数写 IniSetting.ini，不发任何 PLC 帧（PLC 离线也能存）----

        private async void BtnSaveIni_Click(object sender, RoutedEventArgs e)
        {
            await AppHost.Current.Ui.RunAsync((Button)sender, AppHost.Current.Status, () => SaveIniAsync(AppHost.Current.Env));
        }

        private async Task SaveIniAsync(EnvironmentViewModel env)
        {
            if (!ReadWords(env, out var values, out var bad))
            {
                var t = $"保存失败：{bad} 不是有效的十进制整数（坐标请填 0..65535，50 = 1 厘米）。";
                AppHost.Current.Status.AppendLog(t);
                Show(t, false);
                return;
            }

            var heat = (int)Math.Round(env.HeatCapacity);
            var keys = new Dictionary<string, string>
            {
                ["SCANSHUC11"] = values[0],
                ["SCANSHUC12"] = values[1],
                ["SCANSHUC13"] = values[2],
                ["SCANSHUC14"] = values[3],
                ["SCANSHUC15"] = values[4],
                ["SCANSHUC16"] = values[5],
                ["SCANSHUC17"] = values[6],
                ["SCANSHUC18"] = heat.ToString()
            };

            var saveResult = await AppHost.Current.Core.RunAsync(() =>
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

            string text = saveResult.FileSaved
                ? Localization.Lang.Pick(
                    $"已存 ini：SCANSHUC11..17 = [{string.Join(",", values[0..7])}]，SCANSHUC18（热容系数）= {heat}。未下发 PLC。",
                    $"Saved to ini: SCANSHUC11..17 = [{string.Join(",", values[0..7])}], SCANSHUC18 (heat capacity) = {heat}. Nothing sent to PLC.")
                : Localization.Lang.Pick(
                    $"保存失败：IniSetting.ini 未写入（{saveResult.Detail}）。坐标未下发。",
                    $"Save failed: IniSetting.ini not written ({saveResult.Detail}). Nothing sent to PLC.");

            AppHost.Current.Status.AppendLog(text);
            if (!saveResult.FileSaved)
                AppHost.Current.Status.AppendLog("IniSetting.ini 写入失败：" + saveResult.Detail);
            Show(text, saveResult.FileSaved);
        }

        /// <summary>
        /// 七格坐标 → 八连字用的 string[]（第 8 字恒 "0"）。
        /// 「下发坐标」与「只存 ini」共用这一份校验，保证两条路验证口径一致。
        /// </summary>
        private static bool ReadWords(EnvironmentViewModel env, out string[] values, out string bad)
        {
            values = Array.Empty<string>();
            var ok1 = TryWord(env.D_Data1, out var w1, out var b1);
            var ok2 = TryWord(env.D_Data2, out var w2, out var b2);
            var ok3 = TryWord(env.D_Data3, out var w3, out var b3);
            var ok4 = TryWord(env.D_Data4, out var w4, out var b4);
            var ok5 = TryWord(env.D_Data5, out var w5, out var b5);
            var ok6 = TryWord(env.D_Data6, out var w6, out var b6);
            var ok7 = TryWord(env.D_Data7, out var w7, out var b7);
            if (!(ok1 && ok2 && ok3 && ok4 && ok5 && ok6 && ok7))
            {
                bad = b1 + b2 + b3 + b4 + b5 + b6 + b7;   // 只有失败的那一格非空
                return false;
            }

            values = new[]
            {
                w1.ToString(), w2.ToString(), w3.ToString(), w4.ToString(),
                w5.ToString(), w6.ToString(), w7.ToString(), "0"
            };
            bad = "";
            return true;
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
                ? Hmi.Themes.ThemeBrushes.Get("Gray.Text.Brush")
                : Hmi.Themes.ThemeBrushes.Get("Error.State.Brush");
        }

        private void GoBack(object sender, RoutedEventArgs e) => AppHost.Current.Nav.Go(this, "PageRunList", "item=" + _item);

        /// <summary>底部「下一步 → 执行」：直接进本试验的执行页（样品测试运行）。</summary>
        private void GoRun(object sender, RoutedEventArgs e) => AppHost.Current.Nav.Go(this, "PageSampleRun", "item=" + _item);
    }
}





