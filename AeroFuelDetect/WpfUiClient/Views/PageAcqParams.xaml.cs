using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using WpfAppUI.Interop;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Views
{
    /// <summary>
    /// 采集参数页 (the LabVIEW 「参数」 tab the old .NET software never had).
    /// Edits the two Modbus TCP modules and the pressure / flow two-point calibration,
    /// saves them to config\acq_params.json, and shows the live module status taken
    /// from the engine snapshot (online / error / ok_count / err_count / raw).
    /// The engine applies this file on top of service.json at startup.
    ///
    /// 中文补充：
    ///   - 本页只改"采集"，不改 PLC；保存后要在引擎启动时 ApplyOverrides 才生效，
    ///     所以改完提示"重启程序生效"，不做热加载（避免标定参数半生效）；
    ///   - 「采集参数」菜单是从"参数与标定"里挪出来的：它决定曲线画什么、怎么换算，
    ///     与试验参数无关；
    ///   - 两块模块的在线状态取自快照里的 modbus 段，掉线会显示错误原文。
    /// </summary>
    public partial class PageAcqParams : Page
    {
        private bool _refreshing;

        private sealed class Doc
        {
            /// <summary>"aggregator" = 从站 APP 汇总口（默认）；"direct" = 直连 .11/.12。</summary>
            public string source_mode { get; set; } = "aggregator";
            public DevDoc[] devices { get; set; } = Array.Empty<DevDoc>();
            public System.Collections.Generic.Dictionary<string, CalDoc> channels { get; set; } = new();
        }

        private sealed class DevDoc
        {
            public string key { get; set; } = "";
            public string ip { get; set; } = "";
            public int port { get; set; } = 502;
            public int unit { get; set; } = 1;
            public int function { get; set; } = 4;
            public int start { get; set; }
            public int count { get; set; }
        }

        private sealed class CalDoc
        {
            public double min { get; set; }
            public double max { get; set; }
            public double raw1 { get; set; }
            public double raw2 { get; set; }
        }

        private static readonly string FilePath =
            Path.Combine(AppContext.BaseDirectory, "Modbus", "config", "acq_params.json");

        public PageAcqParams()
        {
            InitializeComponent();
            Loaded += async (_, _) => { LoadFile(); await RefreshStatusAsync(); };
        }

        private void LoadFile()
        {
            try
            {
                if (!File.Exists(FilePath)) { ApplyDefaults(); return; }
                var doc = JsonSerializer.Deserialize<Doc>(File.ReadAllText(FilePath, Encoding.UTF8));
                if (doc is null) { ApplyDefaults(); return; }
                ApplySourceMode(doc.source_mode);

                foreach (var d in doc.devices)
                {
                    if (d.key == "analog")
                    {
                        AnalogIp.Text = d.ip; AnalogPort.Text = d.port.ToString();
                        AnalogUnit.Text = d.unit.ToString(); AnalogFc.Text = d.function.ToString();
                        AnalogStart.Text = d.start.ToString(); AnalogCount.Text = d.count.ToString();
                    }
                    else if (d.key == "pt100")
                    {
                        PtIp.Text = d.ip; PtPort.Text = d.port.ToString();
                        PtUnit.Text = d.unit.ToString(); PtFc.Text = d.function.ToString();
                        PtStart.Text = d.start.ToString(); PtCount.Text = d.count.ToString();
                    }
                }
                if (doc.channels.TryGetValue("pressure", out var p))
                {
                    PressureMin.Text = Fmt(p.min); PressureMax.Text = Fmt(p.max);
                    PressureRaw1.Text = Fmt(p.raw1); PressureRaw2.Text = Fmt(p.raw2);
                }
                if (doc.channels.TryGetValue("flow", out var f))
                {
                    FlowMin.Text = Fmt(f.min); FlowMax.Text = Fmt(f.max);
                    FlowRaw1.Text = Fmt(f.raw1); FlowRaw2.Text = Fmt(f.raw2);
                }
            }
            catch (Exception ex)
            {
                ResultText.Text = Localization.Lang.Pick("读取 Modbus\\config\\acq_params.json 失败：" + ex.Message,
                    "Reading Modbus\\config\\acq_params.json failed: " + ex.Message);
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

        private void BtnSave_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var doc = new Doc();
                doc.source_mode = RbSrcDirect.IsChecked == true ? "direct" : "aggregator";
                var list = new System.Collections.Generic.List<DevDoc>
                {
                    new DevDoc
                    {
                        key = "analog", ip = AnalogIp.Text.Trim(), port = I(AnalogPort, 502),
                        unit = I(AnalogUnit, 1), function = I(AnalogFc, 4),
                        start = I(AnalogStart, 0), count = I(AnalogCount, 16)
                    },
                    new DevDoc
                    {
                        key = "pt100", ip = PtIp.Text.Trim(), port = I(PtPort, 502),
                        unit = I(PtUnit, 1), function = I(PtFc, 4),
                        start = I(PtStart, 0), count = I(PtCount, 8)
                    }
                };
                doc.devices = list.ToArray();
                doc.channels["pressure"] = new CalDoc
                {
                    min = D(PressureMin), max = D(PressureMax),
                    raw1 = D(PressureRaw1), raw2 = D(PressureRaw2)
                };
                doc.channels["flow"] = new CalDoc
                {
                    min = D(FlowMin), max = D(FlowMax),
                    raw1 = D(FlowRaw1), raw2 = D(FlowRaw2)
                };

                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var json = JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(FilePath, json, new UTF8Encoding(false));

                ResultText.Text = Localization.Lang.Pick(
                    "已保存到 " + FilePath +
                    "\n· 数据源（从站汇总 / 直连模块）：引擎启动时读取，改完要重启程序。"
                    + "\n· 曲线 Y 轴量程（min/max）：切回曲线页立即生效，不用重启。"
                    + "\n· 传感器两点标定（原值1/原值2）：引擎启动时读取，改完要重启程序。",
                    "Saved to " + FilePath +
                    "\n· Data source (slave summary / direct module): read when the engine starts — restart after changes."
                    + "\n· Curve Y range (min/max): takes effect as soon as you go back to the curve page, no restart."
                    + "\n· Two-point sensor calibration (raw1/raw2): read when the engine starts — restart after changes.");
                if (DataContext is MainViewModel vm)
                    vm.AppendLog("采集参数已保存：analog " + AnalogIp.Text + " / pt100 " + PtIp.Text);
                // 曲线页立刻用新量程重画，不用切页、不用重启。
                AxisSync.Raise();
            }
            catch (Exception ex)
            {
                ResultText.Text = Localization.Lang.Pick("保存失败：" + ex.Message, "Save failed: " + ex.Message);
            }
        }

        private async void BtnRefresh_Click(object sender, RoutedEventArgs e) => await RefreshStatusAsync();

        private Task RefreshStatusAsync()
        {
            if (_refreshing) return Task.CompletedTask;
            _refreshing = true;
            try
            {
                var snap = CoreBridge.LatestSnapshot;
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
            => v == Math.Floor(v) ? ((long)v).ToString() : v.ToString(CultureInfo.InvariantCulture);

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

        private static string Str(JsonElement e, string name)
            => e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";

        private static bool Bool(JsonElement e, string name)
            => e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;

        private static string Num(JsonElement e, string name)
            => e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number ? p.ToString() : "?";
    }
}
