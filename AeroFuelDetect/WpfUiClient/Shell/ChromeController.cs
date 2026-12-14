// =============================================================================
// ChromeController：窗口“外壳外观”的全部逻辑（顶栏文字 / 面包屑 / 状态栏提示 / 语言框 / 主题按钮 / 返回）
//   从 MainWindow 拆出来的原因：它只碰这些控件和 Lang/Theme 两处服务，
//   和页面、流程、采集没有任何关系；改文案只改这一个文件。
//   状态栏提示条自带 5 秒后自动恢复的定时器，也归这里（原来在窗口里再挂一个 _msgTimer）。
// =============================================================================
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WpfAppUI.Localization;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Shell
{
    public sealed class ChromeController
    {
        private readonly Window _window;
        private readonly TextBlock _brandSub;
        private readonly TextBlock _menuTitle;
        private readonly TextBlock _langLabel;
        private readonly Button _btnLight;
        private readonly Button _btnDark;
        private readonly Button _btnBack;
        private readonly TextBlock _statusMsg;
        private readonly TextBlock _crumb;
        private readonly NavTreeController _tree;
        private readonly DispatcherTimer _msgTimer;
        private string _message = string.Empty;

        public ChromeController(Window window, TextBlock brandSub, TextBlock menuTitle, TextBlock langLabel,
                                Button btnLight, Button btnDark, Button btnBack, TextBlock statusMsg,
                                TextBlock crumb, NavTreeController tree)
        {
            _window = window;
            _brandSub = brandSub;
            _menuTitle = menuTitle;
            _langLabel = langLabel;
            _btnLight = btnLight;
            _btnDark = btnDark;
            _btnBack = btnBack;
            _statusMsg = statusMsg;
            _crumb = crumb;
            _tree = tree;

            _msgTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _msgTimer.Tick += (_, _) =>
            {
                _msgTimer.Stop();
                _message = string.Empty;
                _statusMsg.Text = Lang.Key("app.status");
            };
        }

        public void Update()
        {
            _window.Title = Lang.IsEnglish
                ? "Aircraft Materials Fire Test 2.0"
                : "燃烧试验上位机 - 航空器材料燃烧测试方法 2.0";
            _brandSub.Text = Lang.Key("app.sub");
            _menuTitle.Text = Lang.Key("app.menu");
            _langLabel.Text = Lang.Key("app.lang");
            _btnLight.Content = Lang.Key("app.light");
            _btnDark.Content = Lang.Key("app.dark");
            _btnBack.Content = "←";
            _btnBack.ToolTip = Lang.Key("app.back");
            _statusMsg.Text = _message.Length > 0 ? _message : Lang.Key("app.status");

            _tree.Rebuild();
            UpdateCrumb();
            _tree.SyncSelection();
        }

        public void UpdateCrumb() => _crumb.Text = AppHost.Current.Nav.Crumb();

        /// <summary>
        /// 窗口句柄刚建好时把系统标题栏染成当前主题色（启动时 App 里那次 ApplyTheme 早于本窗口）。
        /// </summary>
        public void ApplyTitleBarTheme()
            => Hmi.Themes.TitleBarTheme.Apply(_window, AppHost.Current.Theme.Current == "Dark");

        /// <summary>状态栏提示：显示 5 秒后自动回到默认文案。</summary>
        public void ShowMessage(string message)
        {
            _message = message;
            _statusMsg.Text = message;
            _msgTimer.Stop();
            _msgTimer.Start();
        }

        public void OnLanguageChanged(ComboBoxItem? item)
        {
            if (item is null) return;
            var tag = item.Tag as string;
            Lang.Set(tag == "En" ? UiLang.En : UiLang.Zh);
        }

        public void GoBack(Frame frame)
        {
            if (frame.CanGoBack) frame.GoBack();
            else AppHost.Current.Nav.Go(null, "PageStatus");
        }

        /// <summary>
        /// 切换语言后补刷“代码/绑定生成”的文本：左菜单与面包屑由 Update 处理，
        /// 这里负责当前页和 VM 里的动态文字（曲线底部统计、-- 无数据、模式回读等）。
        /// </summary>
        public void RefreshLangTexts(Frame frame)
        {
            if (frame.Content is DependencyObject root) Lang.Apply(root);
            AppHost.Current.Live.RaiseAll();
            AppHost.Current.Status.RaiseAll();
            AppHost.Current.Watch.TickModeWatch();
            if (frame.Content is ILangRefresh page) page.RefreshLang();
        }
    }
}
