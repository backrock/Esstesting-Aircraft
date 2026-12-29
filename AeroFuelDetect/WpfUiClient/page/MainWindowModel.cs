using WpfAppUI.Model;
namespace WpfAppUI.Pages
{
    /// <summary>
    /// 主窗口自己的 VM：窗口底部状态栏那一排（设备状态 / 回读灯 / 提示 / 用时 / CSV 路径）
    /// 只用到两块——Status 和 Watch。窗口其它东西（顶栏、面包屑、语言、主题、关窗）
    /// 都在各自的控制器里，不经过任何 VM。
    /// </summary>
    public sealed class MainWindowModel
    {
        public MainWindowModel(StatusBarModel status, ModeWatchModel watch)
        {
            Status = status;
            Watch = watch;
        }

        public StatusBarModel Status { get; }
        public ModeWatchModel Watch { get; }
    }
}
