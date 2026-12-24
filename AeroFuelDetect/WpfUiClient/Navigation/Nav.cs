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
    ///   2) 树结构与面包屑都来自 Navigation\NavRoutes 一张数据表，
    ///      这里只负责"建页面 / 缓存 / 切页"，不再写死任何节点或文案；
    ///   3) NavRoutes 的 View 与 Create() 的 case 必须一一对应，
    ///      --smoke 会逐页走一遍，漏了就报 MISS。
    /// </summary>
    public sealed class Nav
    {
        private MainWindow? _host;
        private string _view = "";
        private string _query = "";

        public string CurrentView => _view;
        public string CurrentQuery => _query;

        /// <summary>宿主窗口（只读，给页面弹提示用）。</summary>
        public MainWindow? Host => _host;

        // 页面实例缓存：同一页面再次打开沿用同一个实例。
        // 页面里的选择（曲线通道、小看板高度、采集参数草稿等）就存在页面自己的字段里，
        // 切页不会丢，也不再需要 static 变量来"跨页面存活"。
        private readonly Dictionary<string, Page> _pages = new(StringComparer.Ordinal);

        public void Attach(MainWindow host) => _host = host;

        public string Get(string key)
        {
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
            "PageBasicInfo" => new PageBasicInfo(),
            "PageSampleRun" => new PageSampleRun(),
            "PageTempCal" => new PageTempCal(),
            "PageHeatCal" => new PageHeatCal(),
            "PageLocation" => new PageLocation(),
            "PageAcqParams" => new PageAcqParams(),
            "PageStatus" => new PageStatus(),
            "PageTrend" => new PageTrend(),
            "PageProbeConsole" => new PageProbeConsole(),
            _ => null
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
        public string Crumb() => NavRoutes.Crumb(_view, Get("item"));

        /// <summary>The full left hand menu, rebuilt whenever the language changes.</summary>
        public List<NavNode> Tree() => NavRoutes.Render();
    }
}
