// =============================================================================
// UiTagControl：状态胶囊标签，见 UiTagControl.xaml
//   State 用字符串而不是枚举，XAML 里直接写 State="ok" 就能用；
//   页面里由绑定给出状态时，VM 侧给同样的字符串即可（不引入新枚举类型）。
// =============================================================================
using System.Windows;
using System.Windows.Controls;

namespace WpfAppUI.Control
{
    public partial class UiTagControl : UserControl
    {
        public static readonly DependencyProperty TextProperty =
            DependencyProperty.Register(nameof(Text), typeof(object), typeof(UiTagControl), new PropertyMetadata(null));

        public static readonly DependencyProperty StateProperty =
            DependencyProperty.Register(nameof(State), typeof(string), typeof(UiTagControl), new PropertyMetadata("none"));

        public UiTagControl() => InitializeComponent();

        public object? Text
        {
            get => GetValue(TextProperty);
            set => SetValue(TextProperty, value);
        }

        /// <summary>none / ok / warn / err / acc。</summary>
        public string State
        {
            get => (string)GetValue(StateProperty);
            set => SetValue(StateProperty, value);
        }
    }
}
