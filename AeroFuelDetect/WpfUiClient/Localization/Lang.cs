using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace WpfAppUI.Localization
{
    public enum UiLang { Zh, En }

    /// <summary>
    /// 中文 / English switch. Two layers:
    ///   1) Key(key)  - strings owned by the shell (menus, breadcrumb, status bar).
    ///   2) Apply(root) - walks the logical tree of a page and rewrites every literal
    ///      Chinese label through the Zh-to-En table, remembering the original so
    ///      switching back is lossless. Bound texts are never touched.
    /// </summary>
    public static class Lang
    {
        public static UiLang Current { get; private set; } = UiLang.Zh;
        public static event EventHandler? Changed;

        public static bool IsEnglish => Current == UiLang.En;

        // ---------- shell keys ----------
        private static readonly Dictionary<string, (string Zh, string En)> KeyTable = new()
        {
            ["app.sub"] = ("航空器材料燃烧测试方法 2.0", "Aircraft Materials Fire Test 2.0"),
            ["app.menu"] = ("功能菜单", "Navigation"),
            ["app.lang"] = ("语言", "Language"),
            ["app.light"] = ("浅色", "Light"),
            ["app.dark"] = ("深色", "Dark"),
            ["app.back"] = ("← 后退", "← Back"),
            ["app.home"] = ("主菜单", "Main menu"),
            ["app.status"] = ("就绪。左侧菜单或页面按钮均可跳转。", "Ready. Use the left menu or the page buttons."),
            ["app.placeholder"] = ("该按钮为旧系统占位，功能未接入。", "Legacy placeholder button - no function wired yet."),
            ["app.noFrame"] = ("导航容器未就绪。", "Navigation host is not ready."),
            ["app.pageError"] = ("页面打开失败：{0}（{1}）", "Cannot open page: {0} ({1})"),
            ["app.notImpl"] = ("页面 {0} 尚未实现。", "Page {0} is not implemented yet."),
            ["nav.root"] = ("主菜单", "Main menu"),
            ["nav.flame"] = ("燃油火焰冲击", "Fuel flame impact"),
            ["nav.basic"] = ("基本信息", "Basic info"),
            ["nav.position"] = ("位置定位", "Positioning"),
            ["nav.sample"] = ("样品测试", "Sample test"),
            ["nav.report"] = ("报告查询", "Report query"),
            ["nav.gas"] = ("气体分析", "Gas analysis"),
            ["nav.gasBurn"] = ("气体分析（材料燃烧）", "Gas analysis (material burning)"),
            ["nav.material"] = ("材料燃烧试验", "Material burning test"),
            ["nav.param"] = ("参数设置", "Parameter setup"),
            ["nav.acqParams"] = ("采集参数（模块/标定）", "Acquisition parameters"),
            ["nav.tempCal"] = ("温度校准", "Temperature calibration"),
            ["nav.heatCal"] = ("热流校准", "Heat-flux calibration"),
            ["nav.energyCal"] = ("热量校准", "Heat calibration"),
            ["nav.erp"] = ("AI-SQL-ERP 接口", "AI-SQL-ERP interface"),
            ["nav.status"] = ("状态监视", "Status monitor"),
            ["nav.trend"] = ("曲线", "Trend"),
            ["nav.trendZoom"] = ("曲线（缩放平移）", "Trend (zoom/pan)"),
            ["nav.operation"] = ("试验操作", "Test operation"),
            ["nav.grpTest"] = ("① 试验业务", "Test business"),
            ["nav.grpParam"] = ("参数与标定", "Parameters & calibration"),
            ["nav.grpCurve"] = ("② 曲线与采集", "Curve & acquisition"),
            ["nav.grpDebug"] = ("③ 调试诊断（调试）", "Debug & diagnostics"),
            ["nav.grpLab"] = ("④ 临时测试（现场）", "Lab / on-site"),
            ["nav.sampleParams"] = ("样品测试参数", "Sample test parameters"),
            ["nav.overview"] = ("试验总览", "Test overview"),
            ["nav.hose2"] = ("动力软管组件 2", "Power hose assembly 2"),
            ["nav.penetration"] = ("动力火焰穿透", "Power flame penetration"),
            ["nav.seat"] = ("航空座椅垫", "Aircraft seat cushion"),
            ["nav.mgSeat"] = ("镁合金座椅", "Magnesium alloy seat"),
            ["nav.cargo"] = ("货舱衬垫试验", "Cargo liner test"),
            ["nav.insulation"] = ("隔音隔热抗烧穿", "Acoustic/thermal burn-through"),
            ["nav.hose"] = ("动力软管组件", "Power hose assembly"),
            ["nav.sub"] = ("子菜单（1A）", "Sub menu (1A)"),
        };

        public static string Key(string key, params object[] args)
        {
            if (!KeyTable.TryGetValue(key, out var kv)) return key;
            var s = IsEnglish ? kv.En : kv.Zh;
            return args.Length == 0 ? s : string.Format(s, args);
        }

        // ---------- literal table (Chinese -> English) ----------
        private static readonly Dictionary<string, string> Zh2En = new()
        {
            // common buttons
            ["返回"] = "Back",
            ["退出"] = "Exit",
            ["保存"] = "Save",
            ["定位"] = "Locate",
            ["回原点"] = "Origin",
            ["开始"] = "Start",
            ["开始试验"] = "Start test",
            ["停止"] = "Stop",
            ["停止试验 / 熄火回原点"] = "Stop test / flame off, origin",
            ["清空曲线"] = "Clear trend",
            ["保存并下发 8 个定位参数"] = "Save and send 8 position values",

            // AForm4
            ["Aircraft Materials Fire Test"] = "Aircraft Materials Fire Test",
            ["燃油火焰冲击"] = "Fuel flame impact",
            ["材料燃烧试验"] = "Material burning test",
            ["气体分析"] = "Gas analysis",
            ["气体分析（材料燃烧）"] = "Gas analysis (material burning)",
            ["参数设置"] = "Parameter setup",
            ["校准（温度/热流/热量）"] = "Calibration (temp / heat flux / heat)",
            ["样品测试"] = "Sample test",
            ["报告查询"] = "Report query",
            ["AI-SQL-ERP 系统接口"] = "AI-SQL-ERP interface",

            // Form6
            ["动力软管组件 2"] = "Power hose assembly 2",
            ["动力火焰穿透"] = "Power flame penetration",
            ["航空座椅垫"] = "Aircraft seat cushion",
            ["镁合金座椅"] = "Magnesium alloy seat",
            ["货舱衬垫"] = "Cargo liner",
            ["隔音隔热抗烧穿"] = "Acoustic / thermal burn-through",
            ["动力软管组件"] = "Power hose assembly",

            // Form1B
            ["测试基本信息"] = "Test basic information",
            ["测试基本信息（来自 IniSetting.ini）"] = "Test basic information (from IniSetting.ini)",
            ["样品/软管编号："] = "Sample / hose No.:",
            ["试验日期："] = "Test date:",
            ["环境温度："] = "Ambient temperature:",
            ["环境湿度："] = "Ambient humidity:",
            ["防火时间："] = "Fire resistance time:",
            ["热容系数："] = "Heat capacity coefficient:",
            ["软管型号："] = "Hose model:",
            ["CSV 输出："] = "CSV output:",
            ["参数改动需回写 IniSetting.ini（下一批实现），本页当前只读显示"] =
                "Edits are written back to IniSetting.ini in the next batch; this page is read-only for now",

            // Form1C
            ["位置定位设置（Form1C）"] = "Positioning (Form1C)",
            ["位置定位设置"] = "Positioning setup",
            ["起始 D 通道地址（C++ 侧下发）：{0}"] = "Start D-channel address (sent by C++): {0}",
            ["定位坐标｜高度 / 距离（原 Form1C 数值取自 IniSetting.ini）"] =
                "Position table | height / distance (values from IniSetting.ini)",
            ["原点"] = "Origin",
            ["高度"] = "Height",
            ["距离"] = "Distance",
            ["温度校准"] = "Temperature calibration",
            ["热流校准"] = "Heat-flux calibration",
            ["安全移动"] = "Safe move",
            ["热容系数"] = "Heat capacity",
            ["停止试验 / 火焰熄灭 / 回原点 → D001F=0001"] = "Stop / flame off / origin -> D001F=0001",
            ["一次下发 8 个字：D006E..D0075 = 高度1 距离1 高度2 距离2 高度3 距离3 安全移动 热容系数"] =
                "One 8-word frame: D006E..D0075 = h1 d1 h2 d2 h3 d3 safe-move heat-capacity",
            ["功能：界面只发动作名 SEND_POSITION 与 8 个参数；起始地址、字数、FINS 报文均由 C++ 引擎决定。"] =
                "The UI only sends SEND_POSITION plus 8 values; address, word count and FINS frame are decided in C++",

            // Form1D
            ["测试界面（Form1D）"] = "Test screen (Form1D)",
            ["测试界面"] = "Test screen",
            ["试验条件（IniSetting.ini / 实时通道）"] = "Test conditions (IniSetting.ini / live channels)",
            ["气流速度"] = "Air velocity",
            ["软管内径"] = "Hose inner diameter",
            ["振动"] = "Vibration",
            ["压力"] = "Pressure",
            ["流量"] = "Flow",
            ["已运行"] = "Elapsed",
            ["剩余"] = "Remaining",
            ["状态"] = "State",
            ["温度｜7 路热电偶 + 进/出水"] = "Temperature | 7 thermocouples + water in/out",
            ["进水温度"] = "Water in",
            ["出水温度"] = "Water out",
            ["热流密度"] = "Heat flux",
            ["序号"] = "No.",
            ["日期"] = "Date",
            ["时间"] = "Time",
            ["压力 bar"] = "Pressure bar",
            ["流量 L/min"] = "Flow L/min",
            ["供气 开"] = "Gas on",
            ["供气 关"] = "Gas off",
            ["点火 开"] = "Ignite on",
            ["点火 关"] = "Ignite off",
            ["喷油 开"] = "Oil on",
            ["喷油 关"] = "Oil off",

            // Form8
            ["校准 / 参数 / 报告（原 Form8A ~ Form8F）"] = "Calibration / parameters / reports (Form8A-8F)",
            ["数值来自 IniSetting.ini 的 [Parameter] 段（CANSHUAxx）"] =
                "Values come from [Parameter] of IniSetting.ini (CANSHUAxx)",
            ["8A 参数设置"] = "8A Parameters",
            ["8B 温度校准"] = "8B Temp calibration",
            ["8C 热流校准"] = "8C Heat-flux calibration",
            ["8D 热量校准"] = "8D Heat calibration",
            ["8E 样品测试"] = "8E Sample test",
            ["8F 报告查询"] = "8F Report query",
            ["下发 4 个参数（D002D..D0030）"] = "Send 4 parameters (D002D..D0030)",
            ["启动子过程 A（D0022）"] = "Start sub-process A (D0022)",
            ["启动子过程 B（D0023）"] = "Start sub-process B (D0023)",
            ["启动子过程 C（D0024）"] = "Start sub-process C (D0024)",
            ["启动子过程 D（D0025）"] = "Start sub-process D (D0025)",
            ["模式：温度校准 → D0096=0001；燃烧器组 → D001E"] = "Mode: temp calibration -> D0096=0001; burner -> D001E",
            ["温度校准模式"] = "Temperature calibration mode",
            ["燃烧器 开"] = "Burner on",
            ["燃烧器 关"] = "Burner off",
            ["校准曲线与系数：CANSHUA31..39（1.1 ~ 9.1），待标定表接入后绘制"] =
                "Curves and coefficients: CANSHUA31..39 (1.1-9.1), drawn once the calibration table is wired",
            ["模式：热流校准 → D0097=0001"] = "Mode: heat-flux calibration -> D0097=0001",
            ["热流校准模式"] = "Heat-flux calibration mode",
            ["热量校准使用同一套热流通道，记录 180 s 段（D0024 子过程）"] =
                "Heat calibration uses the same heat-flux channel, 180 s segment (sub-process D0024)",
            ["热量校准模式（D0097）"] = "Heat calibration mode (D0097)",
            ["启动子过程 C（D0024）"] = "Start sub-process C (D0024)",
            ["模式：样品测试 → D0098=0001；时长取 SCANSHUC10"] =
                "Mode: sample test -> D0098=0001; duration from SCANSHUC10",
            ["剩余时间：{0}"] = "Remaining: {0}",
            ["样品测试模式"] = "Sample test mode",
            ["旧系统报告由 Excel 模板生成：RYTestReport1~4.xlsx + 检测报告.xlsx（已迁到 Assets\\Legacy）。xlsx 直填导出待实现，本页先列出可用模板。"] =
                "Reports were built from Excel templates (RYTestReport1-4.xlsx, 检测报告.xlsx, now in Assets\\Legacy). Direct xlsx export is next; this page lists the templates.",

            // status page
            ["状态监视"] = "Status monitor",
            ["COM1｜传感器温度采集（ADAM / Modbus RTU）"] = "COM1 | sensor temperatures (ADAM / Modbus RTU)",
            ["COM1｜模拟量通道（压力 / 流量）"] = "COM1 | analogue channels (pressure / flow)",
            ["COM2｜欧姆龙 PLC Host-Link 状态"] = "COM2 | Omron PLC Host-Link status",
            ["温度T1："] = "Temperature T1:",
            ["温度T2："] = "Temperature T2:",
            ["PLC 原始应答帧："] = "PLC raw response frame:",
            ["寄存器解析值："] = "Decoded registers:",
            ["结束码：{0}"] = "End code: {0}",
            ["当前时序步骤：{0}"] = "Sequence step: {0}",
            ["当前数据文件：{0}"] = "Current data file: {0}",
            ["系统运行日志"] = "System log",

            // trend page
            ["压力 / 温度 / 流量曲线"] = "Pressure / temperature / flow trend",
            ["曲线量程配置（各通道按自身量程归一化显示）"] =
                "Range setup (each channel normalised to its own range)",
            ["压力下限"] = "Pressure min",
            ["压力上限"] = "Pressure max",
            ["温度下限"] = "Temperature min",
            ["温度上限"] = "Temperature max",
            ["流量下限"] = "Flow min",
            ["流量上限"] = "Flow max",
            ["时间窗(s)"] = "Time window (s)",
            ["温度"] = "Temperature",
            ["等待数据…（CppService 未运行或未连接）"] = "Waiting for data... (engine not running / no link)",
            ["已连接以太网模块，尚未收到有效数据，当前显示历史 / 模拟曲线"] =
                "Ethernet modules online, no valid data yet; showing history / simulated curve",
            ["PLC 通讯正常、以太网模块无应答，当前显示历史 / 模拟曲线"] =
                "PLC link OK, Ethernet modules not answering; showing history / simulated curve",

            // operation page
            ["试验操作"] = "Test operation",
            ["试验流程控制"] = "Test flow control",
            ["试验运行标记："] = "Run flag:",
            ["输出控制｜点火 / 电磁阀"] = "Outputs | ignition / solenoid",
            ["输出1 打开(点火1)"] = "Output 1 on (ignition 1)",
            ["输出1 关闭"] = "Output 1 off",
            ["输出2 打开(点火2)"] = "Output 2 on (ignition 2)",
            ["输出2 关闭"] = "Output 2 off",
            ["输出3 打开(电磁阀)"] = "Output 3 on (solenoid)",
            ["输出3 关闭"] = "Output 3 off",
            ["说明：按钮只下发动作名（OUT1_ON / OUT2_ON / OUT3_ON …），寄存器与报文由服务端 action_map 决定"] =
                "Buttons only send an action name; registers and frames are resolved by the action map in C++",
            ["模式切换（底层 PLC）"] = "Mode switch (PLC)",
            ["热流校准模式"] = "Heat-flux calibration mode",
            ["对应动作名：MODE_TEMP_CAL / MODE_HEAT_CAL / MODE_SAMPLE_TEST"] =
                "Action names: MODE_TEMP_CAL / MODE_HEAT_CAL / MODE_SAMPLE_TEST",

            // placeholder page
            ["（旧工程此页面的控件按原布局保留占位，功能未接线；按钮点击无动作）"] =
                "(Legacy page kept as a layout placeholder; the controls are not wired)",
        };

        private static string? Lookup(string zh)
        {
            if (string.IsNullOrWhiteSpace(zh)) return null;
            if (Zh2En.TryGetValue(zh, out var en)) return en;
            var trimmed = zh.Trim();
            if (trimmed != zh && Zh2En.TryGetValue(trimmed, out en)) return en;
            return null;
        }

        // ---------- switch ----------
        public static void Set(UiLang lang)
        {
            if (Current == lang) return;
            Current = lang;

            // Content first, chrome second: the shell (menu tree, breadcrumb, bar
            // labels) is rebuilt from code after the page literals are swapped.
            if (Application.Current != null)
            {
                foreach (Window w in Application.Current.Windows)
                {
                    Apply(w);
                }
            }

            Changed?.Invoke(null, EventArgs.Empty);
        }

        // ---------- tree walk ----------
        private sealed class Slots { public readonly Dictionary<string, object?> Values = new(); }
        private static readonly ConditionalWeakTable<DependencyObject, Slots> Originals = new();

        public static void Apply(DependencyObject? root)
        {
            if (root == null) return;

            switch (root)
            {
                case Window win:
                    if (!string.IsNullOrWhiteSpace(win.Title)) Swap(win, "Title", win.Title, v => win.Title = v);
                    break;

                case Page page:
                    if (!string.IsNullOrWhiteSpace(page.Title)) Swap(page, "Title", page.Title, v => page.Title = v);
                    break;

                case Frame frame:
                    if (frame.Content is DependencyObject fc) Apply(fc);
                    break;

                case HeaderedContentControl hcc:
                    if (!IsBound(hcc, HeaderedContentControl.HeaderProperty) && hcc.Header is string sh)
                        Swap(hcc, "Header", sh, v => hcc.Header = v);
                    break;

                case HeaderedItemsControl hic:
                    if (!IsBound(hic, HeaderedItemsControl.HeaderProperty) && hic.Header is string sh2)
                        Swap(hic, "Header", sh2, v => hic.Header = v);
                    break;

                case ContentControl cc:
                    if (!IsBound(cc, ContentControl.ContentProperty) && cc.Content is string sc && sc.Length > 0)
                        Swap(cc, "Content", sc, v => cc.Content = v);
                    break;

                case TextBlock tb:
                    if (!IsBound(tb, TextBlock.TextProperty) && !string.IsNullOrWhiteSpace(tb.Text))
                        Swap(tb, "Text", tb.Text, v => tb.Text = v);
                    break;

                case DataGrid dg:
                    foreach (var col in dg.Columns)
                    {
                        if (col.Header is string h)
                            Swap(col, "Header", h, v => col.Header = v);
                    }
                    break;
            }

            if (root is TabControl tc)
            {
                foreach (var item in tc.Items)
                    if (item is TabItem ti) Apply(ti);
            }

            foreach (var child in LogicalTreeHelper.GetChildren(root))
            {
                if (child is DependencyObject d) Apply(d);
            }
        }

        private static bool IsBound(DependencyObject el, DependencyProperty prop)
            => BindingOperations.GetBinding(el, prop) != null;

        private static void Swap(DependencyObject el, string slot, string current, Action<string> setter)
        {
            var slots = Originals.GetOrCreateValue(el);
            if (IsEnglish)
            {
                if (!slots.Values.ContainsKey(slot)) slots.Values[slot] = current;
                var zh = slots.Values[slot] as string;
                if (zh == null) return;
                var en = Lookup(zh);
                if (en != null && !string.Equals(current, en, StringComparison.Ordinal)) setter(en);
            }
            else
            {
                if (slots.Values.TryGetValue(slot, out var zhObj) && zhObj is string zh &&
                    !string.Equals(current, zh, StringComparison.Ordinal))
                {
                    setter(zh);
                }
            }
        }

        /// <summary>Translate a literal set from code (Chinese) into the current UI language.</summary>
        public static string Map(string zh)
        {
            if (!IsEnglish) return zh;
            return Lookup(zh) ?? zh;
        }
    }
}

