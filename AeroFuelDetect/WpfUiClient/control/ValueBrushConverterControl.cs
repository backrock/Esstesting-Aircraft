// =============================================================================
// ValueBrushConverterControl：读数数值的着色规则（贴原型读数块）
//   有值（"24.6" 这类）→ 用 ConverterParameter 指定的通道令牌色；
//   没值（"--" / "—" / 空）→ 退回三级文字灰，避免待机时满屏彩色横杠像报错。
//   颜色本身仍来自 Themes\Tokens.Ui.Light/Dark.xaml，页面不写死任何色值。
// =============================================================================
using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace WpfAppUI.Control
{
    public sealed class ValueBrushConverterControl : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            var text = (value as string ?? string.Empty).Trim();
            var blank = text.Length == 0 || text == "--" || text == "—";
            var key = blank ? "Ui.Text.Tertiary" : (parameter as string ?? "Ui.Text.Primary");
            return Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => Binding.DoNothing;
    }
}
