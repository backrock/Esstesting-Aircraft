using System;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using WpfAppUI.Localization;
using WpfAppUI.Services;

using WpfAppUI.Model;
namespace WpfAppUI.Pages
{
    /// <summary>
    /// 设置页，版式对齐原型 settings：界面（主题 / 语言）、路径、关于三张卡。
    /// 语言切换本期不做（English 置灰）；主题只有浅色与深蓝两套，切换立即生效。
    /// 本页只读路径信息，不写 ini、不发指令。
    /// </summary>
    public partial class PageSettings : Page
    {
        public PageSettings()
        {
            InitializeComponent();
            ShowPaths();
            ShowVersion();
            ShowTheme();
            ShowLang();
            // 页面由 Nav 缓存，订阅放 Loaded、退订放 Unloaded，避免重复挂
            Loaded += (_, _) =>
            {
                ShowTheme();
                Lang.Changed -= OnLangChanged;
                Lang.Changed += OnLangChanged;
            };
            Unloaded += (_, _) => Lang.Changed -= OnLangChanged;
        }

        private void OnLangChanged(object? sender, EventArgs e)
        {
            ShowPaths();
            ShowVersion();
            ShowLang();
        }

        private void ShowPaths()
        {
            PathIni.Text = Relative(IniService.ConfigPath);
            PathData.Text = Relative(ReportService.DataDir);
            PathReport.Text = Relative(ReportService.ReportDir);
            PathLog.Text = Relative(Path.Combine(AppContext.BaseDirectory, "Ui", "logs"));
            PathModbus.Text = Relative(Path.Combine(AppContext.BaseDirectory, "Modbus", "config", "modbus.json"));
        }

        /// <summary>路径显示成相对程序目录的形式（现场看比一长串绝对路径直观）。</summary>
        private static string Relative(string abs)
        {
            var baseDir = AppContext.BaseDirectory;
            return abs.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase)
                ? abs.Substring(baseDir.Length).TrimStart('\\')
                : abs;
        }

        /// <summary>与顶栏品牌块里的 v2.0 保持一致（改版本时两处同步改）。</summary>
        private void ShowVersion() => AppVersion.Text = "v2.0";

        private void ShowTheme()
        {
            var dark = AppHost.Current.Theme.Current == "Dark";
            BtnThemeLight.Style = (Style)FindResource(dark ? "UiBtnSm" : "UiBtnPrimary");
            BtnThemeDark.Style = (Style)FindResource(dark ? "UiBtnPrimary" : "UiBtnSm");
            // 语言本期只做中文，两个按钮都按"当前状态"显示，English 保持禁用
            BtnLangZh.Style = (Style)FindResource("UiBtnPrimary");
            BtnLangEn.Style = (Style)FindResource("UiBtnSm");
        }

        // 中英切换：设置页这两个按钮是唯一入口。Lang.Set 会把所有窗口里 XAML 上的
        // 中文字面量整块换成英文（切回中文用最初的字面量还原），不用重启。
        private void PickLangZh(object sender, RoutedEventArgs e) => SetLang(UiLang.Zh);
        private void PickLangEn(object sender, RoutedEventArgs e) => SetLang(UiLang.En);

        private void SetLang(UiLang target)
        {
            Lang.Set(target);
            ShowLang();
        }

        /// <summary>当前语言那个按钮高亮，另一个用弱样式（与主题按钮同一套视觉）。</summary>
        private void ShowLang()
        {
            var english = Lang.IsEnglish;
            BtnLangZh.Style = (Style)FindResource(english ? "UiBtnSm" : "UiBtnPrimary");
            BtnLangEn.Style = (Style)FindResource(english ? "UiBtnPrimary" : "UiBtnSm");
        }

        private void PickLight(object sender, RoutedEventArgs e) => ApplyTheme("Light");
        private void PickDark(object sender, RoutedEventArgs e) => ApplyTheme("Dark");

        private void ApplyTheme(string name)
        {
            AppHost.Current.Theme.ApplyTheme(name);
            ShowTheme();
        }
    }
}
