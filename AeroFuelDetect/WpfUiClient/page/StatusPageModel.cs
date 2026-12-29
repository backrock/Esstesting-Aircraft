using WpfAppUI.Model;
namespace WpfAppUI.Pages
{
    /// <summary>
    /// 设备状态页自己的 VM：只引用它要显示的两块——实时值和状态栏。
    /// 页面由 Nav 缓存，切页不重建；页面的私有状态以后加在这里也不会串到别的页。
    /// </summary>
    public sealed class StatusPageModel
    {
        public StatusPageModel(LiveValuesModel live, StatusBarModel status)
        {
            Live = live;
            Status = status;
        }

        public LiveValuesModel Live { get; }
        public StatusBarModel Status { get; }
    }
}
