using System.Windows;
using System.Windows.Controls;
using WpfAppUI.Localization;
using WpfAppUI.Navigation;

namespace WpfAppUI.Views
{
    /// <summary>Original Form6: the fuel flame impact category list (7 items + back).</summary>
    public partial class PageForm6 : Page
    {
        public PageForm6() => InitializeComponent();

        // Each list item opens the same 1A sub menu; the chosen category is carried
        // in the query and shown in the header, on the breadcrumb and in the tree.
        private void Pick(object s, RoutedEventArgs e)
        {
            var key = (s as FrameworkElement)?.Tag as string ?? "hose";
            HeadText.Text = Lang.Key("nav." + key);
            Nav.Go(this, "PageForm1A", "item=" + key);
        }

        private void GoBack(object s, RoutedEventArgs e) => Nav.Go(this, "PageAForm4");
    }
}
