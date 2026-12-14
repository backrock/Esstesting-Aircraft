// =============================================================================
// FlowRowsViewModel：两条流程各自的数据表与输出目标
//   SampleRows / CalRows —— 两条流程各一份 17 列表（旧 Form1D 表格）
//   SampleFlow / CalFlow  —— 每条流程一个显式输出目标（表 + 报告模板 + 导出标题），
//                            运行期不切“模式变量”，由启动的那条流程决定；
//   ActiveRows            —— 只给界面用：当前在看哪一页；不改记录/报告口径。
// =============================================================================
using System;
using System.Collections.ObjectModel;
using WpfAppUI.Services;

namespace WpfAppUI.ViewModels
{
    public sealed class FlowRowsViewModel : NotifyVm
    {
        public const int RowCapacity = 2000;

        // 17 column real-time table, appended per acquisition sample while a test runs.
        // 两条流程各一份表，两个页面各绑各的：MAIN → SampleRows，CAL → CalRows。
        public ObservableCollection<SampleRow> SampleRows { get; } = new();
        // 校准测试（热电偶 + 热流合并成一页一条流程）：两段共用这一份表，中间插分隔行。
        public ObservableCollection<SampleRow> CalRows { get; } = new();
        public ObservableCollection<SampleRow> Rows => SampleRows;

        private ObservableCollection<SampleRow> _activeRows = null!;
        public ObservableCollection<SampleRow> ActiveRows => _activeRows ??= SampleRows;

        public FlowTable SampleFlow { get; }
        public FlowTable CalFlow { get; }

        public FlowRowsViewModel()
        {
            SampleFlow = new FlowTable("MAIN", "sample", null, SampleRows, RowCapacity);
            CalFlow = new FlowTable("CAL", "cal", "校准测试", CalRows, RowCapacity);
        }

        /// 按流程标识取输出目标；身份解析只在这里做一次，给 TestFlowEngine.Start 用。
        public FlowTable TableFor(string flowId) =>
            string.Equals(flowId, "CAL", StringComparison.OrdinalIgnoreCase) ? CalFlow : SampleFlow;

        // 点「开始试验」且到位后才开始记数据行；任何停止路径只允许出一次报告。
        public bool ReportArmed { get; set; }

        /// <summary>切页只切“正在看哪一页”，不改记录/报告口径（口径由启动的流程决定）。</summary>
        public void SetActiveRows(string mode)
        {
            _activeRows = mode switch
            {
                "cal" => CalRows,
                _ => SampleRows
            };
            OnPropertyChanged(nameof(ActiveRows));
            // 平均值的显示不随切页重算：数值由 CoreBridge 的段累加器推，切页只是换表格。
        }
    }
}
