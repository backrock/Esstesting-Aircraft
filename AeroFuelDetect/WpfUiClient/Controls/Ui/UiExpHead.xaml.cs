// =============================================================================
// UiExpHead：试验页头卡（原型 expHead），见 UiExpHead.xaml
//   上行是样品号 / 类型标签 / 副标题 + 状态、已用时、剩余；
//   下行是信息 / 定位 / 运行 / 结果 四个 Tab，当前页由 ActiveTab 高亮。
//   控件只负责显示与点击，页面切哪个路由由外层处理（TabClicked 事件）。
//   文字走 Localization.Lang，中英切换时由 Loaded 里的订阅统一刷新。
// =============================================================================
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using WpfAppUI.Localization;

namespace WpfAppUI.Controls.Ui
{
    public partial class UiExpHead : UserControl
    {
        /// <summary>点某个 Tab（参数是 info / loc / run / result）。</summary>
        public event EventHandler<string>? TabClicked;

        public static readonly DependencyProperty SampleNoProperty =
            DependencyProperty.Register(nameof(SampleNo), typeof(object), typeof(UiExpHead), new PropertyMetadata(null));

        public static readonly DependencyProperty TypeNameProperty =
            DependencyProperty.Register(nameof(TypeName), typeof(object), typeof(UiExpHead), new PropertyMetadata(null));

        public static readonly DependencyProperty TypeKindProperty =
            DependencyProperty.Register(nameof(TypeKind), typeof(string), typeof(UiExpHead), new PropertyMetadata("acc"));

        public static readonly DependencyProperty SubTitleProperty =
            DependencyProperty.Register(nameof(SubTitle), typeof(object), typeof(UiExpHead), new PropertyMetadata(null));

        public static readonly DependencyProperty StateTextProperty =
            DependencyProperty.Register(nameof(StateText), typeof(object), typeof(UiExpHead), new PropertyMetadata(null));

        public static readonly DependencyProperty StateKindProperty =
            DependencyProperty.Register(nameof(StateKind), typeof(string), typeof(UiExpHead), new PropertyMetadata("none"));

        public static readonly DependencyProperty ElapsedProperty =
            DependencyProperty.Register(nameof(Elapsed), typeof(object), typeof(UiExpHead), new PropertyMetadata(null));

        public static readonly DependencyProperty RemainProperty =
            DependencyProperty.Register(nameof(Remain), typeof(object), typeof(UiExpHead), new PropertyMetadata(null));

        public static readonly DependencyProperty ActiveTabProperty =
            DependencyProperty.Register(nameof(ActiveTab), typeof(string), typeof(UiExpHead), new PropertyMetadata("",
                (d, e) => ((UiExpHead)d).PaintTabs()));

        private Dictionary<string, Button> _tabs = new();

        public UiExpHead()
        {
            InitializeComponent();
            _tabs = new Dictionary<string, Button>
            {
                ["info"] = TabInfo,
                ["loc"] = TabLoc,
                ["run"] = TabRun,
                ["result"] = TabResult
            };

            Loaded += (_, _) =>
            {
                ApplyLang();
                Lang.Changed += OnLangChanged;
            };
            Unloaded += (_, _) => Lang.Changed -= OnLangChanged;
        }

        public object? SampleNo { get => GetValue(SampleNoProperty); set => SetValue(SampleNoProperty, value); }
        public object? TypeName { get => GetValue(TypeNameProperty); set => SetValue(TypeNameProperty, value); }
        /// <summary>类型标签底色：acc / ok / warn / err / none。</summary>
        public string TypeKind { get => (string)GetValue(TypeKindProperty); set => SetValue(TypeKindProperty, value); }
        public object? SubTitle { get => GetValue(SubTitleProperty); set => SetValue(SubTitleProperty, value); }
        public object? StateText { get => GetValue(StateTextProperty); set => SetValue(StateTextProperty, value); }
        /// <summary>状态胶囊底色：ok（运行中）/ none（待机）等。</summary>
        public string StateKind { get => (string)GetValue(StateKindProperty); set => SetValue(StateKindProperty, value); }
        public object? Elapsed { get => GetValue(ElapsedProperty); set => SetValue(ElapsedProperty, value); }
        public object? Remain { get => GetValue(RemainProperty); set => SetValue(RemainProperty, value); }

        /// <summary>当前页签：info / loc / run / result；空串表示本页不属于试验四页。</summary>
        public string ActiveTab { get => (string)GetValue(ActiveTabProperty); set => SetValue(ActiveTabProperty, value); }

        private void OnLangChanged(object? sender, EventArgs e) => ApplyLang();

        private void ApplyLang()
        {
            LblState.Text = Lang.Pick("状态：", "Status：");
            LblElapsed.Text = Lang.Pick("已用时：", "Elapsed：");
            LblRemain.Text = Lang.Pick("剩余：", "Remain：");
            TxtTabInfo.Text = Lang.Pick("基本信息", "Info");
            TxtTabLoc.Text = Lang.Pick("定位", "Position");
            TxtTabRun.Text = Lang.Pick("运行", "Run");
            TxtTabResult.Text = Lang.Pick("结果", "Result");
        }

        private void Tab_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button b || b.Tag is not string key) return;
            TabClicked?.Invoke(this, key);
        }

        /// <summary>四个 Tab 的高亮：当前页蓝底白字，其余透明底灰字。</summary>
        private void PaintTabs()
        {
            if (_tabs.Count == 0) return;
            foreach (var (key, button) in _tabs)
            {
                var on = key == ActiveTab;
                if (on)
                {
                    button.SetResourceReference(Control.BackgroundProperty, "Primary.Accent.Brush");
                    button.SetResourceReference(Control.ForegroundProperty, "OnAccent.Text.Brush");
                    button.SetResourceReference(Control.BorderBrushProperty, "Primary.Accent.Brush");
                }
                else
                {
                    button.Background = System.Windows.Media.Brushes.Transparent;
                    button.SetResourceReference(Control.ForegroundProperty, "Gray.Text.Brush");
                    button.SetResourceReference(Control.BorderBrushProperty, "Divider.Line.Brush");
                }

                // Foreground 是继承属性，文字直接跟按钮走；这里只额外改粗细
                if (button.Content is TextBlock txt) txt.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
            }
        }
    }
}
