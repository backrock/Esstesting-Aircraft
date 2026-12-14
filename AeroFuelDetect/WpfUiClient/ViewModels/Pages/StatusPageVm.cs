namespace WpfAppUI.ViewModels.Pages
{
    /// <summary>
    /// 设备状态页自己的 VM：只引用它要显示的两块——实时值和状态栏。
    /// 页面由 Nav 缓存，切页不重建；页面的私有状态以后加在这里也不会串到别的页。
    /// </summary>
    public sealed class StatusPageVm
    {
        public StatusPageVm(LiveValuesViewModel live, StatusBarViewModel status)
        {
            Live = live;
            Status = status;
        }

        public LiveValuesViewModel Live { get; }
        public StatusBarViewModel Status { get; }
    }
}
