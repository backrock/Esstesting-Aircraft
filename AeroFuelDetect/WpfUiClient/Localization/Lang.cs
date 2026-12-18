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
    ///
    /// 中文补充（结构说明，改之前务必看完）：
    ///   KeyTable   外壳自己的键（nav.* / status.* 等），Key(k) 只查这张表；
    ///   Zh2En      中文原文 -> 英文的对照表，Apply() 用它替换 XAML 里的字面量；
    ///   Originals  记录每个控件被替换前的中文，切回中文时按它还原，保证无损；
    ///   IsBound    绑定表达式（Binding）的控件跳过，不替换，否则会打断数据绑定；
    ///   Apply()    遍历 Window.Title / Header / Content / TextBlock.Text /
    ///              DataGrid 列头 / TabItem，以及纯字符串 ToolTip。
    ///
    /// 坑：
    ///   1) Zh2En 是字典初始化，重复键会直接编译报错，新增词条前先查重；
    ///   2) 代码里拼出来的文字（字符串拼接、VM 属性）不会自动重算，
    ///      需要页面实现 ILangRefresh.RefreshLang()，并由 MainWindow 统一调用；
    ///   3) 不要在这里翻译数值/单位以外的业务标识（动作名、指令字保持原样）。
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
            ["app.status"] = ("就绪。左侧菜单或页面按钮均可跳转。", "Ready. Use the left menu or the page buttons."),
            ["app.noFrame"] = ("导航容器未就绪。", "Navigation host is not ready."),
            ["app.pageError"] = ("页面打开失败：{0}（{1}）", "Cannot open page: {0} ({1})"),
            ["app.notImpl"] = ("页面 {0} 尚未实现。", "Page {0} is not implemented yet."),
            ["nav.root"] = ("主菜单", "Main menu"),
            ["nav.flame"] = ("燃油火焰冲击", "Fuel flame impact"),
            ["nav.basic"] = ("基本信息", "Basic info"),
            ["nav.position"] = ("位置定位", "Positioning"),
            ["nav.sample"] = ("样品测试", "Sample test"),
            ["nav.acqParams"] = ("采集参数（模块/标定）", "Acquisition parameters"),
            ["nav.status"] = ("状态监视", "Status monitor"),
            ["nav.trend"] = ("曲线", "Trend"),
            ["nav.grpTest"] = ("① 试验业务", "Test business"),
            ["nav.grpParam"] = ("参数与标定", "Parameters & calibration"),
            ["nav.grpCurve"] = ("② 曲线与采集", "Curve & acquisition"),
            ["nav.grpLab"] = ("④ 临时测试（现场）", "Lab / on-site"),
            ["nav.overview"] = ("试验总览", "Test overview"),
            ["nav.hose2"] = ("动力软管组件 2", "Power hose assembly 2"),
            ["nav.penetration"] = ("动力火焰穿透", "Power flame penetration"),
            ["nav.seat"] = ("航空座椅垫", "Aircraft seat cushion"),
            ["nav.mgSeat"] = ("镁合金座椅", "Magnesium alloy seat"),
            ["nav.cargo"] = ("货舱衬垫试验", "Cargo liner test"),
            ["nav.insulation"] = ("隔音隔热抗烧穿", "Acoustic/thermal burn-through"),
            ["nav.hose"] = ("动力软管组件", "Power hose assembly"),
            ["nav.thermoCal"] = ("热电偶校准", "Thermocouple calibration"),
            ["nav.probe"] = ("探针台", "Probe console"),
        };

        public static string Key(string key, params object[] args)
        {
            if (!KeyTable.TryGetValue(key, out var kv)) return key;
            var s = IsEnglish ? kv.En : kv.Zh;
            return args.Length == 0 ? s : string.Format(s, args);
        }

        /// <summary>
        /// 代码里拼出来的字面中文（流程步骤、状态栏这类不会走 XAML 树遍历的文本）
        /// 用这个方法翻；没有词条就原样返回，绝不影响中文。
        /// </summary>
        public static string Translate(string zh)
            => IsEnglish && !string.IsNullOrEmpty(zh) ? (Lookup(zh) ?? zh) : zh;

        /// <summary>
        /// 带变量拼出来的句子用这个：中文 / 英文各写一份，按当前语言取一条。
        /// 例：Pick($"已保存 {n} 项…", $"Saved {n} item(s)…")。
        /// </summary>
        public static string Pick(string zh, string en) => IsEnglish ? en : zh;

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

            // AForm4
            ["Aircraft Materials Fire Test"] = "Aircraft Materials Fire Test",
            ["燃油火焰冲击"] = "Fuel flame impact",
            ["气体分析"] = "Gas analysis",
            ["样品测试"] = "Sample test",
            ["报告查询"] = "Report query",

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
            ["环境温度："] = "Ambient temperature:",
            ["环境湿度："] = "Ambient humidity:",
            ["防火时间："] = "Fire resistance time:",

            // Form1C
            ["位置定位设置（Form1C）"] = "Positioning (Form1C)",
            ["位置定位设置"] = "Positioning setup",
            ["原点"] = "Origin",
            ["高度"] = "Height",
            ["距离"] = "Distance",
            ["温度校准"] = "Temperature calibration",
            ["热流校准"] = "Heat-flux calibration",
            ["安全移动"] = "Safe move",
            ["热容系数"] = "Heat capacity",

            // Form1D
            ["气流速度"] = "Air velocity",
            ["软管内径"] = "Hose inner diameter",
            ["振动"] = "Vibration",
            ["压力"] = "Pressure",
            ["流量"] = "Flow",
            ["剩余"] = "Remaining",
            ["状态"] = "State",
            ["进水温度"] = "Water in",
            ["出水温度"] = "Water out",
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

            // status page
            ["状态监视"] = "Status monitor",
            ["Modbus 仿真（无报文）"] = "Modbus simulation (no frames)",
            ["COM1｜传感器温度采集（ADAM / Modbus RTU）"] = "COM1 | sensor temperatures (ADAM / Modbus RTU)",
            ["COM1｜模拟量通道（压力 / 流量）"] = "COM1 | analogue channels (pressure / flow)",
            ["COM2｜欧姆龙 PLC Host-Link 状态"] = "COM2 | Omron PLC Host-Link status",
            ["AR 原始报文｜A276 起 4 字 + A322 起 2 字（实时只读）"] =
                "AR raw frame | A276 (4 words) + A322 (2 words), live read-only",
            ["温度T1："] = "Temperature T1:",
            ["温度T2："] = "Temperature T2:",
            ["PLC 原始应答帧："] = "PLC raw response frame:",
            ["寄存器解析值："] = "Decoded registers:",
            ["系统运行日志"] = "System log",

            // trend page
            ["压力 / 温度 / 流量曲线"] = "Pressure / temperature / flow trend",
            ["温度"] = "Temperature",
            ["温度段"] = "Temperature stage",
            ["热流段"] = "Heat-flux stage",
            ["样品段"] = "Sample stage",

            // operation page

            // ---------- 样品测试 / 热电偶校准 / 热流校准（三个试验页共用同一批标签） ----------
            ["样品测试（Form1D）"] = "Test screen (Form1D)",
            ["试验边界条件（可编辑，保存写回 IniSetting.ini）"] =
                "Test boundary conditions (editable, saved to IniSetting.ini)",
            ["试件位置气流速度"] = "Air velocity at specimen",
            ["振动频率"] = "Vibration frequency",
            ["振幅"] = "Amplitude",
            ["加速度"] = "Acceleration",
            ["流体压力"] = "Fluid pressure",
            ["水流速率"] = "Water flow rate",
            ["寸"] = "in",
            ["预燃等待 s"] = "Pre-burn wait (s)",
            ["保存边界条件到 IniSetting.ini"] = "Save boundary conditions to IniSetting.ini",
            ["读取设备数据"] = "Live device data",
            ["水流速率 L/min"] = "Water flow rate L/min",
            ["进水口温度 ℃"] = "Inlet water temp (C)",
            ["出水口温度 ℃"] = "Outlet water temp (C)",
            ["液温 ℃"] = "Liquid temp (C)",
            ["平均热流速率 W"] = "Avg heat rate W",
            ["平均热通量 kW/m2"] = "Avg heat flux kW/m2",
            ["流体压力 bar"] = "Fluid pressure bar",
            ["流体温度 ℃"] = "Fluid temp (C)",
            ["流体流量 L/min"] = "Fluid flow L/min",
            ["热电偶平均值"] = "TC average",
            ["测试时间 S"] = "Test time (s)",
            ["时间"] = "Time",
            ["结算热电偶平均值"] = "Settle TC average",
            ["1#热电偶 ℃"] = "TC1 (C)",
            ["2#热电偶 ℃"] = "TC2 (C)",
            ["3#热电偶 ℃"] = "TC3 (C)",
            ["4#热电偶 ℃"] = "TC4 (C)",
            ["5#热电偶 ℃"] = "TC5 (C)",
            ["6#热电偶 ℃"] = "TC6 (C)",
            ["7#热电偶 ℃"] = "TC7 (C)",
            ["进口水温 ℃"] = "Inlet water (C)",
            ["出口水温 ℃"] = "Outlet water (C)",
            ["水流量 L/min"] = "Water flow L/min",
            ["热流速率 W"] = "Heat rate W",
            ["热通量 kW/m2"] = "Heat flux kW/m2",
            ["流体压力 kPa"] = "Fluid pressure kPa",
            ["查看报告"] = "Open report",
            ["导出是自动的（试验结束就落盘）：点击打开报告与数据表所在目录。"] =
                "Export is automatic (written when the test ends): click to open the report / data folder.",

            // ---------- 测试基本信息 ----------
            ["现场手填，点“保存”写回 IniSetting.ini，下次打开自动带入；生成报告时使用。"] =
                "Entered on site, saved to IniSetting.ini on Save and restored next time; used for reports.",
            ["样品名称："] = "Sample name:",
            ["规格型号："] = "Spec / model:",
            ["检测依据："] = "Test basis:",
            ["设备编号："] = "Equipment No.:",
            ["报告编号："] = "Report No.:",
            ["燃油类型："] = "Fuel type:",
            ["检测日期："] = "Test date:",
            ["防火时间 min："] = "Fire time (min):",

            // ---------- 流程进度 ----------
            ["流程进度"] = "Flow progress",
            ["未开始"] = "Not started",
            ["标记已到位"] = "Mark as arrived",
            ["设备迟迟没反馈到位时，人工确认后继续下一步"] =
                "If the device never reports arrival, confirm manually to advance",
            ["尚未接入自动化流程。"] = "Automation flow is not wired.",

            // ---------- 导航 ----------
            ["热电偶校准"] = "Thermocouple calibration",
            ["探针台"] = "Probe console",

            // ---------- 探针台 ----------
            ["本页只跑只读探针，不发任何写帧"] = "This page runs read-only probes only; no write frames are sent",
            ["写设备请用命令行：--io-on / --io-off 各发一帧、人工分两条敲"] =
                "To write the device use the command line: --io-on / --io-off send one frame each - run them separately by hand",
            ["批量探针（跳过已确认）"] = "Batch probes (skip confirmed)",
            ["批量探针（全部重跑）"] = "Batch probes (rerun all)",
            ["查看探针状态"] = "View probe status",
            ["单条探针（手动执行，不看确认状态）"] = "Single probe (run manually, ignores confirmed state)",
            ["HostLink：读 DM0 起 50 字"] = "HostLink: read 50 words from DM0",
            ["DM 全扫（只打非零字）"] = "Full DM scan (non-zero words only)",
            ["CIO 位区（干接点/限位/回读）"] = "CIO bit area (dry contacts / limits / read-back)",
            ["内置模拟量 raw + 换算"] = "Built-in analog raw + conversion",
            ["网口 Modbus（.11/.12，同事维护·仅查曲线）"] = "Ethernet Modbus (.11/.12, maintained by a colleague - trend check only)",
            ["485 Modbus 全参数扫描"] = "485 Modbus full parameter scan",
            ["研华 ASCII 识别（$AAM）"] = "Advantech ASCII identification ($AAM)",
            ["DM36/DM38 联锁摘要"] = "DM36/DM38 interlock summary",
            ["打开 logs 目录"] = "Open logs folder",
            ["清屏"] = "Clear",
            ["未执行"] = "Not run",

            // ---------- 采集参数 ----------
            ["采集参数（模块与标定）"] = "Acquisition parameters (modules & calibration)",
            ["采集参数（Ethernet I/O 模块 + 标定）"] = "Acquisition parameters (Ethernet I/O modules + calibration)",
            ["对应旧 LabVIEW「参数」页（旧 .NET 上位机没有这一页，压力/流量是 LabVIEW 单独采集的）。本页直接改引擎的 config\\modbus.json（唯一采集配置），地址与标定改完重启程序生效。"] =
                "Maps to the old LabVIEW Parameters page (the legacy .NET app had none; pressure/flow came from LabVIEW). This page edits the engine's config\\modbus.json directly (the only acquisition config); restart after changing addresses or calibration.",
            ["保存（写 config\\modbus.json）"] = "Save (writes config\\modbus.json)",
            ["数据源自动切换：127.0.0.1:502 从站 APP 汇总口优先，读不到自动落到 192.168.1.11/.12 主站模块，不需要手动开关。本页直接改引擎的 config\\modbus.json（唯一采集配置），地址与标定改完重启程序生效。"] =
                "Source switches automatically: the slave APP aggregator at 127.0.0.1:502 comes first, falling back to the .11/.12 master modules. No manual switch. This page edits config\\modbus.json (the only acquisition config); restart after changing addresses or calibration.",
            ["模拟量模块（压力 / 流量）"] = "Analog module (pressure / flow)",
            ["IP 地址"] = "IP address",
            ["起始寄存器"] = "Start register",
            ["读取数量"] = "Read count",
            ["端口"] = "Port",
            ["功能码 / 单元号"] = "Function code / unit ID",
            ["PT100 温度模块"] = "PT100 temperature module",
            ["PT100 为模块内部 /100，不做二次标定"] = "PT100 is scaled inside the module (/100); no second calibration",
            ["标定（两点：原值1 → min，原值2 → max）"] = "Calibration (two points: raw 1 -> min, raw 2 -> max)",
            ["最小值 min"] = "Min",
            ["最大值 max"] = "Max",
            ["原值 1"] = "Raw 1",
            ["原值 2"] = "Raw 2",
            ["压力 (bar)"] = "Pressure (bar)",
            ["流量 (L/min)"] = "Flow (L/min)",
            ["温度 (℃)"] = "Temp (C)",
            ["刷新状态"] = "Refresh status",
            ["尚未刷新。"] = "Not refreshed yet.",
            ["模块状态（来自引擎实时快照）"] = "Module status (live snapshot from the engine)",
            ["说明：原值1/原值2 留 0 时 span=0，引擎退回 service.json 的 /100 换算，界面读数标为「未标定」；填了两个实测原值后自动切到两点标定。"] =
                "Note: with raw 1 / raw 2 left at 0 the span is 0, so the engine falls back to the /100 scaling in service.json and readings are marked “uncalibrated”; entering two measured raw values switches to two-point calibration.",

            // ---------- 子菜单（Form1A） ----------
            ["基本信息"] = "Basic info",
            ["位置定位"] = "Positioning",

            // ---------- 状态栏回读小灯（单字标签 + 悬停说明） ----------
            ["温"] = "Temp",
            ["热"] = "Heat",
            ["样"] = "Sample",
            ["气"] = "Gas",
            ["点"] = "Ign",
            ["油"] = "Oil",
            ["供气输出回读"] = "Gas output read-back",
            ["点火输出回读"] = "Ignition output read-back",
            ["喷油输出回读"] = "Fuel-injection output read-back",

            // ---------- 曲线页（自绘，实时 / 历史） ----------
            ["通道："] = "Channel:",
            ["全部（三条分格）"] = "All (three panes)",
            ["数据源："] = "Data source:",
            ["实时采集"] = "Live",
            ["历史文件（CSV）"] = "History file (CSV)",
            ["选择历史文件…"] = "Choose history file…",
            ["Y 轴自适应"] = "Auto Y scale",
            ["小看板"] = "Mini panel",
            ["压力 "] = "Pressure ",
            ["流量 "] = "Flow ",
            ["温度 "] = "Temp ",
            ["小看板（最近 120 秒）"] = "Mini panel (last 120 s)",
            ["收起小看板"] = "Hide the mini panel",
            ["上下拖拽调整小看板高度"] = "Drag up/down to resize the mini panel",
            ["选择报告 CSV、试验/采集 CSV 或旧格式历史 CSV"] =
                "Pick a report CSV, a test/acquisition CSV or a legacy history CSV",
            ["默认关：Y 轴上下限取「采集参数」页手动配置的 压力 min/max、流量 min/max。勾上则按当前数据伸缩，此时配置的 min/max 不参与绘制。"] =
                "Off by default: the Y range uses the pressure min/max and flow min/max configured on the Acquisition parameters page. When checked it follows the current data and those limits are ignored.",
            ["在图上叠三块小曲线：压力 / 流量 / 温度各一条，各自纵轴。再点一次收起。"] =
                "Overlays three mini curves on the chart - pressure / flow / temperature, each with its own axis. Click again to hide.",

            // ---------- 状态页 ----------
            ["压力："] = "Pressure:",
            ["流量："] = "Flow:",

            // ---------- 关窗 / 设备状态（代码拼出来的串） ----------
            ["仿真模式（未连接硬件）"] = "Simulation mode (no hardware connected)",
            ["在线 / PLC 通讯正常"] = "Online / PLC comm OK",
            ["PLC 无应答"] = "PLC not responding",
            ["未知（快照里没有 devices）"] = "Unknown (no devices in the snapshot)",
            ["汇总口(APP)"] = "Aggregator (APP)",
            ["直连模块"] = "Direct module",
            ["未启用（当前不是这一路）"] = "disabled (not the active path)",
            ["待命（主源在线，未轮询）"] = "standby (primary source online, not polled)",
            ["离线/无应答"] = "offline / no response",
            ["在线"] = "online",
            ["下位机未连接（无设备在线）"] = "Device not connected (none online)",

            // ---------- 状态栏 / 状态页 ----------
            ["曲线数据："] = "Curve data:",
            ["结束码："] = "End code:",
            ["当前曲线文件："] = "Current curve file:",

            // ---------- 位置定位 ----------
            ["定位坐标｜高度 / 距离（单位：50 = 1 厘米，十进制填写）"] =
                "Position table | height / distance (unit: 50 = 1 cm, decimal)",
            ["高度坐标"] = "Height",
            ["距离坐标"] = "Distance",
            ["回原点 / 停止试验 → D001F=0001"] = "Origin / stop test -> D001F=0001",
            ["温度校准位置"] = "Temp-calibration position",
            ["热流校准位置"] = "Heat-flux calibration position",
            ["样品测试位置"] = "Sample-test position",
            ["安全移动位置"] = "Safe-move position",
            ["保存（下发坐标 + 回写 ini）"] = "Save (send positions + write ini)",
            ["尚未下发。"] = "Not sent yet.",
            ["功能：界面只发动作名（MODE_TEMP_CAL / MODE_HEAT_CAL / MODE_SAMPLE_TEST / SEND_POSITION）与参数；寄存器、字数、FINS 报文均由 C++ 引擎决定。"] =
                "What it does: the UI only sends an action name (MODE_TEMP_CAL / MODE_HEAT_CAL / MODE_SAMPLE_TEST / SEND_POSITION) plus parameters; registers, word counts and FINS frames are decided by the C++ engine.",
            ["「定位」只发一个模式字（0096/0097/0098=0001），机构按 PLC 里已存的这组坐标移动；「保存」先把上面 8 个数回写 IniSetting.ini，再写成 D006E..D0075 八连字（第 8 字恒 0000，热容系数只写 ini 不下发）。PLC 无应答时坐标仍保存在 ini，不会丢。"] =
                "“Locate” sends only one mode word (0096/0097/0098=0001) and the mechanism moves to the coordinates already stored in the PLC; “Save” first writes the 8 values above back to IniSetting.ini, then writes them as the 8-word block D006E..D0075 (word 8 is always 0000; the heat-capacity factor is written to ini only, never sent). If the PLC does not respond the coordinates are still kept in ini and nothing is lost.",

            // placeholder page

            // ---- 2026-12-11 新增界面（定位页实时位置 / 合并校准页 / 选择弹窗）----
            ["当前位置（实时）"] = "Live position",
            ["旋转"] = "Rotation",
            ["读 A276~A279、A322~A323，每秒刷新；PLC 无应答时显示 --。"] =
                "Reads A276~A279 and A322~A323, refreshed every second; shows -- when the PLC does not answer.",
            ["一次下发 8 个连续寄存器字，起始字由程序固定，无需填写。"] =
                "Sends 8 consecutive register words; the start word is fixed in code, nothing to fill in.",
            ["热电偶校准 + 热流校准"] = "Thermocouple calibration + heat-flux calibration",
            ["热电偶校准 + 热流校准（合并子流程）"] = "Thermocouple + heat-flux calibration (merged sub-flow)",
            ["样品测试（旧 Form1D）"] = "Sample test (legacy Form1D)",
            ["热电偶燃烧 s"] = "Thermocouple burn (s)",
            ["热流燃烧 s"] = "Heat-flux burn (s)",
            ["导出是自动的（回原点 / 关火就落盘）：点击打开数据表 + 检测报告目录。"] =
                "Export is automatic (written on origin / flame-off): click to open the data and report folder.",
            ["预热"] = "Preheat",
            ["热流"] = "Heat flux",
            ["样品"] = "Sample",
            ["秒"] = "s",
            ["保存边界条件与流程时长到 IniSetting.ini"] =
                "Save test conditions and step durations to IniSetting.ini",
            ["旧工程里此入口是空页"] = "Empty page in the legacy project",
            ["燃油火焰冲击 - 子菜单"] = "Fuel flame impingement - submenu",
            ["回读状态字（只读）：DM0018 是限位到位字（旧工程 Form1D 的 WEI1/2/3），十位==1 温度到位、百位==1 热流到位、千位==1 样品到位，个位旧工程不取；DM001A 是输出侧加权字，个位==1 供气通、十位==1 点火通、百位==1 喷油通，其余数值（含 2）都算断。每秒刷新一次。"] =
                "Read-back status words (read-only): DM0018 is the limit/arrival word (legacy WEI1/2/3) — tens digit==1 temperature in place, hundreds==1 heat flux in place, thousands==1 sample in place, units digit is not used by the legacy project; DM001A is the output word — units==1 air supply on, tens==1 ignition on, hundreds==1 fuel injection on; any other value (including 2) counts as off. Refreshed once per second.",

            // 选择弹窗（MainWindow 代码里 new Window 拼出来的那几个字符串）
            ["热电偶校准完成"] = "Thermocouple calibration finished",
            ["热电偶段已烧完。\n要继续跑热流校准，还是现在回原点？"] =
                "Thermocouple stage finished.\nContinue with heat-flux calibration, or return to origin now?",
            ["热电偶段已烧完。\n继续跑热流校准、现在回原点，还是就此停止？"] =
                "Thermocouple stage finished.\nContinue with heat-flux calibration, return to origin, or stop here?",
            ["继续热流校准"] = "Continue heat-flux calibration",
            ["停止"] = "Stop",
            ["只终止本次流程，不下发任何指令，设备保持当前状态"] =
                "Ends this run only; no command is sent and the equipment stays as it is",
            ["选择：停止（流程结束，不下发指令，设备保持当前状态）"] =
                "Choice: stop (run ends here, no command sent, equipment stays as it is",
            ["选择停止失败：流程已不在等待选择状态。"] =
                "Stop choice failed: the flow is no longer waiting for a choice.",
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

            // 悬停提示（纯字符串的 ToolTip 才处理，复杂内容不动）
            if (root is FrameworkElement feTip && feTip.ToolTip is string tip && tip.Length > 0
                && !IsBound(feTip, ToolTipService.ToolTipProperty))
            {
                Swap(feTip, "ToolTip", tip, v => feTip.ToolTip = v);
            }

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
    }
}

