using System.Windows;
using System.Windows.Controls;
using WpfAppUI.Navigation;

namespace WpfAppUI.Views
{
    /// <summary>Original AForm4: the eight category entry menu of Aircraft-Motis.</summary>
    public partial class PageAForm4 : Page
    {
        public PageAForm4() => InitializeComponent();

        private void GoFuelImpact(object s, RoutedEventArgs e) => Nav.Go(this, "PageForm6");
        private void GoForm5(object s, RoutedEventArgs e) => Nav.Go(this, "PagePlaceholder", "slot=material");
        private void GoForm2(object s, RoutedEventArgs e) => Nav.Go(this, "PageGasAnalysis", "mode=2");
        private void GoForm3(object s, RoutedEventArgs e) => Nav.Go(this, "PageGasAnalysis", "mode=3");
        private void GoForm8A(object s, RoutedEventArgs e) => Nav.Go(this, "PageForm8", "tab=0");
        private void GoForm8B(object s, RoutedEventArgs e) => Nav.Go(this, "PageForm8", "tab=1");
        private void GoForm8E(object s, RoutedEventArgs e) => Nav.Go(this, "PageForm8", "tab=4");
        private void GoForm8F(object s, RoutedEventArgs e) => Nav.Go(this, "PageForm8", "tab=5");
        private void GoForm999(object s, RoutedEventArgs e) => Nav.Go(this, "PagePlaceholder", "slot=erp");

        private void GoBack(object s, RoutedEventArgs e) => Nav.Go(this, "PageStatus");

        private void GoExit(object s, RoutedEventArgs e) => Application.Current.Shutdown();
    }
}
