// =============================================================================
// ConfirmDialog：两键确认框（继续 / 取消）
//   为什么不用 Hmi.Themes.MessageDialog：它只有一个“确定”键，只能通知用户，
//   没法让用户拍板。“开始试验前没有下发坐标”这种事要先问一句“还继续吗”，
//   用户点“取消”就不启动流程，点“继续”才照常走。
//   骨架与 ShutdownCoordinator 完全一致（DialogFrame：标题行 + 正文 + 底部按钮），
//   深浅主题自动跟随，不另起一套自绘窗口。
// =============================================================================
using System.Windows;
using System.Windows.Controls;
using Hmi.Themes;

namespace WpfAppUI.Shell
{
    public static class ConfirmDialog
    {
        /// <summary>
        /// 模态两键确认：点“继续”返回 true；点“取消”或直接关窗返回 false。
        /// </summary>
        public static bool Ask(Window owner, string title, string text, string continueText, string cancelText)
        {
            var dialogFrame = new DialogFrame(title, showCloseButton: true)
            {
                Owner = owner,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
            };

            dialogFrame.Body.Children.Add(dialogFrame.CreateBodyText(text));

            // 底部两个键：左边“取消”（关窗即 false），右边“继续”（置 true 再关窗）。
            var buttonRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            var cancelButton = new Button
            {
                Content = cancelText,
                Style = DialogFrame.StyleOf("Button.Default"),
                Margin = new Thickness(0, 0, 8, 0),
            };
            var continueButton = new Button
            {
                Content = continueText,
                Style = DialogFrame.StyleOf("Button.Default"),
            };

            // 只有点“继续”这一个入口会把标记置 true，关窗 / 取消都用默认的 false。
            bool continueConfirmed = false;
            cancelButton.Click += (_, _) => dialogFrame.Close();
            continueButton.Click += (_, _) => { continueConfirmed = true; dialogFrame.Close(); };

            buttonRow.Children.Add(cancelButton);
            buttonRow.Children.Add(continueButton);
            dialogFrame.Footer.Child = buttonRow;

            dialogFrame.ShowDialog();
            return continueConfirmed;
        }
    }
}
