// =============================================================================
// FlowRowsModel：三条流程各自的数据表与输出目标
//   SampleRows / TempRows / HeatRows —— 样品测试 / 热电偶校准 / 热流校准各一份表
//   SampleFlow / TempFlow / HeatFlow  —— 每条流程一个显式输出目标（表 + 报告口径 + 导出标题），
//                                       运行期不切“模式变量”，由启动的那条流程决定；
//   ActiveRows                        —— 只给界面用：当前在看哪一页；不改记录/报告口径。
// 2026-12-18：原来“热电偶 + 热流”合并的 CAL 表拆成 TEMP（热电偶）与 HEAT（热流）两张。
// =============================================================================
using System;
using System.Collections.ObjectModel;
using WpfAppUI.Services;

using WpfAppUI.Model;
namespace WpfAppUI.Model
{
    public sealed class FlowRowsModel : NotifyModel
    {
        public const int RowCapacity = 2000;

        // 17 column real-time table, appended per acquisition sample while a test runs.
        // 三条流程各一份表，三个页面各绑各的：MAIN → SampleRows，TEMP → TempRows，HEAT → HeatRows。
        public ObservableCollection<SampleRowModel> SampleRows { get; } = new();
        public ObservableCollection<SampleRowModel> TempRows { get; } = new();
        public ObservableCollection<SampleRowModel> HeatRows { get; } = new();
        public ObservableCollection<SampleRowModel> Rows => SampleRows;

        private ObservableCollection<SampleRowModel> _activeRows = null!;
        public ObservableCollection<SampleRowModel> ActiveRows => _activeRows ??= SampleRows;

        public FlowTableModel SampleFlow { get; }
        public FlowTableModel TempFlow { get; }
        public FlowTableModel HeatFlow { get; }

        public FlowRowsModel()
        {
            SampleFlow = new FlowTableModel("MAIN", "sample", null, SampleRows, RowCapacity);
            // TEMP：热电偶简表 + 套模板出检测报告（只填热电偶段均值）。
            TempFlow = new FlowTableModel("TEMP", "cal", "热电偶校准", TempRows, RowCapacity);
            // HEAT：热流简表 + 独立的“热流校准报告”（无热电偶列、进口/出口水温两条曲线）。
            HeatFlow = new FlowTableModel("HEAT", "heatreport", "热流校准", HeatRows, RowCapacity);
        }

        /// 按流程标识取输出目标；身份解析只在这里做一次，给 FlowEngineService.Start 用。
        public FlowTableModel TableFor(string flowId) => flowId?.ToUpperInvariant() switch
        {
            "TEMP" => TempFlow,
            "HEAT" => HeatFlow,
            _ => SampleFlow
        };

        // 点「开始试验」且到位后才开始记数据行；任何停止路径只允许出一次报告。
        public bool ReportArmed { get; set; }

        /// <summary>切页只切“正在看哪一页”，不改记录/报告口径（口径由启动的流程决定）。</summary>
        public void SetActiveRows(string mode)
        {
            _activeRows = mode switch
            {
                "temp" => TempRows,
                "heat" => HeatRows,
                _ => SampleRows
            };
            OnPropertyChanged(nameof(ActiveRows));
            // 平均值的显示不随切页重算：数值由 BridgeService 的段累加器推，切页只是换表格。
        }
    }
}
