// =============================================================================
// UiReadoutControl：读数卡（圆点 + 标签 + 大数字 + 单位），见 UiReadoutControl.xaml
//   Accent 不传时自动跟随主题强调色（DynamicResource 绑定，切主题会跟着变）。
// =============================================================================
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace WpfAppUI.Control
{
    public partial class UiReadoutControl : UserControl
    {
        public static readonly DependencyProperty LabelProperty =
            DependencyProperty.Register(nameof(Label), typeof(object), typeof(UiReadoutControl), new PropertyMetadata(null));

        public static readonly DependencyProperty ValueProperty =
            DependencyProperty.Register(nameof(Value), typeof(object), typeof(UiReadoutControl), new PropertyMetadata(null));

        public static readonly DependencyProperty UnitProperty =
            DependencyProperty.Register(nameof(Unit), typeof(object), typeof(UiReadoutControl), new PropertyMetadata(null));

        public static readonly DependencyProperty AccentProperty =
            DependencyProperty.Register(nameof(Accent), typeof(Brush), typeof(UiReadoutControl), new PropertyMetadata(null));

        public UiReadoutControl()
        {
            InitializeComponent();

            // 没指定强调色就挂主题令牌；SetResourceReference 是动态的，换主题自动重解析。
            if (GetValue(AccentProperty) is null)
                SetResourceReference(AccentProperty, "Ui.Accent");
        }

        public object? Label
        {
            get => GetValue(LabelProperty);
            set => SetValue(LabelProperty, value);
        }

        public object? Value
        {
            get => GetValue(ValueProperty);
            set => SetValue(ValueProperty, value);
        }

        public object? Unit
        {
            get => GetValue(UnitProperty);
            set => SetValue(UnitProperty, value);
        }

        /// <summary>圆点与数字的颜色（同一张图里的系列色）。</summary>
        public Brush? Accent
        {
            get => (Brush?)GetValue(AccentProperty);
            set => SetValue(AccentProperty, value);
        }
    }
}
