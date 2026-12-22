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
    /// 全程序唯一导航入口。要点：
    ///   1) 页面对象直接 new 出来（不走相对 Resource URI），页面缺失或构造异常
    ///      只会在状态栏报一句，绝不会把整个程序打崩；
    ///   2) 页面名字符串与 Create() 里的 case 必须一一对应，删页时要同时删掉
    ///      Create 分支、Crumb 分支、MainWindow.BeginSmoke 的清单和 Tree() 里的节点；
    ///   3) 面包屑（Crumb）按"主菜单 › 燃油火焰冲击 › 动力软管组件 2 › 子页"拼，
    ///      语言切换后由 MainWindow.RefreshLangTexts 重算；
    ///   4) Tree() 每次语言切换都会重建，节点里存的是 Lang 键，不是中文字面量。
    /// </summary>
    public sealed class Nav
    {
        private MainWindow? _host;
        private string _view = "";
        private string _query = "";
        // 开发/测试版：四个分组全部常驻可见。分组只是为了让入口好找，
        // 不做任何启动参数屏蔽；动作测试页能写 PLC，靠页面内的二次确认护栏。
        // 曲线图 / 实时状态放在①试验业务里，试验时就有观测窗口。

        public string CurrentView => _view;
        public string CurrentQuery => _query;

        /// <summary>宿主窗口（只读，给页面弹提示用）。</summary>
        public MainWindow? Host => _host;

        // 页面实例缓存：同一页面再次打开沿用同一个实例。
        // 页面里的选择（曲线通道、小看板高度、采集参数草稿等）就存在页面自己的字段里，
        // 切页不会丢，也不再需要 static 变量来"跨页面存活"。
        private readonly Dictionary<string, Page> _pages = new(StringComparer.Ordinal);

        public void Attach(MainWindow host) => _host = host;

        public string Get(string key)        {
            if (string.IsNullOrEmpty(_query)) return "";
            foreach (var part in _query.TrimStart('?').Split('&'))
            {
                var kv = part.Split('=');
                if (kv.Length == 2 && string.Equals(kv[0], key, StringComparison.OrdinalIgnoreCase))
                    return Uri.UnescapeDataString(kv[1]);
            }
            return "";
        }

        public void Go(Page? source, string view, string query = "")
        {
            Frame? frame = FindFrame(source) ?? _host?.ContentFrame;
            if (frame == null)
            {
                Toast(Lang.Key("app.noFrame"));
                return;
            }

            Page? page;
            try
            {
                if (!_pages.TryGetValue(view, out page))
                {
                    page = Create(view);
                    if (page != null)
                    {
                        // 语言刷新只挂一次（页面实例复用，重复挂会叠 handler）。
                        var created = page;
                        created.Loaded += (_, _) => Lang.Apply(created);
                        _pages[view] = created;
                    }
                }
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

            // 页面各自在构造函数里设好 DataContext（自己的页面 VM 或直接绑某个窄模型）；
            // 没有绑定的页面就是纯控件驱动，不再从窗口往下兜底。

            _view = view;
            _query = query ?? "";
            _host?.ReflectNavigation();
            try
            {
                // 缓存复用后，重复点当前这一页时 Frame 里已经是同一个实例，
                // 再 Navigate 一次不会触发 Navigated（重复导航会把页面事件断掉）。
                if (!ReferenceEquals(frame.Content, page))
                    frame.Navigate(page);
            }
            catch (Exception ex)
            {
                Toast(Lang.Key("app.pageError", view, ex.Message));
            }
        }

        public Page? Create(string view) => view switch
        {
            "PageAForm4" => new PageAForm4(),
            "PageForm6" => new PageForm6(),
            "PageForm1A" => new PageForm1A(),
            "PageForm1B" => new PageForm1B(),
            "PageForm1D" => new PageForm1D(),
            "PageTempCal" => new PageTempCal(),
            "PageHeatCal" => new PageHeatCal(),
            "PageLocation" => new PageLocation(),
            "PageAcqParams" => new PageAcqParams(),
            "PageStatus" => new PageStatus(),
            "PageTrend" => new PageTrend(),
            "PageProbeConsole" => new PageProbeConsole(),            _ => null
        };

        /// <summary>Walk up from the page to the Frame that hosts it.</summary>
        private Frame? FindFrame(DependencyObject? node)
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

        public void Toast(string message) => _host?.ShowMessage(message);

        /// <summary>Breadcrumb for the current view, e.g. 主菜单 › 燃油火焰冲击 › 动力软管组件 › 样品测试.</summary>
        public string Crumb()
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

            switch (_view)
            {
                case "PageStatus": parts.Add(Lang.Key("nav.status")); break;
                case "PageTrend":
                    parts.Add(Lang.Key("nav.root"));
                    parts.Add(Lang.Key("nav.grpCurve"));
                    parts.Add(Lang.Key("nav.trend"));
                    break;
                case "PageProbeConsole": parts.Add(Lang.Key("nav.grpLab")); parts.Add(Lang.Key("nav.probe")); break;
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
                case "PageTempCal":
                    parts.Add(Lang.Key("nav.root"));
                    parts.Add(Lang.Key("nav.flame"));
                    parts.Add(ItemKey());
                    parts.Add(Lang.Key("nav.thermoCal"));
                    break;
                case "PageHeatCal":
                    parts.Add(Lang.Key("nav.root"));
                    parts.Add(Lang.Key("nav.flame"));
                    parts.Add(ItemKey());
                    parts.Add(Lang.Key("nav.heatCal"));
                    break;
                case "PageAcqParams":
                    parts.Add(Lang.Key("nav.root"));
                    parts.Add(Lang.Key("nav.grpCurve"));
                    parts.Add(Lang.Key("nav.acqParams"));
                    break;
                default:
                    parts.Add(Lang.Key("nav.root"));
                    break;
            }

            return string.Join("  ›  ", parts);
        }

        /// <summary>The full left hand menu, rebuilt whenever the language changes.</summary>
        public List<NavNode> Tree()
        {
            // ① 试验业务：旧工程原样，命名与旧窗体一致。报告查询只保留这一份，
            // hose2 下原来那份 tab=5 是重复入口，已删。
            var hose2 = new NavNode(Lang.Key("nav.hose2"), "PageForm1A", "item=hose2");
            hose2.Children.Add(new NavNode(Lang.Key("nav.basic"), "PageForm1B", "item=hose2"));
            hose2.Children.Add(new NavNode(Lang.Key("nav.position"), "PageLocation", "item=hose2"));
            hose2.Children.Add(new NavNode(Lang.Key("nav.sample"), "PageForm1D", "item=hose2"));
            hose2.Children.Add(new NavNode(Lang.Key("nav.thermoCal"), "PageTempCal", "item=hose2"));
            hose2.Children.Add(new NavNode(Lang.Key("nav.heatCal"), "PageHeatCal", "item=hose2"));

            var flame = new NavNode(Lang.Key("nav.flame"), "PageForm6");
            flame.Children.Add(hose2);
            // 旧工程 Form6 只有"动力软管组件 2"一个真实入口；其余 5 个试验类型
            // 在旧工程里没有任何 Show 调用，永远点不到，不再保留入口。

            var testGroup = new NavNode(Lang.Key("nav.grpTest"));
            testGroup.Children.Add(flame);
            // 旧 form2/Form3（气体分析）只能从 Form1 进入，而 Form1 无任何入口，
            // 属永久不可达页面，已随页面一起删除。
            testGroup.Children.Add(new NavNode(Lang.Key("nav.status"), "PageStatus"));
            // 报告查询已改成"直接打开检测报告文件夹"，不再需要旧 Form8 宿主页（已删除）。

            // 参数与标定：当前现场入口是“动力软管组件2”（Form1A），
            // 这条路径下只有 1B 基本信息、1C 位置定位、1D 样品测试和报告查询，
            // 旧工程没有 8A~8E 参数/校准页。先隐藏该菜单组，代码保留不删，
            // 等现场确认是否还需要旧“动力软管组件”那条路径再决定去留。
            // var paramGroup = new NavNode(Lang.Key("nav.grpParam"), "PageForm8", "tab=0");
            // testGroup.Children.Add(paramGroup);

            // ② 曲线与采集：曲线是观测窗口，采集参数是它自己的配置页（PT100 /
            // 模拟量 / 两点标定），两者必须挨着。采集参数从参数与标定里挪出来，
            // 因为它决定的是曲线画什么、怎么换算，跟试验参数无关。
            var curveGroup = new NavNode(Lang.Key("nav.grpCurve"));
            curveGroup.Children.Add(new NavNode(Lang.Key("nav.trend"), "PageTrend"));
            curveGroup.Children.Add(new NavNode(Lang.Key("nav.acqParams"), "PageAcqParams"));

            // ④ 临时测试：探针台（CLI --probe* 的按钮版，行为完全一致）。
            var labGroup = new NavNode(Lang.Key("nav.grpLab"));
            labGroup.Children.Add(new NavNode(Lang.Key("nav.probe"), "PageProbeConsole"));

            // 自动化流程（PageAutoTest / PageAutoConfig）已停用：流程已收敛到三个试验页，
            // 旧自动化入口不再显示，页面类保留但无法从菜单进入。
            var list = new List<NavNode> { testGroup, curveGroup, labGroup };

            // 总览放在最上面，作为根页；原来 PageAForm4 就是根节点页。
            list.Insert(0, new NavNode(Lang.Key("nav.overview"), "PageAForm4"));
            return list;
        }
    }
}


