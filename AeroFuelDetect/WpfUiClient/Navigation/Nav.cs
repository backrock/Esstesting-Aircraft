using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Navigation;
using WpfAppUI.Localization;
using WpfAppUI.ViewModels;
using WpfAppUI.Views;

namespace WpfAppUI.Navigation
{
    /// <summary>
    /// One entry of the left navigation tree.
    /// </summary>
    public sealed class NavNode
    {
        public string Label = "";
        public string View = "";
        public string Query = "";
        // 旧工程里点进去是空页的入口：菜单保留但置灰，点不动。
        public bool Enabled = true;
        public List<NavNode> Children = new();

        public NavNode(string label, string view = "", string query = "")
        {
            Label = label;
            View = view;
            Query = query;
        }
    }

    /// <summary>
    /// Single navigation entry point. Pages are created directly (never through a
    /// relative resource URI, which used to throw "resource not found"), so a broken
    /// or missing page can only produce a status-bar message - it can never close
    /// the application.
    /// </summary>
    public static class Nav
    {
        public static MainWindow? Host;
        public static string CurrentView = "";
        public static string CurrentQuery = "";
        // 开发/测试版：四个分组全部常驻可见。分组只是为了让入口好找，
        // 不做任何启动参数屏蔽；动作测试页能写 PLC，靠页面内的二次确认护栏。
        // 曲线图 / 实时状态放在①试验业务里，试验时就有观测窗口。

        public static void Attach(MainWindow host) => Host = host;

        public static string Get(string key)
        {
            if (string.IsNullOrEmpty(CurrentQuery)) return "";
            foreach (var part in CurrentQuery.TrimStart('?').Split('&'))
            {
                var kv = part.Split('=');
                if (kv.Length == 2 && string.Equals(kv[0], key, StringComparison.OrdinalIgnoreCase))
                    return Uri.UnescapeDataString(kv[1]);
            }
            return "";
        }

        public static void Go(Page? source, string view, string query = "")
        {
            Frame? frame = FindFrame(source) ?? Host?.ContentFrame;
            if (frame == null)
            {
                Toast(Lang.Key("app.noFrame"));
                return;
            }

            Page? page;
            try
            {
                page = Create(view);
            }
            catch (Exception ex)
            {
                Toast(Lang.Key("app.pageError", view, ex.Message));
                return;
            }

            if (page == null)
            {
                Toast(Lang.Key("app.notImpl", view));
                return;
            }

            page.Loaded += (_, _) => Lang.Apply(page);

            // Pages are created in code and hosted by a Frame, which does not hand
            // them the window's view model. Bind it explicitly so every page reads
            // the same live snapshot instead of a null DataContext.
            if (page.DataContext is null && Host?.DataContext is MainViewModel windowVm)
                page.DataContext = windowVm;

            CurrentView = view;
            CurrentQuery = query ?? "";
            Host?.ReflectNavigation();
            try
            {
                frame.Navigate(page);
            }
            catch (Exception ex)
            {
                Toast(Lang.Key("app.pageError", view, ex.Message));
            }
        }

        public static Page? Create(string view) => view switch
        {
            "PageAForm4" => new PageAForm4(),
            "PageForm6" => new PageForm6(),
            "PageForm1A" => new PageForm1A(),
            "PageForm1B" => new PageForm1B(),
            "PageForm1D" => new PageForm1D(),
            "PageLocation" => new PageLocation(),
            "PageAcqParams" => new PageAcqParams(),
            "PageForm8" => new PageForm8(),
            "PageGasAnalysis" => new PageGasAnalysis(),
            "PagePlaceholder" => new PagePlaceholder(),
            "PageStatus" => new PageStatus(),
            "PageTrend" => new PageTrend(),
            "PageTrendZoom" => new PageTrendZoom(),
            "PageAutoTest" => new PageAutoTest(),
            "PageAutoConfig" => new PageAutoConfig(),
            "PageOperation" => new PageOperation(),
            "PageProbeConsole" => new PageProbeConsole(),
            _ => null
        };

        /// <summary>Walk up from the page to the Frame that hosts it.</summary>
        private static Frame? FindFrame(DependencyObject? node)
        {
            while (node != null)
            {
                if (node is Frame frame) return frame;
                var visual = VisualTreeHelper.GetParent(node);
                if (visual != null)
                {
                    node = visual;
                    continue;
                }
                node = LogicalTreeHelper.GetParent(node);
            }
            return null;
        }

        public static void Toast(string message) => Host?.ShowMessage(message);

