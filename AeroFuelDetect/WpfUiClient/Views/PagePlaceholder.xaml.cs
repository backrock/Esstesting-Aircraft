using System;
using System.Windows;
using System.Windows.Controls;
using WpfAppUI.Localization;
using WpfAppUI.Navigation;

namespace WpfAppUI.Views
{
    /// <summary>
    /// Form5 / Form1 / Form10 / Form7 / Form999AAA: pages that exist in the old build
    /// without any wired function. They are kept as titled placeholders, as requested.
    /// </summary>
    public partial class PagePlaceholder : Page
    {
        private string _slot = "";

        public PagePlaceholder()
        {
            InitializeComponent();
            Loaded += (_, _) => { _slot = Nav.Get("slot"); ApplyText(); Lang.Changed += OnLangChanged; };
            Unloaded += (_, _) => Lang.Changed -= OnLangChanged;
        }

        private void OnLangChanged(object? s, EventArgs e) => ApplyText();

        private void ApplyText()
        {
            var title = _slot switch
            {
                "material" => Lang.Key("nav.material"),
                "erp" => Lang.Key("nav.erp"),
                "form5" => "Form5",
                "form1" => "Form1",
                "form10" => "Form10",
                "form7" => "Form7",
                _ => _slot
            };
            if (string.IsNullOrEmpty(title)) title = "Form";

            TitleText.Text = title;
            HintText.Text = Lang.IsEnglish
                ? $"Legacy window: {title} - layout kept, no function wired."
                : $"旧工程窗体：{title}（按原布局保留占位，功能未接线）";
        }

        private void GoBack(object s, RoutedEventArgs e) => Nav.Go(this, "PageAForm4");
    }
}
