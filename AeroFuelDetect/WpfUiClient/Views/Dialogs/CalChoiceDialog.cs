// =============================================================================
// CalChoiceDialog：热电偶段烧完后的「继续热流校准 / 回原点」二选一
//   由引擎在后台线程触发（Engine.ChoiceRequested），窗口切回 UI 线程弹一次。
//   从 MainWindow 拆出来的原因：它是流程的一个交互节点，不是窗口骨架；
//   放在这里，改流程文案/按钮只改这个文件。窗口只保留“防重入 + 转发结果”。
//   外观沿用主题库的 Hmi.Themes.DialogFrame（标题行 + 正文 + 底部按钮），
//   和 MessageDialog / 关闭等待窗是同一套骨架，深浅主题自动跟随。
// =============================================================================
using System.Windows;
using System.Windows.Controls;
using Hmi.Themes;
using WpfAppUI.Localization;

namespace WpfAppUI.Views.Dialogs
{
    public sealed class CalChoiceDialog : DialogFrame
    {
        /// <summary>true = 继续热流校准；false = 现在回原点。</summary>
        public bool ContinueHeat { get; private set; }

        public CalChoiceDialog(Window owner, System.Windows.Media.ImageSource? icon)
            : base(Lang.Translate("热电偶校准完成"))
        {
            Owner = owner;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Icon = icon;

            Body.Children.Add(CreateBodyText(
                Lang.Translate("热电偶段已烧完。\n要继续跑热流校准，还是现在回原点？")));

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
            };

            var goOrigin = new Button
            {
                Content = Lang.Translate("回原点"),
                Style = StyleOf("Button.Default"),
                MinWidth = 90,
                Margin = new Thickness(0, 0, 10, 0),
            };
            var goHeat = new Button
            {
                Content = Lang.Translate("继续热流校准"),
                Style = StyleOf("Button.Accent"),
                MinWidth = 130,
                IsDefault = true,
            };

            goHeat.Click += (_, _) => { ContinueHeat = true; Close(); };
            goOrigin.Click += (_, _) => { ContinueHeat = false; Close(); };

            buttons.Children.Add(goOrigin);
            buttons.Children.Add(goHeat);
            Footer.Child = buttons;
        }
    }
}