        /// <summary>Breadcrumb for the current view, e.g. 主菜单 › 燃油火焰冲击 › 动力软管组件 › 样品测试.</summary>
        public static string Crumb()
        {
            var parts = new List<string>();
            var item = Get("item");
            string ItemKey() => item switch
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

            switch (CurrentView)
            {
                case "PageStatus": parts.Add(Lang.Key("nav.status")); break;
                case "PageTrend":
                case "PageTrendZoom":
                    parts.Add(Lang.Key("nav.root"));
                    parts.Add(Lang.Key("nav.grpCurve"));
                    parts.Add(Lang.Key(CurrentView == "PageTrendZoom" ? "nav.trendZoom" : "nav.trend"));
                    break;
                case "PageAutoTest":
                    parts.Add(Lang.Key("nav.root"));
                    parts.Add("自动化流程");
                    parts.Add("流程运行");
                    break;
                case "PageAutoConfig":
                    parts.Add(Lang.Key("nav.root"));
                    parts.Add("自动化流程");
                    parts.Add("流程配置");
                    break;
                case "PageOperation": parts.Add(Lang.Key("nav.operation")); break;
                case "PageProbeConsole": parts.Add(Lang.Key("nav.grpLab")); parts.Add("探针台"); break;
                case "PageAForm4": parts.Add(Lang.Key("nav.root")); break;
                case "PageForm6":
                    parts.Add(Lang.Key("nav.root"));
                    parts.Add(Lang.Key("nav.flame"));
                    break;
                case "PageForm1A":
                    parts.Add(Lang.Key("nav.root"));
                    parts.Add(Lang.Key("nav.flame"));
                    parts.Add(ItemKey());
                    break;
                case "PageForm1B":
                    parts.Add(Lang.Key("nav.root"));
                    parts.Add(Lang.Key("nav.flame"));
                    parts.Add(ItemKey());
                    parts.Add(Lang.Key("nav.basic"));
                    break;
                case "PageLocation":
                    parts.Add(Lang.Key("nav.root"));
                    parts.Add(Lang.Key("nav.flame"));
                    parts.Add(ItemKey());
                    parts.Add(Lang.Key("nav.position"));
                    break;
                case "PageForm1D":
                    parts.Add(Lang.Key("nav.root"));
                    parts.Add(Lang.Key("nav.flame"));
                    parts.Add(ItemKey());
                    parts.Add(Lang.Key("nav.sample"));
                    break;
                case "PageForm8":
                    parts.Add(Lang.Key("nav.root"));
                    parts.Add(TabLabel(Get("tab")));
                    break;
                case "PageAcqParams":
                    parts.Add(Lang.Key("nav.root"));
                    parts.Add(Lang.Key("nav.grpCurve"));
                    parts.Add(Lang.Key("nav.acqParams"));
                    break;
                case "PageGasAnalysis":
                    parts.Add(Lang.Key("nav.root"));
                    parts.Add(Get("mode") == "3" ? Lang.Key("nav.gasBurn") : Lang.Key("nav.gas"));
                    break;
                case "PagePlaceholder":
                    parts.Add(Lang.Key("nav.root"));
                    parts.Add(PlaceholderLabel());
                    break;
                default:
                    parts.Add(Lang.Key("nav.root"));
                    break;
            }

            return string.Join("  ›  ", parts);
        }

        private static string TabLabel(string tab) => tab switch
        {
            "0" => Lang.Key("nav.param"),
            "1" => Lang.Key("nav.tempCal"),
            "2" => Lang.Key("nav.heatCal"),
            "3" => Lang.Key("nav.energyCal"),
            "4" => Lang.Key("nav.sample"),
            "5" => Lang.Key("nav.report"),
            _ => Lang.Key("nav.param")
        };

        private static string PlaceholderLabel()
        {
            var key = Get("slot");
            var map = new Dictionary<string, string>
            {
                ["material"] = Lang.Key("nav.material"),
                ["erp"] = Lang.Key("nav.erp"),
                ["form5"] = "Form5",
                ["form1"] = "Form1",
                ["form10"] = "Form10",
                ["form7"] = "Form7"
            };
            return map.TryGetValue(key, out var v) ? v : key;
        }

