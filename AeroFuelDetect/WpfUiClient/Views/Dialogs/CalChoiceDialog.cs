// =============================================================================
// CalChoiceDialog：热电偶段烧完后的「继续热流校准 / 回原点」二选一
//   由引擎在后台线程触发（Engine.ChoiceRequested），窗口切回 UI 线程弹一次。
//   从 MainWindow 拆出来的原因：它是流程的一个交互节点，不是窗口骨架；
//   放在这里，改流程文案/按钮只改这个文件。窗口只保留“防重入 + 转发结果”。
// =============================================================================
using System.Windows;
using System.Windows.Controls;
using WpfAppUI.Localization;

namespace WpfAppUI.Views.Dialogs
{
    public sealed class CalChoiceDialog : Window
    {
        /// <summary>true = 继续热流校准；false = 现在回原点。</summary>
        public bool ContinueHeat { get; private set; }

        public CalChoiceDialog(Window owner, System.Windows.Media.ImageSource? icon)
        {
            Title = Lang.Translate("热电偶校准完成");
            Owner = owner;
            SizeToContent = SizeToContent.WidthAndHeight;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;
            Icon = icon;

            var panel = new StackPanel { Margin = new Thickness(18) };
            panel.Children.Add(new TextBlock
            {
                Text = Lang.Translate("热电偶段已烧完。\n要继续跑热流校准，还是现在回原点？"),
                Margin = new Thickness(0, 0, 0, 14),
                TextWrapping = TextWrapping.Wrap
            });
            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            var goHeat = new Button
            {
                Content = Lang.Translate("继续热流校准"),
                MinWidth = 130,
                Padding = new Thickness(8, 3, 8, 3),
                Margin = new Thickness(0, 0, 10, 0)
            };
            var goOrigin = new Button
            {
                Content = Lang.Translate("回原点"),
                MinWidth = 90,
                Padding = new Thickness(8, 3, 8, 3)
            };
            goHeat.Click += (_, _) => { ContinueHeat = true; Close(); };
            goOrigin.Click += (_, _) => { ContinueHeat = false; Close(); };
            buttons.Children.Add(goHeat);
            buttons.Children.Add(goOrigin);
            panel.Children.Add(buttons);
            Content = panel;
        }
    }
}
