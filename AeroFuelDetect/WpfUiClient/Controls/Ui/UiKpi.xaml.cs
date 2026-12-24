// =============================================================================
// UiKpi：一块指标（标签 / 大数值 / 单位 / 备注），见 UiKpi.xaml
// =============================================================================
using System.Windows;
using System.Windows.Controls;

namespace WpfAppUI.Controls.Ui
{
    public partial class UiKpi : UserControl
    {
        public static readonly DependencyProperty LabelProperty =
            DependencyProperty.Register(nameof(Label), typeof(object), typeof(UiKpi), new PropertyMetadata(null));

        public static readonly DependencyProperty ValueProperty =
            DependencyProperty.Register(nameof(Value), typeof(object), typeof(UiKpi), new PropertyMetadata(null));

        public static readonly DependencyProperty UnitProperty =
            DependencyProperty.Register(nameof(Unit), typeof(object), typeof(UiKpi), new PropertyMetadata(null));

        public static readonly DependencyProperty NoteProperty =
            DependencyProperty.Register(nameof(Note), typeof(object), typeof(UiKpi), new PropertyMetadata(null));

        public UiKpi() => InitializeComponent();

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

        /// <summary>数值下面的灰色小字（口径说明、时间等）。</summary>
        public object? Note
        {
            get => GetValue(NoteProperty);
            set => SetValue(NoteProperty, value);
        }
    }
}
