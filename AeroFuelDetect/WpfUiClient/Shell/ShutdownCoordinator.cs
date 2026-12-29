// =============================================================================
// ShutdownCoordinator：关窗时的“等收尾”模态窗
//   Core_Stop 要等设备线程、采集线程、流程线程和报告子进程收尾（报告最长 300 s），
//   期间弹一个模态小窗：模态窗开着主界面就点不动，比逐个控件 disable 简单也可靠。
//   收尾完成自动关掉模态窗，再由窗口自己 Close。
//
// 两点必须保留（都是踩过的坑）：
//   1. --smoke 是无人值守跑批，不能弹对话框；
//   2. 收尾可能在对话框显示之前就结束 —— 那时先挂 Loaded 再 Close，别 Close 没显示过的窗；
//      关窗动作也不能在当前 OnClosing 调用栈里直接 Close()，要 BeginInvoke 排到消息之后再收一次。
//
// 外观：主题库 Hmi.Themes.DialogFrame（标题行 + 正文 + 底部按钮），无系统边框、无关闭按钮，
//   与 MessageDialog / CalChoiceDialog 同一套骨架，深浅主题自动跟随。
// =============================================================================
using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Hmi.Themes;
using WpfAppUI.Localization;
using WpfAppUI.Services;

namespace WpfAppUI.Shell
{
    public sealed class ShutdownCoordinator
    {
        /// <summary>已经走过一次收尾并允许关窗。</summary>
        public bool Confirmed { get; set; }

        /// <summary>展示“正在关闭”模态窗并把收尾结果回给窗口。</summary>
        public void ShowWaitingWindow(Window owner, BridgeService bridge, Action onFinished)
        {
            // 这个窗只等收尾，不给关闭按钮：关不关只由收尾结果决定。
            var dlg = new DialogFrame(Lang.IsEnglish ? "Closing" : "正在关闭", showCloseButton: false)
            {
                Owner = owner,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
            };

            dlg.Body.Children.Add(dlg.CreateBodyText(Lang.IsEnglish
                ? "Closing: waiting for the device thread, acquisition thread and report finalization…"
                : "正在关闭：等待设备线程、采集线程与报告收尾…"));

            dlg.Body.Children.Add(new ProgressBar
            {
                IsIndeterminate = true,
                Height = 6,
                Margin = new Thickness(0, 6, 0, 2),
            });

            var force = new Button
            {
                Content = Lang.IsEnglish ? "Force exit (the report may be incomplete)" : "强制退出（报告可能不完整）",
                Style = DialogFrame.StyleOf("Button.Default"),
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            force.Click += (_, _) => Environment.Exit(0);
            dlg.Footer.Child = force;

            // 模态窗不给点 X：关不关只由收尾结果决定。
            bool allowClose = false;
            dlg.Closing += (_, ev) => { if (!allowClose) ev.Cancel = true; };

            Task.Run(() => bridge.Stop()).ContinueWith(_ =>
                owner.Dispatcher.BeginInvoke(new Action(() =>
                {
                    // 收尾可能在对话框显示之前就结束：那时候先挂到 Loaded 上，别去 Close 一个没显示过的窗。
                    if (dlg.IsLoaded) { allowClose = true; dlg.Close(); }
                    else { dlg.Loaded += (_, __) => { allowClose = true; dlg.Close(); }; }
                })));

            dlg.ShowDialog();
            onFinished();
        }
    }
}
