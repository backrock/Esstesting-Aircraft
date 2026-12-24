// =============================================================================
// NavListController：左侧扁平菜单的全部逻辑（建行 / 高亮 / 点击）
//
//   2026-12-24 按定型原型重写（原来是 TreeView + 逐级展开）：
//     分组小标题  10.5 号灰、上 12 下 4、左右 16（原型 .nav-grp）
//     条目        32 高、圆角 6、外 1/8、内 0/9，图标 15 宽 + 文字 13 + 右侧角标（原型 .nav-item）
//     悬停        浅灰底（Ui.Nav.Item.Hover.Background）
//     选中        浅蓝底 + 蓝字加粗（Ui.Nav.Item.Selected.Background）
//   菜单数据来自 NavRoutes.Menu()，本类只负责"画出来、点下去"，不写死任何文案。
//   --smoke 会逐页走一遍，控制器的建行逻辑因此不能依赖任何页面状态。
// =============================================================================
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using WpfAppUI.Localization;
using WpfAppUI.Navigation;
using WpfAppUI.Services;

namespace WpfAppUI.Shell
{
    public sealed class NavListController
    {
        /// <summary>一行菜单里可重绘的三块（选中/悬停只改这几处）。</summary>
        private sealed class RowRef
        {
            public Border Row = null!;
            public TextBlock Label = null!;
            public Border? BadgeBox;
            public TextBlock? BadgeText;
        }

        private readonly StackPanel _host;
        private readonly Dictionary<string, RowRef> _rows = new(StringComparer.Ordinal);

        /// <summary>当前高亮着的行（鼠标移出时不再刷回透明）。</summary>
        private Border? _onRow;

        /// <summary>试验列表角标那一格（只有一条带角标的菜单行），Runs 变化时只改这一格。</summary>
        private RowRef? _badgeRow;

        public NavListController(StackPanel host)
        {
            _host = host;
            // 角标跟试验实例走（不再是老的 RYDATA 文件数）：实例一增一减就刷这一格，不整份重建菜单。
            AppHost.Current.Runs.Changed += OnRunsChanged;
        }

        private void OnRunsChanged()
        {
            var app = Application.Current;
            if (app is not null && !app.Dispatcher.CheckAccess()) { app.Dispatcher.BeginInvoke(new Action(RefreshBadge)); return; }
            RefreshBadge();
        }

