using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

using WpfAppUI.Model;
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
    ["nav.result"] = ("结果", "Result"),
            ["nav.acqParams"] = ("采集参数（模块/标定）", "Acquisition parameters"),
            ["nav.status"] = ("状态监视", "Status monitor"),
            ["nav.trend"] = ("曲线", "Trend"),
            // 2026-12-24 左菜单按原型扁平化：五项分组标题 + 十个条目（文案与原型 i18n 一致）
            ["nav.dashboard"] = ("工作台", "Dashboard"),
            ["nav.newtest"] = ("新建试验", "New Test"),
            ["nav.tests"] = ("试验列表", "Test Runs"),
            ["nav.reports"] = ("报告", "Reports"),
            ["nav.acq"] = ("采集参数", "Acquisition"),
            ["nav.diag"] = ("通讯诊断", "Diagnostics"),
            ["nav.settings"] = ("设置", "Settings"),
            ["nav.grp.work"] = ("试验", "TEST"),
            ["nav.grp.cal"] = ("校准", "CALIBRATION"),
            ["nav.grp.data"] = ("数据", "DATA"),
            ["nav.grp.dev"] = ("设备", "DEVICE"),
            ["nav.grpTest"] = ("① 试验业务", "Test business"),
            ["nav.grpParam"] = ("参数与标定", "Parameters & calibration"),
            ["nav.grpCurve"] = ("② 曲线与采集", "Curve & acquisition"),
            ["nav.grpLab"] = ("④ 临时测试（现场）", "Lab / on-site"),
            ["nav.overview"] = ("试验总览", "Test overview"),
            ["nav.hose2"] = ("动力软管组件 2", "Power hose assembly 2"),
            ["nav.sampleType"] = ("样品测试", "Sample test"),
            ["nav.penetration"] = ("动力火焰穿透", "Power flame penetration"),
            ["nav.seat"] = ("航空座椅垫", "Aircraft seat cushion"),
            ["nav.mgSeat"] = ("镁合金座椅", "Magnesium alloy seat"),
            ["nav.cargo"] = ("货舱衬垫试验", "Cargo liner test"),
            ["nav.insulation"] = ("隔音隔热抗烧穿", "Acoustic/thermal burn-through"),
            ["nav.hose"] = ("动力软管组件", "Power hose assembly"),
            ["nav.thermoCal"] = ("热电偶校准", "Thermocouple calibration"),
            ["nav.heatCal"] = ("热流校准", "Heat-flux calibration"),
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

        /// <summary>
        /// 带数值的句子走这个：词典里存“模板”（用 {0}/{1} 占位），英文模板也只在词典里写一份。
        /// 例：Format("温度段保温 {0}", "5 分钟") → 英文 "Temperature hold 5 min"。
        /// 模板查不到就退回中文模板，保证不会因为缺词条炸掉。
        /// </summary>
        public static string Format(string zhTemplate, params object[] args)
        {
            var template = IsEnglish ? (Lookup(zhTemplate) ?? zhTemplate) : zhTemplate;
            return string.Format(System.Globalization.CultureInfo.InvariantCulture, template, args);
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

            // Form1D
            ["气流速度"] = "Air velocity",
            ["软管内径"] = "Hose inner diameter",
            ["振动"] = "Vibration",
            ["压力"] = "Pressure",
            ["流量"] = "Flow",
            ["水流量"] = "Water flow",
            ["进水"] = "Inlet",
            ["出水"] = "Outlet",
            ["进口温度"] = "Inlet temp",
            ["出口温度"] = "Outlet temp",
            ["热流速率"] = "Heat rate",
            ["热通量"] = "Heat flux",
            ["待机"] = "Standby",
            ["温度段（七个热电偶）"] = "Temperature stage (7 thermocouples)",
            ["仿真模式"] = "Simulation mode",
            ["启动中"] = "Starting",
            ["实时"] = "Live",

            // ---------- 流程步骤名（FlowDefinitionsModel 里 Name(...) 那一串，显示在段内步骤列表） ----------
            ["温度校准 0096"] = "Temperature calibration 0096",
            ["温度校准定位 0096"] = "Temperature calibration position 0096",
            ["热流校准 0097"] = "Heat-flux calibration 0097",
            ["热流校准定位 0097"] = "Heat-flux calibration position 0097",
            ["回温度校准 0096"] = "Return temperature calibration 0096",
            ["回热流校准 0097"] = "Return heat-flux calibration 0097",
            ["样品测试 0098"] = "Sample test 0098",
            ["等 DM0018 十位（温度到位）"] = "Wait DM0018 bit 1 (temperature in place)",
            ["等 DM0018 百位（热流到位）"] = "Wait DM0018 bit 2 (heat-flux in place)",
            ["等 DM0018 千位（样品到位）"] = "Wait DM0018 bit 3 (sample in place)",
            ["流程结束（不回原点）"] = "Flow finished (no homing)",
            ["预热 + 温度段"] = "Preheat + temperature stage",

            // ---------- 带数值的句子模板（Lang.Format 用，{0}/{1} 是占位；英文只在这里写一份） ----------
            ["预燃等待 {0} 秒"] = "Pre-burn wait {0} s",
            ["热电偶燃烧计时 {0} 秒"] = "Thermocouple burn timer {0} s",
            ["热流燃烧计时 {0} 秒"] = "Heat-flux burn timer {0} s",
            ["样品段 {0}"] = "Sample stage {0}",
            ["预热 {0}"] = "Preheat {0}",
            ["温度段保温 {0}"] = "Temperature hold {0}",
            ["热流段保温 {0}"] = "Heat-flux hold {0}",

            // ---------- 步骤名口语版（FlowDefinitionsModel.FriendlyStepName 的值，界面直接显示这一版） ----------
            ["预热 5 分钟"] = "Preheat 5 min",
            ["切到温度校准"] = "Switch to temp calibration",
            ["移动到温度校准位"] = "Move to temp-cal position",
            ["切到热流校准"] = "Switch to heat-flux calibration",
            ["移动到热流校准位"] = "Move to heat-flux position",
            ["切到样品测试"] = "Switch to sample test",
            ["回到热流校准位"] = "Back to heat-flux position",
            ["回到温度校准位"] = "Back to temp-cal position",
            ["停止并回原点"] = "Stop and return to origin",
            ["温度段保温 5 分钟"] = "Temp phase 5 min",
            ["热流段保温 5 分钟"] = "Heat-flux phase 5 min",
            ["样品段运行（按设定时长）"] = "Sample phase (configured duration)",
            ["等设备温度位到位"] = "Wait for the temp position",
            ["等设备热流位到位"] = "Wait for the heat-flux position",
            ["等设备样品位到位"] = "Wait for the sample position",
            ["结算热电偶平均值（定格 120 秒均值）"] = "Settle thermocouple average (frozen 120 s mean)",
            ["预燃等待（按页面设定）"] = "Pre-burn wait (page setting)",
            ["燃烧计时（按页面设定）"] = "Burn timing (page setting)",
            ["热流燃烧计时（按页面设定）"] = "Heat-flux burn timing (page setting)",
            ["等待选择：继续热流校准 / 回原点 / 停止"] = "Choice: continue heat-flux / return to origin / stop",

            // ---------- 流程标题（FlowDefinitionsModel.Title） ----------
            ["热电偶校准（新增子流程）"] = "Thermocouple calibration (sub-flow)",
            ["热流校准（新增子流程）"] = "Heat-flux calibration (sub-flow)",
            ["热电偶校准 + 热流校准（合并子流程）"] = "Thermocouple + heat-flux calibration (merged sub-flow)",

            // ---------- XAML 里的整段说明文字（一个属性一句，必须整句对上才翻） ----------
            ["保存（写 config\\modbus.json）"] = "Save (writes config\\modbus.json)",
            ["报告来自 Ui\\data\\RYREPT2，一个文件一行；文件名格式「报告类型_样品名称_日期_时间」，旧文件没有样品名称时该列显示占位横杠。"] =
                "Reports come from Ui\\data\\RYREPT2, one file per report; the file name is “type_sample_date_time”, older files without a sample name show a dash in that column.",
            ["打开 runs\\<试验编号> 目录（run.json + raw.json）"] = "Open the runs\\<run id> folder (run.json + raw.json)",
            ["切到英文：页面上的固定文字整块换英文；切回中文即原样还原"] =
                "Switch to English: fixed texts on every page change as a whole; switching back restores Chinese.",
            ["数据源自动切换：127.0.0.1:502 从站 APP 汇总口优先，读不到自动落到 192.168.1.11/.12 主站模块，不需要手动开关。本页直接改引擎的 config\\modbus.json（唯一采集配置），地址与标定改完重启程序生效。"] =
                "Data source switches automatically: slave aggregate 127.0.0.1:502 first, falling back to master modules 192.168.1.11/.12, no manual switch needed. This page edits the engine's config\\modbus.json (the only acquisition config); address and calibration changes take effect after restart.",
            ["一条试验一行（Ui\\data\\runs 下每个实例一份 run.json）；校准不是试验，不进本表。"] =
                "One row per test run (each instance keeps its own run.json under Ui\\data\\runs); calibration runs are not tests and are not listed here.",
            ["主题切换立即生效，整机（含顶栏、日志、曲线）一起换色；语言切换也立即生效，所有页面一起切换，不用重启。"] =
                "Theme switch applies instantly to the whole app (top bar, log, charts); language switch also applies instantly to every page, no restart needed.",
            ["最近报告来自 Ui\\data\\RYREPT2，一个报告一个文件。最后一帧与通讯计数由主站进程统计，界面本期留空。"] =
                "Recent reports come from Ui\\data\\RYREPT2, one file per report. The last frame and link counters are produced by the master process and are left blank in this version.",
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
            ["回热流段"] = "Return heat-flux stage",
            ["回温度段"] = "Return temperature stage",
            ["已停止"] = "Stopped",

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
            ["热流速率 W"] = "Heat rate W",
            ["热通量 kW/m2"] = "Heat flux kW/m2",
            ["流体压力 bar"] = "Fluid pressure bar",
            ["流体温度 ℃"] = "Fluid temp (C)",
            ["流体流量 L/min"] = "Fluid flow L/min",
            ["热电偶平均值"] = "TC average",
            ["测试时间 S"] = "Test time (s)",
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
            ["未连接"] = "Not connected",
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
            ["仿真模式（未发帧）"] = "Simulation mode (no frame sent)",
            ["PLC 启动中"] = "PLC starting",
            ["未启用"] = "Disabled",
            ["待命"] = "Standby",
            ["离线"] = "Offline",
            ["检测报告"] = "Test report",
            ["流程完成"] = "Flow completed",
            ["中途停止"] = "Stopped mid-way",
            ["异常停止"] = "Stopped abnormally",
            ["（本机标定换算）"] = " (converted locally)",
            ["（APP 已算工程量）"] = " (engineering values computed by the APP)",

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
            ["「定位」只发一个模式字（0096/0097/0098=0001），机构按 PLC 里已存的这组坐标移动；「保存」先把上面 8 个数回写 IniSetting.ini，再写成 D006E..D0075 八连字（第 8 字恒 0000）。PLC 无应答时坐标仍保存在 ini，不会丢。"] =
                "“Locate” sends only one mode word (0096/0097/0098=0001) and the mechanism moves to the coordinates already stored in the PLC; “Save” first writes the 8 values above back to IniSetting.ini, then writes them as the 8-word block D006E..D0075 (word 8 is always 0000). If the PLC does not respond the coordinates are still kept in ini and nothing is lost.",

            // placeholder page

            // ---- 2026-12-11 新增界面（定位页实时位置 / 合并校准页 / 选择弹窗）----
            ["当前位置（实时）"] = "Live position",
            ["旋转"] = "Rotation",
            ["读 A276~A279、A322~A323，每秒刷新；PLC 无应答时显示 --。"] =
                "Reads A276~A279 and A322~A323, refreshed every second; shows -- when the PLC does not answer.",
            ["一次下发 8 个连续寄存器字，起始字由程序固定，无需填写。"] =
                "Sends 8 consecutive register words; the start word is fixed in code, nothing to fill in.",
            ["热电偶校准 + 热流校准"] = "Thermocouple calibration + heat-flux calibration",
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

            // 流程结束（不回原点）：两类校准页共用
            ["热电偶校准完成"] = "Thermocouple calibration finished",
            ["只终止本次流程，不下发任何指令，设备保持当前状态"] =
                "Ends this run only; no command is sent and the equipment stays as it is",
            // ============ 2026-12-28 补全：XAML 字面量覆盖（按页面分组，键必须与 XAML 原文逐字一致）============
            // ---- 通用字段名（多个页面共用，只出现一次）----
            ["刷新"] = "Refresh",
            ["报告"] = "Report",
            ["报告编号"] = "Report No.",
            ["样品名称"] = "Sample name",
            ["试验编号"] = "Test No.",
            ["试验类型"] = "Test type",
            ["开始时间"] = "Started",
            ["时长"] = "Duration",
            ["规格型号"] = "Model / spec",
            ["操作员"] = "Operator",
            ["检测日期"] = "Test date",
            ["检测依据"] = "Test standard",
            ["燃油类型"] = "Fuel type",
            ["防火时间"] = "Fire resistance time",
            ["环境温度"] = "Ambient temperature",
            ["环境湿度"] = "Ambient humidity",
            ["设备编号"] = "Device No.",
            ["试验边界条件"] = "Test conditions",
            ["生成时间"] = "Generated",
            ["报告类型"] = "Report type",
            ["操作"] = "Action",
            ["打开"] = "Open",
            ["预览"] = "Preview",
            ["导出"] = "Export",
            ["完成"] = "Completed",
            ["备注"] = "Note",
            ["取消"] = "Cancel",
            // ---- 流程页共用（温校 / 热流 / 样品）----
            ["段内步骤"] = "Stage steps",
            ["实时读数"] = "Live readings",
            ["供气"] = "Air supply",
            ["点火"] = "Ignition",
            ["喷油"] = "Fuel injection",
            ["预燃等待"] = "Pre-burn wait",
            ["校准"] = "Calibration",
            ["⌂ 设备归位"] = "⌂ Home device",
            ["■ 停止"] = "■ Stop",
            ["▶ 开始"] = "▶ Start",
            ["▶ 开始试验"] = "▶ Start test",
            ["↺ 重新开始"] = "↺ Restart",
            ["⎙ 校准报告"] = "⎙ Calibration report",
            ["⎙ 报告"] = "⎙ Report",
            ["⎙ 打开报告目录"] = "⎙ Open report folder",
            ["点一下切换：回读是开就发关，回读是关就发开"] = "Click to toggle: sends off when the read-back is on, and on when it is off",
            ["只终止本页自动流程，不下发任何设备指令（设备停在原地）"] =
                "Stops this page's automatic sequence only; no device command is sent and the equipment stays put",
            ["只终止本页自动流程，不下发任何 PLC 指令（设备停在原地）"] =
                "Stops this page's automatic sequence only; no PLC command is sent and the equipment stays put",
            ["流程在跑先停流程；没跑就发归位动作（安全队列）"] =
                "Stops the running sequence first; if idle, sends the home action (safety queue)",
            ["流程在跑先停流程；没跑就发 STOP_TEST（安全队列）"] =
                "Stops the running sequence first; if idle, sends STOP_TEST (safety queue)",
            ["保存流程时长到本地配置，不下发设备"] = "Saves the step durations to the local config; nothing is sent to the device",
            ["导出是自动的（结束就落盘）：点击打开报告与数据表所在目录。"] =
                "Export is automatic (written on finish): click to open the report and data folder.",
            ["定位面板：温度校准 / 热流校准 / 样品测试位置，与定位页同一份坐标"] =
                "Positioning panel: temperature / heat-flux / sample positions, the same coordinates as the positioning page",
            // ---- 温度校准页 ----
            ["曲线 · 七路热电偶 ℃"] = "Curve · 7 thermocouples ℃",
            ["热电偶燃烧"] = "Thermocouple burn",
            ["热电偶平均值 ℃"] = "Thermocouple average ℃",
            ["1# 热电偶 ℃"] = "Thermocouple 1 ℃",
            ["2# 热电偶 ℃"] = "Thermocouple 2 ℃",
            ["3# 热电偶 ℃"] = "Thermocouple 3 ℃",
            ["4# 热电偶 ℃"] = "Thermocouple 4 ℃",
            ["5# 热电偶 ℃"] = "Thermocouple 5 ℃",
            ["6# 热电偶 ℃"] = "Thermocouple 6 ℃",
            ["7# 热电偶 ℃"] = "Thermocouple 7 ℃",
            ["燃烧满 120 秒才进表格，结束或手停时结算热电偶平均值并出报告。"] =
                "Only rows after 120 s of combustion enter the table; on finish or manual stop the thermocouple averages are settled and a report is produced.",
            // ---- 热流校准页 ----
            ["热通量 kW/m²"] = "Heat flux kW/m²",
            ["热流燃烧"] = "Heat-flux burn",
            ["燃烧满 120 秒才进表格，结束或手停时出热流校准报告（进 / 出口水温 + 热流速率两张图）。"] =
                "Only rows after 120 s of combustion enter the table; on finish or manual stop a heat-flux calibration report is produced (two charts: inlet/outlet water temperature and heat-flux rate).",
            // ---- 定位面板 ----
            ["↑ 下发坐标"] = "↑ Send coordinates",
            ["只读一次当前位置"] = "Read the current position once, read-only",
            ["热流距上限 12000（50 单位 ≈ 1 厘米），超出时按上限下发并回填界面"] =
                "Heat flux is capped at 12000 (50 units ≈ 1 cm); larger values are clamped and written back to the form",
            ["从本地配置文件读回坐标，只填界面，不下发设备"] =
                "Loads coordinates from the local config into the form only; nothing is sent to the device",
            ["保存坐标"] = "Save coordinates",
            ["只把八个坐标下发给设备，本地配置文件不动"] = "Sends the 8 coordinates to the device only; the local config is left alone",
            ["十进制整数，不支持小数和负数；50 单位 ≈ 1 厘米"] = "Decimal integers only, no fractions or negatives; 50 units ≈ 1 cm",
            ["读取坐标"] = "Read coordinates",
            ["目标位置"] = "Target position",
            ["只把坐标存到本地，不下发设备，设备离线也能存"] =
                "Stores coordinates locally only; nothing is sent, works with the device offline",
            ["上电后原点尚未建立时，绝对定位可能不生效：机构只旋转、不前进/不升高。先点「设备归位」再定位。"] =
                "If the origin is not established after power-up, absolute positioning may not take effect: the head only rotates and never advances or rises. Click “Home device” before locating.",
            ["回原点：把当前机构归位（原「原点」按钮）"] = "Back to origin: homes the mechanism (the old “Origin” button)",
            // ---- 外壳（窗口按钮 / 状态字说明）----
            ["最小化"] = "Minimize",
            ["关闭"] = "Close",
            ["后退"] = "Back",
            ["回读状态字（只读）：DM0018 是位置加权字，十位==1 温度到位、百位==1 热流计到位、千位==1 样品到位；DM001A 是输出侧加权字，个位==1 风机（供气）通、十位==1 点火通、百位==1 循环油门（喷油）通，其余数值（含 2）都算断。每秒刷新一次。"] =
                "Read-back status words (read-only): DM0018 is the position weighting word — tens==1 temperature in place, hundreds==1 heat-flux meter in place, thousands==1 sample in place; DM001A is the output weighting word — units==1 blower (air supply) on, tens==1 ignition on, hundreds==1 circulation fuel pump (injection) on; any other value (including 2) counts as off. Refreshed once per second.",
            // ---- 采集参数页 ----
            // ---- 基本信息页 ----
            ["边界条件只写入基本信息与参数文件，不向 PLC 下发。"] =
                "Test conditions go into basic info and the parameter file only; nothing is sent to the PLC.",
            ["存档"] = "Archive",
            ["信息写入报告表头，不向 PLC 下发"] = "Written to the report header only; nothing is sent to the PLC",
            ["只进试验列表与试验记录（SCANSHUC41），不进报告模板"] =
                "Goes into the test list and test record (SCANSHUC41), not into the report template",
            ["热流速率与热通量都用这一项；填 0 时该行按假值处理，接口表格留空。"] =
                "Used for both heat-flux rate and heat flux; 0 marks that row as dummy data and leaves the report table empty.",
            ["下一步 → 定位"] = "Next → Positioning",
            ["一次写回：基本信息 + 九项边界条件到 IniSetting.ini"] =
                "Written back in one go: basic info + nine test conditions into IniSetting.ini",
            ["样品测试页的样品段时长，与 SCANSHUC40 同一个值（按秒）"] =
                "Same value as the sample stage duration on the sample test page (SCANSHUC40, in seconds)",
            ["试验基本信息"] = "Basic test info",
            ["下一步：进本试验的定位页（位置定位）"] = "Next: opens this run's positioning page",
            ["到位判定：到位标志变 1 后先等 6 秒，位置连续 3 秒不变即停读（最长 180 秒）。"] =
                "Arrival check: after the arrival flag turns 1, wait 6 s; stop reading once the position has been unchanged for 3 s (180 s maximum).",
            ["把这一版表单值（基本信息 + 边界条件）写进这条未开始的试验，并落掉草稿标记；改完可以再点一次刷新"] =
                "Writes this form (basic info + test conditions) into this not-yet-started run and clears the draft flag; refresh again after editing",
            // ---- 工作台 ----
            ["还没有生成过报告。"] = "No report has been generated yet.",
            ["当前没有进行中的试验，也没有未开始的新试验。点下方「＋ 新建试验」开始一条。"] =
                "No test is running and no new test is waiting. Click “+ New Test” below to start one.",
            ["错误"] = "Error",
            ["当前试验"] = "Current test",
            ["已用"] = "Used",
            ["工作台"] = "Dashboard",
            ["通讯方式"] = "Link",
            ["＋ 新建试验"] = "+ New Test",
            ["油站压力"] = "Oil station pressure",
            ["查看"] = "View",
            ["最近报告"] = "Latest report",
            ["通讯状态"] = "Link status",
            ["最后一帧"] = "Last frame",
            ["打开执行页"] = "Open run page",
            ["全部 →"] = "All →",
            ["试验进度"] = "Test progress",
            ["设备健康"] = "Device health",
            ["成功"] = "Success",
            // ---- 定位页 / 新建试验页 ----
            ["下一步：进本试验的执行页（样品测试运行）"] = "Next: opens this run's execution page (sample test)",
            ["下一步 → 执行"] = "Next → Run",
            ["单选"] = "Single choice",
            ["试验样品"] = "Test sample",
            ["新建试验"] = "New test",
            ["下一步 → 基本信息"] = "Next → Basic info",
            // ---- 报告列表 ----
            ["格式"] = "Format",
            ["没有匹配的报告文件。"] = "No matching report files.",
            ["报告列表"] = "Report list",
            ["按样品名称、报告类型、报告编号搜索"] = "Search by sample name, report type or report number",
            // ---- 结果页 ----
            ["试验曲线"] = "Test curves",
            ["热电偶平均"] = "Thermocouple average",
            ["报告口径"] = "Report scope",
            ["报告与数据表都由程序自动生成，这里只打开所在目录"] =
                "Reports and data sheets are generated automatically; this button only opens the folder",
            ["报告只取样品段计算段：到燃烧满设定秒数起 1 秒一条；热通量与热流速率用真实实时值，任一为 0 的行按假值不参与计算。"] =
                "The report takes only the calculation section of the sample stage: one row per second from the moment combustion reaches the set duration; heat flux and heat-flux rate use the real live values, and rows where either is 0 are treated as dummy and excluded.",
            ["加载更多"] = "Load more",
            ["报告与数据文件"] = "Report and data files",
            ["预热 / 温度段"] = "Preheat / temperature stage",
            ["报告口径 · 全量过程数据"] = "Report scope · full process data",
            ["导出原始数据"] = "Export raw data",
            ["试验信息"] = "Test info",
            ["峰值温度"] = "Peak temperature",
            ["只读，改值请回基本信息页"] = "Read-only; change values on the basic info page",
            ["RY data：每秒一行原始数据，报告只用其中的计算段"] =
                "RY data: one raw row per second; the report uses only the calculation section",
            ["原始数据"] = "Raw data",
            ["数据行数"] = "Rows",
            ["试验结果"] = "Test results",
            ["实例目录"] = "Run folder",
            ["T1–T7 七路平均"] = "T1–T7 average (7 channels)",
            ["重新扫一遍报告/数据目录与本页数值"] = "Rescans the report/data folders and this page's values",
            ["平均热流速率"] = "Mean heat-flux rate",
            ["1 行 / 秒"] = "1 row / s",
            ["IniSetting.ini · 只读"] = "IniSetting.ini · read-only",
            ["重新读取"] = "Reload",
            ["把这条实例的 raw.json 导出一份 xlsx 数据表"] = "Exports this run's raw.json as an xlsx data sheet",
            ["还没有这个样品的报告或数据文件。"] = "No report or data file for this sample yet.",
            ["打开数据表目录"] = "Open data folder",
            // ---- 试验列表 ----
            ["试验列表"] = "Test runs",
            ["还没有试验记录。"] = "No test records yet.",
            // ---- 样品测试页 ----
            ["· 报警：正常"] = "· Alarm: normal",
            ["流程自动推进：段结束自动出报告，无需手动完成本段。"] =
                "The sequence advances automatically: a report is produced when a stage ends, no manual completion needed.",
            ["流程停止或结束后才可点：只把阶段与步骤归位，不清试验数据、不发 PLC"] =
                "Enabled only after the sequence stops or finishes: resets the stage and step only, keeps the data and sends nothing to the PLC",
            ["热流速率  W"] = "Heat-flux rate  W",
            ["输出控制"] = "Output control",
            ["进行中"] = "Running",
            ["待开始"] = "Not started",
            ["流量（油管）  L/min"] = "Flow (fuel line)  L/min",
            ["温度（进口 / 出口）  ℃"] = "Temperature (in / out)  ℃",
            ["压力（进口 / 出口）  bar"] = "Pressure (in / out)  bar",
            ["已完成"] = "Finished",
            ["已中止"] = "Aborted",
            ["已中断"] = "Interrupted",
            ["异常"] = "Abnormal",
            // ---- 设置页 ----
            ["本期不做语言切换，后续单独迭代"] = "Language switching is not part of this release; it will be a separate iteration",
            ["航空器材料燃烧测试方法 2.0"] = "Aircraft Materials Fire Test 2.0",
            ["主题切换立即生效，整机（含顶栏、日志、曲线）一起换色；两套令牌与 WPF 主题库一致。语言切换本期不做。"] =
                "Theme switching applies immediately to the whole app (top bar, log, curves); both token sets match the WPF theme library. Language switching is not part of this release.",
            ["运行日志"] = "Run log",
            ["试验数据"] = "Test data",
            ["主题"] = "Theme",
            ["深蓝"] = "Dark blue",
            ["路径"] = "Path",
            ["参数文件"] = "Parameter file",
            ["应用"] = "Apply",
            ["设置"] = "Settings",
            ["日志按天一份，达到 10M 换新；清理脚本手动执行，只清 5 天前的日志，绝不动试验数据。"] =
                "One log file per day, a new one every time it reaches 10 MB; the cleanup script is run manually and only removes logs older than 5 days, never test data.",
            ["语言"] = "Language",
            ["中文"] = "Chinese",
            ["版本"] = "Version",
            ["浅色"] = "Light",
            ["本界面按已定型原型逐页对齐，尺寸随窗口压缩自适应；底层取数、判定、报告口径与旧工程一致，改版只动呈现层。"] =
                "This UI follows the finalized prototype page by page and reflows as the window narrows; data access, decisions and report scope match the legacy project, only the presentation layer changed.",
            ["采集配置"] = "Acquisition config",
            ["关于"] = "About",
            ["界面"] = "Interface",
            // ---- 状态监视 / 通讯诊断 ----
            ["级别"] = "Level",
            ["批量"] = "Batch",
            ["预留"] = "Reserved",
            ["起始"] = "Start",
            ["还没有日志行。"] = "No log lines yet.",
            ["来源"] = "Source",
            ["解析区间"] = "Parse range",
            ["型号"] = "Model",
            ["正式引擎不读 COM1，只在命令行探针里用；压力 / 流量走 Modbus TCP。"] =
                "The production engine does not read COM1 (command-line probe only); pressure and flow come over Modbus TCP.",
            ["寄存器值"] = "Register value",
            ["结束码"] = "End code",
            ["RS485 仪表总线"] = "RS485 instrument bus",
            ["可编程主控（PLC）"] = "Programmable controller (PLC)",
            ["内容"] = "Content",
            ["FINS/TCP · 50 words 轮询"] = "FINS/TCP · 50-word poll",
            ["PLC 配置"] = "PLC config",
            ["通讯诊断"] = "Link diagnostics",
            ["三态：启动中 → 在线 → 无应答。启动中只是等上电就绪，不弹故障、不记通信中断。"] =
                "Three states: starting → online → no reply. Starting only means waiting for power-up readiness; no fault is raised and no link loss is logged.",
            ["油站采集（网口模块）"] = "Oil station acquisition (Ethernet module)",
            ["当前应答帧"] = "Current reply frame",
            // ---- 曲线页 ----
            ["出口流量"] = "Outlet flow",
            ["进口流量"] = "Inlet flow",
            ["出口压力"] = "Outlet pressure",
            ["进口压力"] = "Inlet pressure",
            // 2026-12-28 收尾两条：与 XAML 原文空格数必须一致
            ["设备归位"] = "Home device",
            ["热通量  kW/m²"] = "Heat flux  kW/m²",
            // ---- 2026-12-30 补齐：四个页面底部的灰色说明行与带路径的按钮（原来英文界面残留中文）----
            ["数据源自动切换：127.0.0.1:502 从站 APP 汇总口优先，读不到自动落到 192.168.1.11/.12 主站模块，不需要手动开关。本页直接改引擎的 config\\modbus.json（唯一采集配置），地址与标定改完重启程序生效。"] =
                "Automatic source switch: the slave APP summary port 127.0.0.1:502 is preferred; if it does not answer the main-station modules 192.168.1.11/.12 take over, with no manual switch. This page edits the engine's config\\modbus.json (the only acquisition config); address and calibration changes take effect after restarting the program.",
            ["保存（写 config\\modbus.json）"] = "Save (writes config\\modbus.json)",
            ["最近报告来自 Ui\\data\\RYREPT2，一个报告一个文件。最后一帧与通讯计数由主站进程统计，界面本期留空。"] =
                "Recent reports come from Ui\\data\\RYREPT2, one file per report. The last-frame and communication counters are tracked by the main-station process and are left blank in this UI version.",
            ["报告来自 Ui\\data\\RYREPT2，一个文件一行；文件名格式「报告类型_样品名称_日期_时间」，旧文件没有样品名称时该列显示占位横杠。"] =
                "Reports come from Ui\\data\\RYREPT2, one file per row; file names follow \"report type_sample name_date_time\", and older files without a sample name show a dash in that column.",
            ["打开 runs<试验编号> 目录（run.json + raw.json）"] =
                "Open the runs<test id> directory (run.json + raw.json)",
            ["一条试验一行（Ui\\data\\runs 下每个实例一份 run.json）；校准不是试验，不进本表。"] =
                "One test per row (each instance under Ui\\data\\runs has its own run.json); calibrations are not tests and are not listed here.",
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

        static Lang()
        {
            // DataTemplate / 代码现生成的行、按钮在“切语言那一刻”还不存在，Lang.Set 的整树扫描够不到它们，
            // 于是加载进树时按当前语言套一次（只处理元素自身，不递归，开销很小）。
            EventManager.RegisterClassHandler(typeof(FrameworkElement), FrameworkElement.LoadedEvent,
                new RoutedEventHandler((sender, _) =>
                {
                    if (IsEnglish) ApplySelf(sender as DependencyObject);
                }));
        }

        public static void Apply(DependencyObject? root)
        {
            if (root == null) return;
            ApplySelf(root);

            foreach (var child in LogicalTreeHelper.GetChildren(root))
            {
                if (child is DependencyObject d) Apply(d);
            }
        }

        /// <summary>只处理这一个元素自身的文案，不向下递归。</summary>
        private static void ApplySelf(DependencyObject? root)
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
