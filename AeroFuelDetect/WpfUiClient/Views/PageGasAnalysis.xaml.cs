using System.Windows;
using System.Windows.Controls;
using WpfAppUI.Navigation;

namespace WpfAppUI.Views
{
    /// <summary>form2 / Form3: gas analyser read-out.</summary>
    public partial class PageGasAnalysis : Page
    {
        public PageGasAnalysis() => InitializeComponent();

        private void GoBack(object s, RoutedEventArgs e) => Nav.Go(this, "PageAForm4");
    }
}