        /// <summary>The full left hand menu, rebuilt whenever the language changes.</summary>
        public static List<NavNode> Tree()
        {
            // ① 试验业务：旧工程原样，命名与旧窗体一致。报告查询只保留这一份，
            // hose2 下原来那份 tab=5 是重复入口，已删。
            var hose2 = new NavNode(Lang.Key("nav.hose2"), "PageForm1A", "item=hose2");
            hose2.Children.Add(new NavNode(Lang.Key("nav.basic"), "PageForm1B", "item=hose2"));
            hose2.Children.Add(new NavNode(Lang.Key("nav.position"), "PageLocation", "item=hose2"));
            hose2.Children.Add(new NavNode(Lang.Key("nav.sample"), "PageForm1D", "item=hose2"));

            var flame = new NavNode(Lang.Key("nav.flame"), "PageForm6");
            flame.Children.Add(hose2);
            // 旧工程里只有"动力软管组件 2"有实际内容，其余入口点进去都是空的，
            // 菜单保留原位但置灰（不做假页面）。
            flame.Children.Add(new NavNode(Lang.Key("nav.penetration"), "PageForm1A", "item=penetration") { Enabled = false });
            flame.Children.Add(new NavNode(Lang.Key("nav.seat"), "PageForm1A", "item=seat") { Enabled = false });
            flame.Children.Add(new NavNode(Lang.Key("nav.mgSeat"), "PageForm1A", "item=mgSeat") { Enabled = false });
            flame.Children.Add(new NavNode(Lang.Key("nav.cargo"), "PageForm1A", "item=cargo") { Enabled = false });
            flame.Children.Add(new NavNode(Lang.Key("nav.insulation"), "PageForm1A", "item=insulation") { Enabled = false });
            flame.Children.Add(new NavNode(Lang.Key("nav.hose"), "PageForm1A", "item=hose") { Enabled = false });

            var testGroup = new NavNode(Lang.Key("nav.grpTest"));
            testGroup.Children.Add(flame);
            // 气体分析/燃气燃烧共用同一页（同一组 O2/CO 读数），菜单只留一个入口。
            testGroup.Children.Add(new NavNode(Lang.Key("nav.gas"), "PageGasAnalysis", "mode=2"));
            testGroup.Children.Add(new NavNode(Lang.Key("nav.status"), "PageStatus"));
            // 报告查询不再单独占一条菜单：PageForm8 的 8F 页签就是它，
            // 单独入口会和"参数与标定"里的 8A~8E 重复一整套页签。

            // 参数与标定：原来 5 个页签各占一条菜单，现在收成一条入口，进去自己切页签。
            var paramGroup = new NavNode(Lang.Key("nav.grpParam"), "PageForm8", "tab=0");
            testGroup.Children.Add(paramGroup);

            // ② 曲线与采集：曲线是观测窗口，采集参数是它自己的配置页（PT100 /
            // 模拟量 / 两点标定），两者必须挨着。采集参数从参数与标定里挪出来，
            // 因为它决定的是曲线画什么、怎么换算，跟试验参数无关。
            var curveGroup = new NavNode(Lang.Key("nav.grpCurve"));
            curveGroup.Children.Add(new NavNode(Lang.Key("nav.trend"), "PageTrend"));
            // 缩放平移版用 LiveCharts 的 ZoomMode，控件不同所以单独一页；
            // 等验证稳定后由它替代普通曲线页。页面内是压力/流量/温度三个页签。
            curveGroup.Children.Add(new NavNode(Lang.Key("nav.trendZoom"), "PageTrendZoom"));
            curveGroup.Children.Add(new NavNode(Lang.Key("nav.acqParams"), "PageAcqParams"));

            // ③ 调试诊断：状态回看、动作测试。全部常驻显示（开发/测试版）。
            var debugGroup = new NavNode(Lang.Key("nav.grpDebug"));
            debugGroup.Children.Add(new NavNode(Lang.Key("nav.operation"), "PageOperation"));

            // ④ 临时测试：探针台（CLI --probe* 的按钮版，行为完全一致）。
            var labGroup = new NavNode(Lang.Key("nav.grpLab"));
            labGroup.Children.Add(new NavNode("探针台", "PageProbeConsole"));

            // 自动化流程放在"参数与标定"和"曲线与采集"之间：配置 → 跑流程 → 看曲线。
            var automationGroup = new NavNode("自动化流程");
            automationGroup.Children.Add(new NavNode("流程运行", "PageAutoTest"));
            automationGroup.Children.Add(new NavNode("流程配置", "PageAutoConfig"));

            var list = new List<NavNode> { testGroup, automationGroup, curveGroup, debugGroup, labGroup };

            // 总览放在最上面，作为根页；原来 PageAForm4 就是根节点页。
            list.Insert(0, new NavNode(Lang.Key("nav.overview"), "PageAForm4"));
            return list;
        }
    }
}
