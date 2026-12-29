// =============================================================================
// UiCardControl：卡片容器（标题行 + 内容），见 UiCardControl.xaml
//   纯视图控件，不碰任何业务；页面只填 Title / Subtitle / HeaderRight / Content。
//   标题行的显隐与文本在这里直接写入，不依赖 XAML 里的 DataTrigger 绑定。
// =============================================================================
using System.Windows;
using System.Windows.Controls;

namespace WpfAppUI.Control
{
    public partial class UiCardControl : UserControl
    {
        public static readonly DependencyProperty TitleProperty =
            DependencyProperty.Register(nameof(Title), typeof(object), typeof(UiCardControl),
                new PropertyMetadata(null, (d, _) => ((UiCardControl)d).ApplyHeader()));

        public static readonly DependencyProperty SubtitleProperty =
            DependencyProperty.Register(nameof(Subtitle), typeof(object), typeof(UiCardControl),
                new PropertyMetadata(null, (d, _) => ((UiCardControl)d).ApplyHeader()));

        public static readonly DependencyProperty HeaderRightProperty =
            DependencyProperty.Register(nameof(HeaderRight), typeof(object), typeof(UiCardControl),
                new PropertyMetadata(null, (d, _) => ((UiCardControl)d).ApplyHeader()));

        public UiCardControl()
        {
            InitializeComponent();
            ApplyHeader();
        }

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

        /// <summary>
        /// 把三个属性写进标题行：Title 为空则整行收起（不占一条空白带），
        /// 否则显示标题、副标题和右端插槽。构造期控件还没生成时直接跳过，
        /// InitializeComponent 之后会再调一次。
        /// </summary>
        private void ApplyHeader()
        {
            if (HeaderRow is null) return;   // 构造期、内部树还没生成

            var title = Title?.ToString() ?? string.Empty;
            if (string.IsNullOrEmpty(title))
            {
                HeaderRow.Visibility = Visibility.Collapsed;
                return;
            }

            HeaderRow.Visibility = Visibility.Visible;
            TitleText.Text = title;
            SubText.Text = Subtitle?.ToString() ?? string.Empty;
            SubText.Visibility = string.IsNullOrEmpty(SubText.Text) ? Visibility.Collapsed : Visibility.Visible;
            HeaderHost.Content = HeaderRight;
        }
    }
}
