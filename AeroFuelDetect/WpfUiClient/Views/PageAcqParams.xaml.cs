using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using WpfAppUI.Interop;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Views
{
    /// <summary>
    /// 采集参数页 —— 直接编辑引擎自己的 Modbus\config\modbus.json（唯一配置源）。
    ///
    /// 为什么不再单独存一份 acq_params.json：
    ///   以前本页写 config\acq_params.json，再由 C++ 引擎启动时 ApplyOverrides 去覆盖
    ///   modbus.json，等于引擎依赖界面落盘的文件。界面看到的值和实际生效的值是两份，
    ///   现场改了不生效也查不出来。现在只有一份：本页就地改 modbus.json 的
    ///   modbus_tcp 段，引擎 Init 读的就是它。
    ///
    /// 中文补充：
    ///   - 只改 analog / pt100 两台直连模块的地址块，和 analog 里 pressure / flow
    ///     两个通道的量程与两点标定；slave20 汇总口和所有 _comment 原样保留；
    ///   - 保存前先落一份 modbus.json.bak；
    ///   - 原值1/原值2 两者相等（含都是 0）视为"没填过"，不覆盖已有标定；
    ///   - 地址与标定改完要重启程序生效（引擎启动读一次，不做热加载）；
    ///     量程（eng_low/eng_high）切回曲线页立即生效。
    /// </summary>
    public partial class PageAcqParams : Page
    {
        private bool _refreshing;

        private static readonly string FilePath =
            Path.Combine(AppContext.BaseDirectory, "Modbus", "config", "modbus.json");

        public PageAcqParams()
        {
            InitializeComponent();
            // 页面由 Nav 缓存，状态在本页自己的 VM 里，不跨页污染。
            Loaded += async (_, _) => { LoadFile(); await RefreshStatusAsync(); };
        }

        // ---------------- 读 ----------------

        private void LoadFile()
        {
            try
            {
                if (!File.Exists(FilePath)) { ApplyDefaults(); return; }
                if (JsonNode.Parse(File.ReadAllText(FilePath, Encoding.UTF8)) is not JsonObject root ||
                    root["modbus_tcp"] is not JsonObject mb)
                {
                    ApplyDefaults();
                    return;
                }
                ApplySourceMode(Str(mb["source_mode"]));

                if (FindDev(mb, "analog") is JsonObject a)
                {
                    AnalogIp.Text = Str(a["ip"]); AnalogPort.Text = Str(a["port"]);
                    AnalogUnit.Text = Str(a["unit"]); AnalogFc.Text = Str(a["function"]);
                    AnalogStart.Text = Str(a["start"]); AnalogCount.Text = Str(a["count"]);
                }
                if (FindDev(mb, "pt100") is JsonObject p)
                {
                    PtIp.Text = Str(p["ip"]); PtPort.Text = Str(p["port"]);
                    PtUnit.Text = Str(p["unit"]); PtFc.Text = Str(p["function"]);
                    PtStart.Text = Str(p["start"]); PtCount.Text = Str(p["count"]);
                }
                FillChannel(mb, "pressure", PressureMin, PressureMax, PressureRaw1, PressureRaw2);
                FillChannel(mb, "flow", FlowMin, FlowMax, FlowRaw1, FlowRaw2);
            }
            catch (Exception ex)
            {
                ResultText.Text = Localization.Lang.Pick("读取 Modbus\\config\\modbus.json 失败：" + ex.Message,
                    "Reading Modbus\\config\\modbus.json failed: " + ex.Message);
            }
        }

        private void ApplyDefaults()
        {
            ApplySourceMode("aggregator");
            AnalogIp.Text = "192.168.1.11"; AnalogPort.Text = "502"; AnalogUnit.Text = "1";
            AnalogFc.Text = "4"; AnalogStart.Text = "0"; AnalogCount.Text = "16";
            PtIp.Text = "192.168.1.12"; PtPort.Text = "502"; PtUnit.Text = "1";
            PtFc.Text = "4"; PtStart.Text = "0"; PtCount.Text = "8";
            PressureMin.Text = "0"; PressureMax.Text = "400"; PressureRaw1.Text = "4000"; PressureRaw2.Text = "20000";
            FlowMin.Text = "0"; FlowMax.Text = "20"; FlowRaw1.Text = "4000"; FlowRaw2.Text = "20000";
        }

        private void ApplySourceMode(string? mode)
        {
            bool direct = string.Equals(mode, "direct", StringComparison.OrdinalIgnoreCase);
            RbSrcDirect.IsChecked = direct;
            RbSrcAgg.IsChecked = !direct;
        }

        private void FillChannel(JsonObject mb, string chName, TextBox lo, TextBox hi, TextBox raw1, TextBox raw2)
        {
            if (FindDev(mb, "analog") is not JsonObject dev || dev["channels"] is not JsonArray chs) return;
            foreach (var node in chs)
            {
                if (node is not JsonObject o || Str(o["name"]) != chName) continue;
                lo.Text = Str(o["eng_low"]); hi.Text = Str(o["eng_high"]);
                raw1.Text = Str(o["raw_low"]); raw2.Text = Str(o["raw_high"]);
                return;
            }
        }

        // ---------------- 写 ----------------

        private void BtnSave_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!File.Exists(FilePath))
                {
                    ResultText.Text = Localization.Lang.Pick(
                        "找不到 " + FilePath + "\n请先确认 Modbus\\config\\modbus.json 存在（这是引擎唯一的采集配置）。",
                        "Cannot find " + FilePath + "\nMake sure Modbus\\config\\modbus.json exists — it is the engine's only acquisition config.");
                    return;
                }

                if (JsonNode.Parse(File.ReadAllText(FilePath, Encoding.UTF8)) is not JsonObject root ||
                    root["modbus_tcp"] is not JsonObject mb)
                {
                    ResultText.Text = Localization.Lang.Pick("modbus.json 结构不对：缺 modbus_tcp 段，未写入。",
                        "modbus.json has no modbus_tcp section — nothing was written.");
                    return;
                }

                // 数据源开关：改 modbus_tcp.source_mode（引擎 Init 读它）。
                mb["source_mode"] = RbSrcDirect.IsChecked == true ? "direct" : "aggregator";

                PatchDev(mb, "analog", AnalogIp.Text.Trim(), I(AnalogPort, 502), I(AnalogUnit, 1),
                         I(AnalogFc, 4), I(AnalogStart, 0), I(AnalogCount, 16));
                PatchDev(mb, "pt100", PtIp.Text.Trim(), I(PtPort, 502), I(PtUnit, 1),
                         I(PtFc, 4), I(PtStart, 0), I(PtCount, 8));

                PatchChannel(mb, "pressure", D(PressureMin), D(PressureMax), D(PressureRaw1), D(PressureRaw2));
                PatchChannel(mb, "flow", D(FlowMin), D(FlowMax), D(FlowRaw1), D(FlowRaw2));

                // 先备份再写：现场机器改坏了能拿 .bak 回去。
                File.Copy(FilePath, FilePath + ".bak", true);
                // 中文 _comment 不能被转成 \uXXXX（默认编码器会转义非 ASCII），
                // 否则现场拿记事本看配置文件全是乱码，也失去注释的意义。
                var opts = new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                };
                File.WriteAllText(FilePath, root.ToJsonString(opts) + "\n", new UTF8Encoding(false));

                ResultText.Text = Localization.Lang.Pick(
                    "已保存到 " + FilePath + "（原文件备份为 modbus.json.bak）"
                    + "\n· 数据源（从站汇总 / 直连模块）：引擎启动时读取，改完要重启程序。"
                    + "\n· 曲线 Y 轴量程（eng_low/eng_high）：切回曲线页立即生效，不用重启。"
                    + "\n· 传感器两点标定（原值1/原值2）：引擎启动时读取，改完要重启程序。",
                    "Saved to " + FilePath + " (previous file kept as modbus.json.bak)"
                    + "\n· Data source (slave summary / direct module): read when the engine starts — restart after changes."
                    + "\n· Curve Y range (eng_low/eng_high): takes effect as soon as you go back to the curve page, no restart."
                    + "\n· Two-point sensor calibration (raw values): read when the engine starts — restart after changes.");
                AppHost.Current.Status.AppendLog("采集参数已保存：analog " + AnalogIp.Text + " / pt100 " + PtIp.Text);
                // 曲线页立刻用新量程重画，不用切页、不用重启。
                AxisSync.Raise();
            }
            catch (Exception ex)
            {
                ResultText.Text = Localization.Lang.Pick("保存失败：" + ex.Message, "Save failed: " + ex.Message);
            }
        }

        private static void PatchDev(JsonObject mb, string key, string ip, int port, int unit, int fc, int start, int count)
        {
            if (FindDev(mb, key) is not JsonObject d) return;
            d["ip"] = ip;
            d["port"] = port;
            d["unit"] = unit;
            d["function"] = fc;
            d["start"] = start;
            d["count"] = count;
        }

        private static void PatchChannel(JsonObject mb, string chName, double engLow, double engHigh, double raw1, double raw2)
        {
            if (FindDev(mb, "analog") is not JsonObject dev || dev["channels"] is not JsonArray chs) return;
            foreach (var node in chs)
            {
                if (node is not JsonObject o || Str(o["name"]) != chName) continue;
                o["eng_low"] = engLow;
                o["eng_high"] = engHigh;
                // 原值1 == 原值2（含都是 0）= 没填过，保留文件里已有的两点标定。
                if (raw1 != raw2)
                {
                    o["raw_low"] = raw1;
                    o["raw_high"] = raw2;
                }
                return;
            }
        }

        private static JsonObject? FindDev(JsonObject mb, string key)
        {
            if (mb["devices"] is not JsonArray devs) return null;
            foreach (var node in devs)
            {
                if (node is JsonObject o && Str(o["key"]) == key) return o;
            }
            return null;
        }

        private static string Str(JsonNode? n)
        {
            if (n is null) return "";
            if (n is JsonValue v)
            {
                if (v.TryGetValue<string>(out var s)) return s;
                if (v.TryGetValue<double>(out var d)) return Fmt(d);
                if (v.TryGetValue<int>(out var i)) return i.ToString(CultureInfo.InvariantCulture);
            }
            return n.ToJsonString();
        }

        private async void BtnRefresh_Click(object sender, RoutedEventArgs e) => await RefreshStatusAsync();

        private Task RefreshStatusAsync()
        {
            if (_refreshing) return Task.CompletedTask;
            _refreshing = true;
            try
            {
                var snap = AppHost.Current.Bridge.LatestSnapshot;
                if (!IsLoaded) return Task.CompletedTask;
                if (snap is null) { StatusText.Text = Localization.Lang.Pick("引擎未运行或没有快照。", "The engine is not running or has no snapshot."); return Task.CompletedTask; }
                if (!snap.Value.TryGetProperty("modbus", out var mb) || mb.ValueKind != JsonValueKind.Object)
                {
                    StatusText.Text = Localization.Lang.Pick("快照里没有 modbus 段。", "The snapshot has no modbus section.");
                    return Task.CompletedTask;
                }
                var sb = new StringBuilder();
                if (mb.TryGetProperty("devices", out var devs) && devs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var d in devs.EnumerateArray())
                    {
                        var key = Str(d, "key");
                        var ip = Str(d, "ip");
                        var online = Bool(d, "online");
                        string tag = Str(d, "role") == "aggregator"
                            ? Localization.Lang.Pick("[主源]", "[primary]")
                            : Localization.Lang.Pick("[备用]", "[backup]");
                        sb.AppendLine($"{tag} {key,-8} {ip,-16} " +
                                      (online ? Localization.Lang.Pick("在线", "online")
                                              : Localization.Lang.Pick("离线/无应答", "offline / no reply")) +
                                      $"  ok={Num(d, "ok_count")} err={Num(d, "err_count")}" +
                                      (Str(d, "error") is { Length: > 0 } er ? "  err:" + er : ""));
                        if (d.TryGetProperty("raw", out var raw) && raw.ValueKind == JsonValueKind.Array)
                            sb.AppendLine("         raw = " + raw.ToString());
                        if (d.TryGetProperty("eng", out var eng) && eng.ValueKind == JsonValueKind.Object)
                            sb.AppendLine("         eng = " + eng.ToString());
                    }
                }
                StatusText.Text = sb.Length == 0
                    ? Localization.Lang.Pick("没有配置任何模块。", "No module configured.")
                    : sb.ToString();
            }
            catch (Exception ex)
            {
                StatusText.Text = Localization.Lang.Pick("读取快照失败：" + ex.Message, "Reading snapshot failed: " + ex.Message);
            }
            finally
            {
                _refreshing = false;
            }
            return Task.CompletedTask;
        }

        private static string Fmt(double v)
            => v == Math.Floor(v) ? ((long)v).ToString(CultureInfo.InvariantCulture) : v.ToString(CultureInfo.InvariantCulture);

        private static int I(TextBox box, int def)
        {
            var v = box.Text.Trim();
            if (v.Length == 0) return def;
            return int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var r) ? r : def;
        }

        private static double D(TextBox box)
        {
            var v = box.Text.Trim();
            return double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var r) ? r : 0.0;
        }

        private static string Str(System.Text.Json.JsonElement e, string name)
            => e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";

        private static bool Bool(System.Text.Json.JsonElement e, string name)
            => e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;

        private static string Num(System.Text.Json.JsonElement e, string name)
            => e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number ? p.ToString() : "?";
    }
}
