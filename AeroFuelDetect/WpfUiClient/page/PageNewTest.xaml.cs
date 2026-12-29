// =============================================================================
// PageNewTest：新建试验（原型 new）
//   这里选的是**样品名称**（动力软管组件 / 动力火焰穿透 / 航空座椅垫 / 镁合金座椅 / 货舱衬垫 / 隔音隔热抗烧穿），
//   选完下一步在 RunService 里建一条试验实例（未开始草稿），带 runId 进信息页。
//   热电偶校准、热流校准是左侧菜单的独立入口，不在这页建（校准不是试验）。
//
// 两个守卫（用户 2026-12-24 口径）：
//   1) 有试验正在运行 → 「下一步」置灰 + 一行提示，不允许新建（只能回运行页）；
//   2) 已存在一条未开始的草稿 → 三选：存档 / 丢弃（=覆盖，删旧 run 目录，二次确认）/ 取消。
// =============================================================================
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Hmi.Themes;
using WpfAppUI.Localization;
using WpfAppUI.Services;

using WpfAppUI.Model;
namespace WpfAppUI.Pages
{
    public partial class PageNewTest : Page
    {
        private const string DefaultItem = "hose2";
        private string _sample = "动力软管组件";

        public PageNewTest()
        {
            InitializeComponent();
            Loaded += (_, _) => { Sync(); SyncGuard(); };
            Unloaded += (_, _) => { };
        }

        private void OnPick(object s, RoutedEventArgs e)
        {
            // IsChecked="True" 写在 XAML 上，构造期间就会触发一次：那时按钮还没建出来，先判空。
            if (s is FrameworkElement el && el.Tag is string tag && !string.IsNullOrWhiteSpace(tag)) _sample = tag;
            Sync();
        }

        private void Sync()
        {
            if (NextBtn is null) return;
            NextBtn.Content = T("下一步 → 基本信息", "Next → Basic info");
        }

        /// <summary>守卫 1：有试验在跑就不让新建（按钮置灰 + 提示）。</summary>
        private void SyncGuard()
        {
            if (NextBtn is null || GuardHint is null) return;
            var running = AppHost.Current.Runs.Running;
            var busy = running is not null;
            NextBtn.IsEnabled = !busy;
            GuardHint.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            GuardHint.Text = busy
                ? T($"当前有试验正在运行（{running!.RunId}），不能新建。结束或停止后再来。",
                    $"A run is in progress ({running!.RunId}); finish it before creating a new one.")
                : "";
        }

        private void GoNext(object s, RoutedEventArgs e)
        {
            var runs = AppHost.Current.Runs;

            // 守卫 1（按钮已置灰，这里再挡一次，防键盘触发）
            var running = runs.Running;
            if (running is not null)
            {
                SyncGuard();
                AppHost.Current.Nav.Toast(T("当前有试验正在运行，不能新建。", "A run is in progress; cannot create a new one."));
                return;
            }

            // 守卫 2：已有一条未开始的草稿 → 存档 / 丢弃（覆盖）/ 取消
            var draft = runs.Draft;
            if (draft is not null)
            {
                var choice = AskDraftConflict(draft);
                if (choice == 0) return;                    // 取消
                if (choice == 1) runs.SaveInfo(draft);      // 存档：留着，状态仍是未开始（和信息页「存档」同一条路径）
                else if (choice == 2)
                {
                    if (!ConfirmDiscard(draft)) return;     // 覆盖 = 删旧目录，二次确认
                    if (!runs.Discard(draft)) return;
                }
            }

            // 样品名称跟着试验走：先写进基本信息，信息页打开就是这个名字（用户口径：样品测试都带样品名称）。
            AppHost.Current.BasicInfo.SampleName = _sample;
            var run = runs.CreateDraft(_sample);
            AppHost.Current.Nav.Go(this, "PageBasicInfo", "item=" + DefaultItem + "&run=" + run.RunId);
        }

        private void Cancel(object s, RoutedEventArgs e)
            => AppHost.Current.Nav.Go(this, "PageRunList");

        // ==================== 两个模态窗（走主题 DialogFrame） ====================

        /// <summary>草稿冲突三选：返回 0 = 取消，1 = 存档，2 = 丢弃（覆盖）。</summary>
        private int AskDraftConflict(TestRunModel draft)
        {
            var owner = Window.GetWindow(this);
            var dlg = new DialogFrame(T("新建试验", "New test")) { Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            dlg.Body.Children.Add(dlg.CreateBodyText(T(
                $"已有一条未开始的试验 {draft.RunId}（样品：{(string.IsNullOrWhiteSpace(draft.Sample) ? "未填" : draft.Sample)}）。\n" +
                "存档 = 留着这条记录（状态仍是未开始）；丢弃 = 删掉它再新建（覆盖）；取消 = 什么都不做。",
                $"There is an unstarted run {draft.RunId} (sample: {(string.IsNullOrWhiteSpace(draft.Sample) ? "none" : draft.Sample)}).\n" +
                "Archive keeps it (still Not started); Discard deletes it and overwrites; Cancel does nothing.")));

            var choice = 0;
            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            row.Children.Add(DialogButton(T("存档", "Archive"), "UiBtnPrimary", () => { choice = 1; dlg.Close(); }));
            row.Children.Add(DialogButton(T("丢弃（覆盖）", "Discard (overwrite)"), "UiBtnGhost", () => { choice = 2; dlg.Close(); }));
            row.Children.Add(DialogButton(T("取消", "Cancel"), "UiBtnGhost", () => { choice = 0; dlg.Close(); }));
            dlg.Footer.Child = row;

            dlg.ShowDialog();
            return choice;
        }

        /// <summary>覆盖的二次确认：真删目录前再问一次。</summary>
        private bool ConfirmDiscard(TestRunModel draft)
        {
            var owner = Window.GetWindow(this);
            var dlg = new DialogFrame(T("确认丢弃", "Confirm discard")) { Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            dlg.Body.Children.Add(dlg.CreateBodyText(T(
                $"丢弃后这条未开始的试验 {draft.RunId} 记录会被删除（runs\\{draft.RunId} 目录一起删），无法恢复。",
                $"Discarding removes the unstarted run {draft.RunId} (directory runs\\{draft.RunId} deleted); this cannot be undone.")));

            var ok = false;
            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            row.Children.Add(DialogButton(T("确认删除", "Delete"), "UiBtnDanger", () => { ok = true; dlg.Close(); }));
            row.Children.Add(DialogButton(T("取消", "Cancel"), "UiBtnGhost", () => { ok = false; dlg.Close(); }));
            dlg.Footer.Child = row;

            dlg.ShowDialog();
            return ok;
        }

        private Button DialogButton(string text, string styleKey, System.Action click)
        {
            var btn = new Button
            {
                Content = text,
                MinWidth = 88,
                Height = 28,                                        // 与主按钮同高
                Margin = new Thickness(8, 0, 0, 0),
                // 竖向内边距不能留 5：UiBtnGhost 只有 24 高，加 10 的竖直内边距后内容区只剩 14，
                // 12.5 号字放不下，字头字尾会被按钮框裁掉（现场看着就是“按钮遮挡文字”）。
                Padding = new Thickness(14, 0, 14, 0),
                Style = TryFindResource(styleKey) as Style
            };
            btn.Click += (_, _) => click();
            return btn;
        }

        private static string T(string zh, string en) => Lang.IsEnglish ? en : zh;
    }
}
