using System.Linq;
using System.Windows;

namespace WpfAppUI
{
    public static class ThemeHelper
    {
        /// <summary>
        /// 切换主题："Light" / "Dark"
        /// </summary>
        public static void ApplyTheme(string themeName)
        {
            var app = Application.Current;

            //移除旧主题字典
            var oldDict = app.Resources.MergedDictionaries
                .FirstOrDefault(d => d.Source?.OriginalString.Contains("Theme") ?? false);
            if (oldDict != null)
            {
                app.Resources.MergedDictionaries.Remove(oldDict);
            }

            Uri themeUri = themeName switch
            {
                "Dark" => new Uri("Themes/DarkTheme.xaml", UriKind.Relative),
                _ => new Uri("Themes/LightTheme.xaml", UriKind.Relative)
            };

            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = themeUri });
        }
    }
}
