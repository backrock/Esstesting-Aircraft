using System;
using System.Windows;

namespace WpfAppUI
{
    /// <summary>
    /// 主题切换。两套主题都是工程自带的 Themes\Theme.Light.xaml / Theme.Dark.xaml
    /// （内部再合并 AeroFuelDetect.Themes.dll 里的令牌与全部控件字典），
    /// 不依赖任何外部工程或外部路径。
    ///
    /// 固定替换 MergedDictionaries[0]：页面里所有画笔都走 DynamicResource，
    /// 换掉第 0 项后整棵可视化树会重新解析，不会残留上一套颜色。
    /// </summary>
    public static class ThemeHelper
    {
        public static string Current { get; private set; } = "Light";

        public static void ApplyTheme(string themeName)
        {
            var app = Application.Current;
            if (app == null) return;

            var uri = new Uri(
                themeName == "Dark" ? "Themes/Theme.Dark.xaml" : "Themes/Theme.Light.xaml",
                UriKind.Relative);
            var dict = new ResourceDictionary { Source = uri };

            var md = app.Resources.MergedDictionaries;
            if (md.Count == 0)
            {
                md.Add(dict);
            }
            else
            {
                md[0] = dict;
            }

            Current = themeName == "Dark" ? "Dark" : "Light";

            // 系统标题栏是 DWM 画的，换完字典要单独重设一次，否则它会停在启动时的旧配色。
            // 通用实现放在主题库里（AeroFuelDetect.Themes.TitleBarTheme），这里只负责通知各窗口。
            foreach (Window w in app.Windows)
                AeroFuelDetect.Themes.TitleBarTheme.Apply(w, Current == "Dark");
        }
    }
}
