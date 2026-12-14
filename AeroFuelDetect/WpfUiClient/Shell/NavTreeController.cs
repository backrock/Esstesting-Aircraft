// =============================================================================
// NavTreeController：左侧导航树的全部逻辑（建树 / 高亮 / 展开 / 选中回调）
//   从 MainWindow 拆出来的原因：它只碰 TreeView 一个控件和 Nav 一份数据，
//   窗口做别的改动（换主题、改关闭流程）时完全不用管这里。
//   选中回调只做一件事：交给 Nav.Go；页面怎么建、缓存、销毁都归 Nav。
// =============================================================================
using System.Windows.Controls;
using WpfAppUI.Localization;
using WpfAppUI.Navigation;

namespace WpfAppUI.Shell
{
    public sealed class NavTreeController
    {
        private readonly TreeView _tree;
        private bool _syncing;

        public NavTreeController(TreeView tree) => _tree = tree;

        public void Rebuild()
        {
            _syncing = true;
            _tree.Items.Clear();
            foreach (var node in AppHost.Current.Nav.Tree())
            {
                _tree.Items.Add(BuildItem(node));
            }
            _syncing = false;
        }

        /// <summary>按当前页高亮对应节点（不动导航，只改选中态）。</summary>
        public void SyncSelection()
        {
            _syncing = true;
            try
            {
                var match = FindNode(_tree, AppHost.Current.Nav.CurrentView, AppHost.Current.Nav.CurrentQuery);
                if (match != null)
                {
                    match.IsSelected = true;
                    ExpandParents(match);
                }
            }
            finally
            {
                _syncing = false;
            }
        }

        /// <summary>TreeView.SelectedItemChanged 的转发；程序性选中不触发导航。</summary>
        public void OnSelected(object? newValue)
        {
            if (_syncing) return;
            if (newValue is not TreeViewItem item || item.Tag is not NavNode node) return;
            if (string.IsNullOrEmpty(node.View)) return;
            AppHost.Current.Nav.Go(null, node.View, node.Query);
        }

        private static TreeViewItem BuildItem(NavNode node)
        {
            var item = new TreeViewItem
            {
                Header = node.Label,
                Tag = node,
                IsExpanded = node.Children.Count > 0,
                IsEnabled = node.Enabled,
                Margin = new System.Windows.Thickness(0, 1, 0, 1)
            };
            if (!node.Enabled)
                item.ToolTip = Lang.Pick("旧工程里此入口无内容", "No content at this entry in the legacy project");
            foreach (var child in node.Children)
            {
                item.Items.Add(BuildItem(child));
            }
            return item;
        }

        private static TreeViewItem? FindNode(ItemsControl parent, string view, string query)
        {
            foreach (var obj in parent.Items)
            {
                if (obj is not TreeViewItem item) continue;
                if (item.Tag is NavNode node && node.View == view && node.Query == query) return item;
                var hit = FindNode(item, view, query);
                if (hit != null) return hit;
            }
            return null;
        }

        private void ExpandParents(TreeViewItem item)
        {
            var parent = ItemsControl.ItemsControlFromItemContainer(item) as TreeViewItem;
            while (parent != null)
            {
                parent.IsExpanded = true;
                parent = ItemsControl.ItemsControlFromItemContainer(parent) as TreeViewItem;
            }
        }
    }
}
