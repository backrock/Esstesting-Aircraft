// =============================================================================
// AppShell：应用外壳的视图层（顶栏 / 左导航 + 页面宿主 / 状态栏）
//   从 MainWindow.xaml 原样搬过来，控件名、事件名、绑定路径、尺寸、内边距全部不变，
//   所以拆分前后界面逐像素一致。
//
// 职责边界（后续 UI 改版只在这一层动）：
//   - 只负责“壳子怎么摆、按钮点什么”；
//   - 页面切换交给 Navigation\Nav，外观文字/面包屑/提示交给 Shell\ChromeController；
//   - 不碰流程、采集、报告、PLC，也不持有任何业务状态。
//
// MainWindow 保留窗口生命周期（WindowChromeFix、采样泵、关闭收尾），
// 通过 Init(owner) 把宿主窗口交给这里，用于标题栏三个按钮与最大化图标切换。
// =============================================================================
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Navigation;
using WpfAppUI.Localization;

namespace WpfAppUI.Shell
{
    public partial class AppShell : UserControl
    {
        private Window? _owner;
        private NavListController? _navList;
        private ChromeController? _chrome;

        public AppShell()
        {
            InitializeComponent();
        }

        /// <summary>左菜单控制器（语言切换、导航后高亮同步由它负责）。</summary>
        public NavListController NavListController => _navList ?? throw new InvalidOperationException("AppShell.Init 未调用");

        /// <summary>外壳外观控制器（顶栏文字、面包屑、状态栏提示、返回）。</summary>
        public ChromeController Chrome => _chrome ?? throw new InvalidOperationException("AppShell.Init 未调用");

        /// <summary>页面宿主。Nav / SmokeRunner / 语言刷新都用这一个入口。</summary>
        public Frame PageHost => ContentFrame;

        /// <summary>面包屑文本块（自检报告要读它的文本）。</summary>
        public TextBlock CrumbBlock => Crumb;

        /// <summary>由 MainWindow 在装配完成后调用一次：接上宿主窗口、建控制器、打开首页。</summary>
        public void Init(Window owner)
        {
            _owner = owner;

            _navList = new NavListController(NavList);
            _chrome = new ChromeController(owner, BrandSub,
                                           BtnBack, StatusMsg, Crumb, _navList);

            Lang.Changed += (_, _) =>
            {
                _chrome.Update();
                _chrome.RefreshLangTexts(ContentFrame);
            };

            ContentFrame.Navigated += FrameNavigated;
            owner.StateChanged += (_, _) => SyncCaptionGlyphs();

            // 窗口尺寸（用户 2026-12-24 口径）：默认 1280×820 普通窗口，用户想最大化自己点；
            // 页面必须随窗口缩小自适应，所以这里绝不再把窗口「撑大」到 1680×1000。
            // 仅当屏幕工作区比默认尺寸还小时夹进工作区，免得窗口超出屏幕。截图钩子可用 AFD_WIN_W/H 指定尺寸。
            if (owner.WindowState != WindowState.Maximized)
            {
                var wa = SystemParameters.WorkArea;
                var ww = owner.Width > 0 ? owner.Width : 1280;
                var wh = owner.Height > 0 ? owner.Height : 820;
                var envW = Environment.GetEnvironmentVariable("AFD_WIN_W");
                var envH = Environment.GetEnvironmentVariable("AFD_WIN_H");
                if (int.TryParse(envW, out var pw) && pw > 0) ww = pw;
                if (int.TryParse(envH, out var ph) && ph > 0) wh = ph;
                if (wa.Width > 0 && wa.Height > 0)
                {
                    ww = Math.Min(ww, Math.Max(wa.Width, 960));
                    wh = Math.Min(wh, Math.Max(wa.Height, 600));
                }
                owner.Width = ww;
                owner.Height = wh;
            }

            SyncCaptionGlyphs();   // 构造期窗口就可能已经是最大化
            _chrome.Update();
            // TEMP-SHOT（截图用，交付前删除）：AFD_START_VIEW 可直接落到指定页
            var shot = Environment.GetEnvironmentVariable("AFD_START_VIEW");
            if (!string.IsNullOrEmpty(shot))
                AppHost.Current.Nav.Go(null, shot, Environment.GetEnvironmentVariable("AFD_START_QUERY") ?? "");
            else
                AppHost.Current.Nav.Go(null, "PageDashboard");   // 原型默认落在「工作台」

            // TEMP-DPI（测完删除）：AFD_SHOT 指定输出路径时，页面落定后自渲染整窗取证
            var shotPath = Environment.GetEnvironmentVariable("AFD_SHOT");
            if (!string.IsNullOrEmpty(shotPath))
            {
                var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
                t.Tick += (s, e) =>
                {
                    t.Stop();
                    try
                    {
                        var page = ContentFrame.Content as FrameworkElement;
                        var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                            (int)ActualWidth, (int)ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                        rtb.Render(this);
                        using (var fs = System.IO.File.Create(shotPath))
                        {
                            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                            enc.Save(fs);
                        }
                        System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "dpi.txt"),
                            $"win={ActualWidth:F0}x{ActualHeight:F0} frame={ContentFrame.ActualWidth:F0} page={page?.ActualWidth:F0}" + Environment.NewLine);
                    }
                    catch (Exception ex) { System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "dpi.txt"), "ERR " + ex.Message + Environment.NewLine); }
                };
                t.Start();
            }
        }

        // ---------------- XAML 事件转发 ----------------
        private void BtnBack_Click(object sender, RoutedEventArgs e)
        {
            if (_chrome != null) _chrome.GoBack(ContentFrame);
        }

        private void BtnMin_Click(object sender, RoutedEventArgs e)
        {
            if (_owner != null) _owner.WindowState = WindowState.Minimized;
        }

        private void BtnMax_Click(object sender, RoutedEventArgs e)
        {
            if (_owner == null) return;
            _owner.WindowState = _owner.WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e) => _owner?.Close();

        private void FrameNavigated(object sender, NavigationEventArgs e)
        {
            if (e.Content is DependencyObject root) Lang.Apply(root);
            if (e.Content is ILangRefresh p) p.RefreshLang();
            Reflect();
        }

        // ---------------- 对外（MainWindow / Nav 转发用） ----------------
        /// <summary>导航完成后同步面包屑与菜单高亮。</summary>
        public void Reflect()
        {
            _chrome?.UpdateCrumb();
            _navList?.SyncSelection();
        }

        public void ShowMessage(string message) => _chrome?.ShowMessage(message);

        /// <summary>切换语言后补刷当前页与 VM 里的动态文字。</summary>
        public void RefreshLangTexts() => _chrome?.RefreshLangTexts(ContentFrame);

        /// <summary>最大化时按钮图标换成“双框”，提示文字跟着变。</summary>
        private void SyncCaptionGlyphs()
        {
            if (GlyphMax is null || GlyphRestore is null || BtnMax is null) return;
            var maximized = _owner?.WindowState == WindowState.Maximized;
            GlyphMax.Visibility = maximized ? Visibility.Collapsed : Visibility.Visible;
            GlyphRestore.Visibility = maximized ? Visibility.Visible : Visibility.Collapsed;
            BtnMax.ToolTip = maximized ? "还原" : "最大化";
        }
    }
}
