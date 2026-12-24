// =============================================================================
// ChromeController：窗口“外壳外观”的全部逻辑（顶栏文字 / 面包屑 / 状态栏提示 / 返回）
//   从 MainWindow 拆出来的原因：它只碰这些控件和 Lang/Theme 两处服务，
//   和页面、流程、采集没有任何关系；改文案只改这一个文件。
//   2026-12-16：语言下拉与浅色/深色按钮从顶栏搬到「状态监视」页（PageStatus），
//   这里不再持有 LangLabel / BtnLight / BtnDark；状态栏提示空闲时留空，
//   只在使用 ShowMessage 的 5 秒内显示临时消息（原来常驻一句“就绪…”占位）。
// =============================================================================
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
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
        private readonly Button _btnBack;
        private readonly TextBlock _statusMsg;
        private readonly TextBlock _crumb;
        private readonly NavTreeController _tree;
        private readonly DispatcherTimer _msgTimer;
        private string _message = string.Empty;

        public ChromeController(Window window, TextBlock brandSub, TextBlock menuTitle,
                                Button btnBack, TextBlock statusMsg,
                                TextBlock crumb, NavTreeController tree)
        {
            _window = window;
            _brandSub = brandSub;
            _menuTitle = menuTitle;
            _btnBack = btnBack;
            _statusMsg = statusMsg;
            _crumb = crumb;
            _tree = tree;

            _msgTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _msgTimer.Tick += (_, _) =>
            {
                _msgTimer.Stop();
                _message = string.Empty;
                _statusMsg.Text = string.Empty;      // 空闲不占位
            };
        }

        public void Update()
        {
            _window.Title = Lang.IsEnglish
                ? "Aircraft Materials Fire Test 2.0"
                : "燃烧试验上位机 - 航空器材料燃烧测试方法 2.0";
            _brandSub.Text = Lang.Key("app.sub");
            _menuTitle.Text = Lang.Key("app.menu");
            _btnBack.ToolTip = Lang.Key("app.back");
            // 返回按钮的箭头由 XAML 里的矢量 Path 提供，这里不改 Content，只换提示语
            _statusMsg.Text = _message;              // 只有临时消息，空闲为空串

            _tree.Rebuild();
            UpdateCrumb();
            _tree.SyncSelection();
        }

        /// <summary>
        /// 面包屑：按 NavRoutes.Crumb() 的“›”分段渲染，最后一段加粗放大（原型 .crumb b）。
        /// 各段原样保留前后空格，拼回去的纯文本与原串逐字一致，自检比对不受影响。
        /// </summary>
        public void UpdateCrumb()
        {
            var text = AppHost.Current.Nav.Crumb();
            _crumb.Inlines.Clear();
            if (string.IsNullOrEmpty(text)) return;

            var parts = text.Split('›');
            for (var i = 0; i < parts.Length; i++)
            {
                var isLast = i == parts.Length - 1;
                if (i > 0) AddRun("›", false);
                AddRun(parts[i], isLast);
            }
        }

        /// <summary>单个面包屑片段：中间段灰色 13，末段主文字色 14 加粗。</summary>
        private void AddRun(string text, bool isLast)
        {
            var run = new Run(text)
            {
                FontSize = isLast ? 14 : 13,
                FontWeight = isLast ? FontWeights.SemiBold : FontWeights.Normal
            };
            run.SetResourceReference(TextElement.ForegroundProperty,
                                     isLast ? "Primary.Text.Brush" : "Gray.Text.Brush");
            _crumb.Inlines.Add(run);
        }

        /// <summary>状态栏提示：显示 5 秒后自动清空。</summary>
        public void ShowMessage(string message)
        {
            _message = message;
            _statusMsg.Text = message;
            _msgTimer.Stop();
            _msgTimer.Start();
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
