namespace WpfAppUI.ViewModels
{
    /// <summary>
    /// 曲线页自己的 VM：页面级选择（通道、数据源、Y 轴自适应、小看板高度、
    /// 历史文件）都存在这里，页面实例由 Nav 缓存，切页沿用同一份状态；不用 static 字段。
    /// 运行时数据只引用它真正要的两块：Live（三条曲线顶部读数）与 Trend（采集点缓冲），
    /// XAML 写 Live.xxx / Trend.xxx，不再绑任何“外壳 VM”。
    /// </summary>
    public sealed class TrendPageViewModel
    {
        public TrendPageViewModel(LiveValuesViewModel live, TrendFeedViewModel trend)
        {
            Live = live;
            Trend = trend;
        }

        /// <summary>实时值（压力/温度/流量文字）。</summary>
        public LiveValuesViewModel Live { get; }

        /// <summary>曲线内存缓冲与数据源文字。</summary>
        public TrendFeedViewModel Trend { get; }

        public int Channel;                 // 0 压力 / 1 温度 / 2 流量 / 3 全部
        public bool LiveMode = true;        // 默认实时采集；历史文件必须由操作员手动选
        public bool UserPick;               // 操作员亲手点过数据源
        public bool Auto = true;            // Y 轴自适应
        public bool Mini;                   // 小看板开合
        public double MiniHeight = 130.0;   // 小看板每块曲线的高度（拖拽手柄改）
        public string SelectedHistoryPath = "";
    }
}
