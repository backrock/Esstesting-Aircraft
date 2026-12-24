// =============================================================================
// NavRoutes：左侧菜单与面包屑的唯一数据源
//
// 2026-12-24：左菜单按定型原型（productdesign\prototype\index.html 的 NAV 表）
// 改成扁平结构：工作台（无分组标题）+ 试验 / 校准 / 数据 / 设备四个分组，
// 每项带一个单字符图标，试验列表带右侧数字角标。层级、展开三角、"① 试验业务"
// 这类序号全部去掉。
//
// 表里仍保留三类"不进菜单"的行（InNav=false），只用于路由与面包屑：
//   PageBasicInfo / PageLocation / PageSampleRun —— 试验流程三页，
//   入口改由「试验列表」+ 试验页头卡的四个页签提供。
//
// 维护约定：
//   1) 新增菜单项在 Build() 里加一行（给 label 键、view、query、图标、分组键、面包屑键链）；
//   2) 新增页面同时在 Nav.Create() 里加 case，不一致时页面打不开（只报一句，不崩）；
//   3) 面包屑里写 "@item" 的位置就是当前试验类型（hose2 …），由 query 的 item 参数决定；
//   4) --smoke 会逐页走一遍并把面包屑写进报告，改动后跑一次即可验证。
// =============================================================================
using System;
using System.Collections.Generic;
using WpfAppUI.Localization;

namespace WpfAppUI.Navigation
{
    /// <summary>导航表的一行（语言无关的规格，不是可显示的视图节点）。</summary>
    public sealed class NavSpec
    {
        public string LabelKey = "";
        public string View = "";
        public string Query = "";
        /// <summary>菜单图标（原型每个条目前面的单字符图标，如 ▦ ＋ ≡ ⎙ ◇ ◆ ∿ ⌗ ◎ ⚙）。</summary>
        public string Icon = "";
        /// <summary>分组小标题键；空串表示这一项上方不显示标题（工作台）。</summary>
        public string GrpKey = "";
        /// <summary>右侧数字角标：试验列表显示已落盘的试验数据文件数。</summary>
        public bool BadgeCount = false;
        /// <summary>点这一项不是切页面，而是做一件事：openReports = 打开检测报告目录。</summary>
        public string Action = "";
        /// <summary>false = 只留在路由/面包屑表里，不进左菜单（试验流程的信息 / 定位 / 运行三页）。</summary>
        public bool InNav = true;
        public bool Enabled = true;
        public string[] CrumbKeys = Array.Empty<string>();
    }

    /// <summary>左菜单的一项（已按当前语言渲染，可显示）。</summary>
    public sealed class NavMenuItem
    {
        public string Label = "";
        public string View = "";
        public string Query = "";
        public string Icon = "";
        public bool BadgeCount = false;
        public string Action = "";
        public bool Enabled = true;
    }

    public static class NavRoutes
    {
        /// <summary>面包屑里代表"当前试验类型"的占位符。</summary>
        public const string ItemPlaceholder = "@item";

        /// <summary>面包屑分段分隔符：与原型 .crumb 的 "/" 一致。</summary>
        public const string CrumbSeparator = " / ";

        private static readonly List<NavSpec> Specs = Build();
        private static readonly Dictionary<string, NavSpec> ByView = Index(Specs);

        /// <summary>全部路由名（按表中出现顺序），给自检与一致性检查用。</summary>
        public static IEnumerable<string> Views
        {
            get
            {
                foreach (var s in ByView.Keys) yield return s;
            }
        }

        /// <summary>
        /// 左菜单：按表中顺序返回"分组标题键 + 条目"的平铺序列。
        /// 控制器按 GrpKey 变化处插一条小标题，GrpKey 为空串的条目（工作台）上方无标题。
        /// </summary>
        public static List<(string GrpKey, NavMenuItem Item)> Menu()
        {
            var list = new List<(string, NavMenuItem)>();
            foreach (var spec in Specs)
            {
                if (!spec.InNav) continue;
                list.Add((spec.GrpKey, new NavMenuItem
                {
                    Label = Lang.Key(spec.LabelKey),
                    View = spec.View,
                    Query = spec.Query,
                    Icon = spec.Icon,
                    BadgeCount = spec.BadgeCount,
                    Action = spec.Action,
                    Enabled = spec.Enabled
                }));
            }
            return list;
        }

