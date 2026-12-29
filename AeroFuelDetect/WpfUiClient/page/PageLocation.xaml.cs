// =============================================================================
// PageLocation：定位页外壳（2026-12-24 批 6-4）
//   原来 317 行的定位内容已抽到 Controls\LocationControl（校准页的「定位」页签嵌同一块），
//   本页只负责页头卡、页签跳转和底部「下一步 → 执行」。
//   坐标只有一份（Pos.D_Data1..D_Data7），所有流程共享。
// =============================================================================
using System.Windows;
using System.Windows.Controls;
using WpfAppUI.Control;

using WpfAppUI.Model;
namespace WpfAppUI.Pages
{
    public partial class PageLocation : Page
    {
        private string _item = "hose";
        private string _runId = "";
        private ExpHeadService? _expHead;

        public PageLocation()
        {
            InitializeComponent();
            Loaded += (_, _) =>
            {
                var it = AppHost.Current.Nav.Get("item");
                _item = string.IsNullOrEmpty(it) ? "hose" : it;
                _runId = AppHost.Current.Nav.Get("run");
                ExpHead.TabClicked += OnExpTab;
                _expHead?.Dispose();
                _expHead = ExpHeadService.Attach(ExpHead, _item, "loc");
            };
            Unloaded += (_, _) =>
            {
                ExpHead.TabClicked -= OnExpTab;
                _expHead?.Dispose();
                _expHead = null;
            };
        }

        private void OnExpTab(object? sender, string tab)
            => ExpHeadService.Navigate(this, tab, _item, "PageLocation", _runId);

        /// <summary>底部「下一步 → 执行」：直接进本试验的执行页（样品测试运行）。</summary>
        private void GoRun(object sender, RoutedEventArgs e)
            => AppHost.Current.Nav.Go(this, "PageSampleRun",
                                      "item=" + _item + (string.IsNullOrEmpty(_runId) ? "" : "&run=" + _runId));
    }
}
