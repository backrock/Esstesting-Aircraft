using WpfAppUI.Model;
namespace WpfAppUI.ViewModels.Pages
{
    /// <summary>
    /// 两条自动化流程页共用的页面 VM：两页要显示的东西是同一套（实时值、平均值、
    /// 试验条件、自己的表、日志入口），差异（流程 ID / 表 / 报告口径）由页面自己
    /// 通过 FlowTestPageBase 的抽象成员声明，不塞进这里。
    /// 运行时数据仍然归各自的窄模型，这里只持引用，不转发、不复制状态。
    /// </summary>
    public sealed class FlowPageVm
    {
        public FlowPageVm(LiveValuesViewModel live, AverageViewModel avg, FlowTopViewModel top,
                          ConditionsModel cond, FlowRowsViewModel flows, StatusBarViewModel status)
        {
            Live = live;
            Avg = avg;
            Top = top;
            Cond = cond;
            Flows = flows;
            Status = status;
        }

        public LiveValuesViewModel Live { get; }
        public AverageViewModel Avg { get; }
        /// <summary>本流程自己的顶部五格（水流速率 / 进/出水 / 平均热流速率 / 平均热通量）。</summary>
        public FlowTopViewModel Top { get; }
        public ConditionsModel Cond { get; }
        public FlowRowsViewModel Flows { get; }
        public StatusBarViewModel Status { get; }

        /// <summary>
        /// “读取设备数据”的显示闸门（给就是本页只认自己这条试验；不给就是直接看全局实时值）。
        /// </summary>
        public GatedLiveView? Gated { get; init; }

        /// <summary>
        /// 阶段看板（样品测试页专用，其他页不给就是 null）：页面自己建、自己喂数据。
        /// 只是引用，运行时数据仍归这个窄模型自己管。
        /// </summary>
        public StageBoardViewModel? Stage { get; init; }
    }
}
