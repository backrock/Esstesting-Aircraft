// =============================================================================
// UiCard：卡片容器（标题行 + 内容），见 UiCard.xaml
//   纯视图控件，不碰任何业务；页面只填 Title / Subtitle / HeaderRight / Content。
// =============================================================================
using System.Windows;
using System.Windows.Controls;

namespace WpfAppUI.Controls.Ui
{
    public partial class UiCard : UserControl
    {
        public static readonly DependencyProperty TitleProperty =
            DependencyProperty.Register(nameof(Title), typeof(object), typeof(UiCard), new PropertyMetadata(null));

        public static readonly DependencyProperty SubtitleProperty =
            DependencyProperty.Register(nameof(Subtitle), typeof(object), typeof(UiCard), new PropertyMetadata(null));

        public static readonly DependencyProperty HeaderRightProperty =
            DependencyProperty.Register(nameof(HeaderRight), typeof(object), typeof(UiCard), new PropertyMetadata(null));

        public UiCard() => InitializeComponent();

        /// <summary>标题；为空时标题行整行收起。</summary>
        public object? Title
        {
            get => GetValue(TitleProperty);
            set => SetValue(TitleProperty, value);
        }

        /// <summary>标题后面的小字副标题（灰色）。</summary>
        public object? Subtitle
        {
            get => GetValue(SubtitleProperty);
            set => SetValue(SubtitleProperty, value);
        }

        /// <summary>标题行右端插槽（按钮、标签、提示）。</summary>
        public object? HeaderRight
        {
            get => GetValue(HeaderRightProperty);
            set => SetValue(HeaderRightProperty, value);
        }
    }
}