        /// <summary>当前页面的面包屑文本；未知页面退回"工作台"。</summary>
        public static string Crumb(string view, string item)
        {
            var spec = Find(view);
            var keys = spec?.CrumbKeys ?? new[] { "nav.dashboard" };

            var parts = new List<string>(keys.Length);
            foreach (var key in keys)
            {
                // 占位符显示"试验类型"（样品测试），不再显示旧工程的 item 分组名（hose2 → 动力软管组件 2）。
                parts.Add(key == ItemPlaceholder ? Lang.Key("nav.sampleType") : Lang.Key(key));
            }
            return string.Join(CrumbSeparator, parts);
        }

        public static NavSpec? Find(string view)
            => !string.IsNullOrEmpty(view) && ByView.TryGetValue(view, out var spec) ? spec : null;

        // ---------------- 表内容 ----------------
        private static List<NavSpec> Build()
        {
            return new List<NavSpec>
            {
                // 原型第一项：工作台，没有分组小标题
                Item("nav.dashboard", "PageDashboard", "", "▦", "", crumb: new[] { "nav.dashboard" }),

                // 分组：试验
                Item("nav.newtest", "PageNewTest", "", "＋", "nav.grp.work", crumb: new[] { "nav.newtest" }),
                Item("nav.tests", "PageRunList", "item=hose2", "≡", "nav.grp.work", badge: true, crumb: new[] { "nav.tests" }),
                Item("nav.reports", "PageReportList", "", "⎙", "nav.grp.work", crumb: new[] { "nav.reports" }),

                // 分组：校准（两页仍走 item=hose2，页面内容不变）
                Item("nav.thermoCal", "PageTempCal", "item=hose2", "◇", "nav.grp.cal", crumb: new[] { "nav.thermoCal" }),
                Item("nav.heatCal", "PageHeatCal", "item=hose2", "◆", "nav.grp.cal", crumb: new[] { "nav.heatCal" }),

                // 分组：数据
                Item("nav.trend", "PageTrend", "", "∿", "nav.grp.data", crumb: new[] { "nav.trend" }),
                Item("nav.acq", "PageAcqParams", "", "⌗", "nav.grp.data", crumb: new[] { "nav.acq" }),

                // 分组：设备
                Item("nav.diag", "PageStatus", "", "◎", "nav.grp.dev", crumb: new[] { "nav.diag" }),
                Item("nav.settings", "PageSettings", "", "⚙", "nav.grp.dev", crumb: new[] { "nav.settings" }),

                // 不进菜单，只留路由与面包屑（从「试验列表」+ 页头卡页签进入）
                Hidden("nav.basic", "PageBasicInfo", "item=hose2", "nav.tests", ItemPlaceholder, "nav.basic"),
                Hidden("nav.position", "PageLocation", "item=hose2", "nav.tests", ItemPlaceholder, "nav.position"),
                Hidden("nav.sample", "PageSampleRun", "item=hose2", "nav.tests", ItemPlaceholder, "nav.sample"),
                Hidden("nav.result", "PageResult", "item=hose2", "nav.tests", ItemPlaceholder, "nav.result")
            };
        }

        /// <summary>建一条菜单行。</summary>
        private static NavSpec Item(string labelKey, string view, string query, string icon, string grpKey,
                                    bool badge = false, string action = "", string[]? crumb = null)
        {
            return new NavSpec
            {
                LabelKey = labelKey,
                View = view,
                Query = query,
                Icon = icon,
                GrpKey = grpKey,
                BadgeCount = badge,
                Action = action,
                CrumbKeys = crumb ?? Array.Empty<string>()
            };
        }

        /// <summary>建一条"不进菜单"的路由行（只给面包屑用）。</summary>
        private static NavSpec Hidden(string labelKey, string view, string query, params string[] crumbKeys)
        {
            return new NavSpec
            {
                LabelKey = labelKey,
                View = view,
                Query = query,
                InNav = false,
                CrumbKeys = crumbKeys
            };
        }

        private static Dictionary<string, NavSpec> Index(List<NavSpec> specs)
        {
            var map = new Dictionary<string, NavSpec>(StringComparer.Ordinal);
            foreach (var spec in specs)
                if (!string.IsNullOrEmpty(spec.View)) map[spec.View] = spec;
            return map;
        }

        /// <summary>试验类型（query 的 item 值）对应的显示名（试验页头卡也用它）。</summary>
        public static string ItemLabel(string item) => item switch
        {
            "hose2" => Lang.Key("nav.hose2"),
            "penetration" => Lang.Key("nav.penetration"),
            "seat" => Lang.Key("nav.seat"),
            "mgSeat" => Lang.Key("nav.mgSeat"),
            "cargo" => Lang.Key("nav.cargo"),
            "insulation" => Lang.Key("nav.insulation"),
            "hose" => Lang.Key("nav.hose"),
            _ => Lang.Key("nav.hose")
        };
    }
}