        /// <summary>角标 = 试验实例数（未开始 / 进行中 / 终态都算）；0 条就不显示，不挂一个没意义的 0。</summary>
        private void RefreshBadge()
        {
            if (_badgeRow is not { BadgeBox: { } box, BadgeText: { } text }) return;
            var n = AppHost.Current.Runs.Items.Count;
            text.Text = n.ToString();
            box.Visibility = n > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>按当前语言重建整份菜单（切语言时由 ChromeController.Update 调）。</summary>
        public void Rebuild()
        {
            _host.Children.Clear();
            _rows.Clear();
            _onRow = null;
            _badgeRow = null;

            string lastGrp = "";
            var runCount = CountRuns();
            foreach (var (grp, item) in AppHost.Current.Nav.Menu())
            {
                if (!string.IsNullOrEmpty(grp) && !string.Equals(grp, lastGrp, StringComparison.Ordinal))
                    _host.Children.Add(BuildHeader(Lang.Key(grp)));
                lastGrp = grp;
                _host.Children.Add(BuildRow(item, runCount));
            }

            SyncSelection();
        }

        /// <summary>按当前页高亮对应条目（不动导航，只改颜色与粗细）。</summary>
        public void SyncSelection()
        {
            var highlight = HighlightKey(AppHost.Current.Nav.CurrentView);
            _onRow = null;
            foreach (var (key, rowRef) in _rows)
            {
                var on = string.Equals(key, highlight, StringComparison.Ordinal);
                if (on) _onRow = rowRef.Row;
                Paint(rowRef, on);
            }
        }

        /// <summary>
        /// 试验流程三页（信息 / 定位 / 运行）不在菜单里，点它们时高亮挂在「试验列表」上，
        /// 与原型 tests 在 exp/* 路由下保持选中的做法一致。
        /// </summary>
        private static string HighlightKey(string view) => view switch
        {
            "PageBasicInfo" or "PageLocation" or "PageSampleRun" => "PageRunList",
            _ => view
        };

        // ---------------- 建行 ----------------

        private static TextBlock BuildHeader(string text)
        {
            var header = new TextBlock
            {
                Text = text,
                FontSize = 10.5,
                Margin = new Thickness(16, 12, 16, 4),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            header.SetResourceReference(TextBlock.ForegroundProperty, "Gray.Text.Brush");
            return header;
        }

        private Border BuildRow(NavMenuItem item, int runCount)
        {
            var icon = new TextBlock
            {
                Text = item.Icon,
                FontSize = 13,
                Width = 15,
                TextAlignment = TextAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            icon.SetResourceReference(TextBlock.ForegroundProperty, "Gray.Text.Brush");

            var label = new TextBlock
            {
                Text = item.Label,
                FontSize = 13,
                Margin = new Thickness(9, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "Gray.Text.Brush");

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(15) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(icon, 0);
            Grid.SetColumn(label, 1);
            grid.Children.Add(icon);
            grid.Children.Add(label);

            RowRef rowRef = new() { Label = label };

            // 右侧数字角标（原型 .badge）：试验列表显示已落盘的试验数据文件数
            if (item.BadgeCount)
            {
                var badgeText = new TextBlock
                {
                    Text = runCount.ToString(),
                    FontSize = 10,
                    VerticalAlignment = VerticalAlignment.Center
                };
                badgeText.SetResourceReference(TextBlock.ForegroundProperty, "Gray.Text.Brush");

                var badgeBox = new Border
                {
                    Padding = new Thickness(5, 1, 5, 1),
                    CornerRadius = new CornerRadius(8),
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = badgeText
                };
                badgeBox.SetResourceReference(Border.BackgroundProperty, "Panel.Background.Brush");
                Grid.SetColumn(badgeBox, 2);
                grid.Children.Add(badgeBox);

                rowRef.BadgeBox = badgeBox;
                rowRef.BadgeText = badgeText;
                badgeBox.Visibility = runCount > 0 ? Visibility.Visible : Visibility.Collapsed;
                _badgeRow = rowRef;
            }

            var row = new Border
            {
                Height = 32,
                CornerRadius = new CornerRadius(6),
                Margin = new Thickness(8, 1, 8, 1),
                Padding = new Thickness(9, 0, 9, 0),
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                Child = grid,
                ToolTip = string.IsNullOrEmpty(item.View) && string.IsNullOrEmpty(item.Action)
                    ? Lang.Pick("该页还没改造好（后续批次接入）", "This page is not built yet (later batch)")
                    : item.Label
            };

            rowRef.Row = row;

            row.MouseEnter += (_, _) =>
            {
                if (ReferenceEquals(row, _onRow)) return;
                row.SetResourceReference(Border.BackgroundProperty, "Ui.Nav.Item.Hover.Background");
            };
            row.MouseLeave += (_, _) =>
            {
                if (ReferenceEquals(row, _onRow)) return;   // 选中行保持浅蓝底
                row.Background = Brushes.Transparent;
            };
            row.MouseLeftButtonUp += (_, _) => Activate(item);

            if (!string.IsNullOrEmpty(item.View))
                _rows[item.View] = rowRef;

            return row;
        }

        private static void Paint(RowRef rowRef, bool on)
        {
            if (on)
            {
                rowRef.Row.SetResourceReference(Border.BackgroundProperty, "Ui.Nav.Item.Selected.Background");
                rowRef.Label.SetResourceReference(TextBlock.ForegroundProperty, "Primary.Accent.Brush");
                rowRef.Label.FontWeight = FontWeights.SemiBold;
                if (rowRef.BadgeBox is not null)
                {
                    rowRef.BadgeBox.SetResourceReference(Border.BackgroundProperty, "Primary.Accent.Brush");
                    rowRef.BadgeText?.SetResourceReference(TextBlock.ForegroundProperty, "OnAccent.Text.Brush");
                }
                return;
            }

            rowRef.Row.Background = Brushes.Transparent;
            rowRef.Label.SetResourceReference(TextBlock.ForegroundProperty, "Gray.Text.Brush");
            rowRef.Label.FontWeight = FontWeights.Normal;
            if (rowRef.BadgeBox is not null)
            {
                rowRef.BadgeBox.SetResourceReference(Border.BackgroundProperty, "Panel.Background.Brush");
                rowRef.BadgeText?.SetResourceReference(TextBlock.ForegroundProperty, "Gray.Text.Brush");
            }
        }

        // ---------------- 点击 ----------------

        private static void Activate(NavMenuItem item)
        {
            if (!item.Enabled)
            {
                AppHost.Current.Nav.Host?.ShowMessage(
                    Lang.Pick("旧工程里此入口无内容", "No content at this entry in the legacy project"));
                return;
            }

            if (!string.IsNullOrEmpty(item.View))
            {
                AppHost.Current.Nav.Go(null, item.View, item.Query);
                return;
            }

            // 报告：不建宿主页，直接打开检测报告目录（与页内「查看报告」同一口径）
            if (string.Equals(item.Action, "openReports", StringComparison.Ordinal))
            {
                var ok = ReportService.OpenFolder(ReportService.ReportDir, out var detail);
                AppHost.Current.Status.AppendLog(ok ? "已打开检测报告目录：" + detail : "打开检测报告目录失败：" + detail);
                if (!ok) AppHost.Current.Nav.Host?.ShowMessage("打开检测报告目录失败：" + detail);
                return;
            }

            // 设置页还没改造：不装死，明确说一句
            AppHost.Current.Nav.Host?.ShowMessage(Lang.Pick(
                "设置页还没改造好（语言 / 主题暂在「通讯诊断」页）。",
                "Settings page is not built yet (language / theme live on the Diagnostics page)."));
        }

        /// <summary>试验列表角标：试验实例数（RunStore.Items，内存真源）。老的 RYDATA 文件数口径已废弃。</summary>
        private static int CountRuns()
        {
            try { return AppHost.Current.Runs.Items.Count; }
            catch { return 0; }
        }
    }
}
