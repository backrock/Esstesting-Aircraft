// =============================================================================
// NavRoutes：导航树与面包屑的唯一数据源
//
// 之前这两份东西分散在 Nav.Tree()（写死的节点构造）和 Nav.Crumb()（一个 12 分支
// 的 switch）里，加一个页面要改两处、还容易漏。现在收成一张表：
//   - 每行一个 NavSpec，只存 Lang 键、路由名、query、面包屑键链；
//   - 表与语言无关，切语言时由 Render() 现场取 Lang.Key(...) 生成 NavNode；
//   - 面包屑里写 "@item" 的位置就是当前试验类型（hose2 / insulation …），
//     由 query 的 item 参数决定，和旧实现输出逐字一致。
//
// 维护约定：
//   1) 新增页面时在 Build() 里加一行，同时在 Nav.Create() 里加一个 case，
//      不一致时页面打不开（Nav 只会在状态栏报一句，不会崩）；
//   2) 面包屑要改文案只改 CrumbKeys，不要回到 switch 写法；
//   3) --smoke 会逐页走一遍并比对面包屑，改动后跑一次即可验证。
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
        public bool Enabled = true;
        public string[] CrumbKeys = Array.Empty<string>();
        public List<NavSpec> Children = new();
    }

    public static class NavRoutes
    {
        /// <summary>面包屑里代表"当前试验类型"的占位符。</summary>
        public const string ItemPlaceholder = "@item";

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

        /// <summary>按当前语言渲染整棵树（切语言时重建，节点都是新对象）。</summary>
        public static List<NavNode> Render()
        {
            var list = new List<NavNode>(Specs.Count);
            foreach (var spec in Specs) list.Add(RenderNode(spec));
            return list;
        }

        private static NavNode RenderNode(NavSpec spec)
        {
            var node = new NavNode(
                string.IsNullOrEmpty(spec.LabelKey) ? "" : Lang.Key(spec.LabelKey),
                spec.View,
                spec.Query)
            {
                Enabled = spec.Enabled
            };
            foreach (var child in spec.Children) node.Children.Add(RenderNode(child));
            return node;
        }

        /// <summary>当前页面的面包屑文本；未知页面退回"主菜单"。</summary>
        public static string Crumb(string view, string item)
        {
            var spec = Find(view);
            var keys = spec?.CrumbKeys ?? new[] { "nav.root" };

            var parts = new List<string>(keys.Length);
            foreach (var key in keys)
            {
                parts.Add(key == ItemPlaceholder ? ItemLabel(item) : Lang.Key(key));
            }
            return string.Join("  ›  ", parts);
        }

        public static NavSpec? Find(string view)
            => !string.IsNullOrEmpty(view) && ByView.TryGetValue(view, out var spec) ? spec : null;

        // ---------------- 表内容 ----------------
        private static List<NavSpec> Build()
        {
            // ① 试验业务：旧工程原样，命名与旧窗体一致。
            //    报告查询已改成"直接打开检测报告文件夹"，不再需要旧 Form8 宿主页。
            var hose2 = Page("nav.hose2", "PageForm1A", "item=hose2", "nav.root", "nav.flame", ItemPlaceholder);
            hose2.Children.Add(Page("nav.basic", "PageBasicInfo", "item=hose2", "nav.root", "nav.flame", ItemPlaceholder, "nav.basic"));
            hose2.Children.Add(Page("nav.position", "PageLocation", "item=hose2", "nav.root", "nav.flame", ItemPlaceholder, "nav.position"));
            hose2.Children.Add(Page("nav.sample", "PageSampleRun", "item=hose2", "nav.root", "nav.flame", ItemPlaceholder, "nav.sample"));
            hose2.Children.Add(Page("nav.thermoCal", "PageTempCal", "item=hose2", "nav.root", "nav.flame", ItemPlaceholder, "nav.thermoCal"));
            hose2.Children.Add(Page("nav.heatCal", "PageHeatCal", "item=hose2", "nav.root", "nav.flame", ItemPlaceholder, "nav.heatCal"));

            // 旧工程 Form6 只有"动力软管组件 2"一个真实入口；其余 5 个试验类型
            // 在旧工程里没有任何 Show 调用，永远点不到，不再保留入口。
            var flame = Page("nav.flame", "PageForm6", "", "nav.root", "nav.flame");
            flame.Children.Add(hose2);

            var testGroup = Page("nav.grpTest", "", "");
            testGroup.Children.Add(flame);
            // 旧 form2/Form3（气体分析）只能从 Form1 进入，而 Form1 无任何入口，
            // 属永久不可达页面，已随页面一起删除。
            testGroup.Children.Add(Page("nav.status", "PageStatus", "", "nav.status"));

            // ② 曲线与采集：曲线是观测窗口，采集参数决定它画什么/怎么换算，两者必须挨着。
            var curveGroup = Page("nav.grpCurve", "", "");
            curveGroup.Children.Add(Page("nav.trend", "PageTrend", "", "nav.root", "nav.grpCurve", "nav.trend"));
            curveGroup.Children.Add(Page("nav.acqParams", "PageAcqParams", "", "nav.root", "nav.grpCurve", "nav.acqParams"));

            // ④ 临时测试：探针台（CLI --probe* 的按钮版，行为完全一致）。
            var labGroup = Page("nav.grpLab", "", "");
            labGroup.Children.Add(Page("nav.probe", "PageProbeConsole", "", "nav.grpLab", "nav.probe"));

            // 总览放在最上面，作为根页；原来 PageAForm4 就是根节点页。
            return new List<NavSpec>
            {
                Page("nav.overview", "PageAForm4", "", "nav.root"),
                testGroup,
                curveGroup,
                labGroup
            };
        }

        /// <summary>建一行：labelKey + view + query + 面包屑键链（子节点后加）。</summary>
        private static NavSpec Page(string labelKey, string view, string query, params string[] crumbKeys)
        {
            return new NavSpec
            {
                LabelKey = labelKey,
                View = view,
                Query = query,
                CrumbKeys = crumbKeys.Length == 0 ? Array.Empty<string>() : crumbKeys
            };
        }

        private static Dictionary<string, NavSpec> Index(List<NavSpec> specs)
        {
            var map = new Dictionary<string, NavSpec>(StringComparer.Ordinal);
            void Walk(NavSpec spec)
            {
                if (!string.IsNullOrEmpty(spec.View)) map[spec.View] = spec;
                foreach (var child in spec.Children) Walk(child);
            }
            foreach (var spec in specs) Walk(spec);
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
