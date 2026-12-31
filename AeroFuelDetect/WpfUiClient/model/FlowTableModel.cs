using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace WpfAppUI.Model
{
    /// <summary>
    /// 一条试验流程的输出目标：数据行进哪张表、导出数据表时用什么标题、停止时选哪个报告模板。
    /// 一个流程一个实例（MAIN → 样品表，CAL → 校准表），两个页面各绑各的表；
    /// 运行期不再用“模式变量”在两种行为之间切换：谁在跑，就往谁的实例里写。
    /// </summary>
    public sealed class FlowTableModel
    {
        private readonly ObservableCollection<SampleRowModel> _rows;
        private readonly int _capacity;

        public FlowTableModel(string flowId, string reportMode, string? exportTitle,
                         ObservableCollection<SampleRowModel> rows, int capacity)
        {
            FlowId = flowId;
            ReportMode = reportMode;
            ExportTitle = exportTitle;
            _rows = rows;
            _capacity = capacity;
        }

        /// 流程标识：MAIN / CAL。
        public string FlowId { get; }

        /// 报告模板口径：sample / cal（只给 ReportService 选模板用）。
        public string ReportMode { get; }

        /// 数据表文件名前缀；null 表示用默认（样品测试不加前缀）。
        public string? ExportTitle { get; }

        public ObservableCollection<SampleRowModel> Rows => _rows;

        /// <summary>
        /// 全过程实时数据：从到位那刻起，每个燃烧段每秒一条，**不显示在界面表格上**。
        /// 样品流程按段落 writes 实例的 raw.json（校准流程结束时导一份实时数据 xlsx）。
        /// 报告的分段表、各段均值、报告曲线也从这一份取 —— 只存这一份，出报告时把排在
        /// 样品段之后的回热流段 / 回温度段剔掉，剩下的自然截在样品段最后一行（用户 2026-12-30 口径）。
        /// 界面表格（Rows）只收报告数据段（燃烧满 120 秒之后的行）。
        /// </summary>
        public List<SampleRowModel> RawRows { get; } = new();

        /// <summary>全过程行上限，防止超长流程把内存吃满（5 段 × 5 分钟 ≈ 1500 行，够用）。</summary>
        public const int RawCapacity = 20000;

        /// <summary>
        /// 每秒一条全过程行追加进来时同步抛一次（UI 线程）。试验实例（RunService）挂在 MAIN 这张表上，
        /// 把行按段追加进该次试验的 raw.json；界面看板另走 BridgeService.RowTap，互不占用。
        /// </summary>
        public event System.Action<SampleRowModel>? RawRowAppended;

        /// <summary>追加一行全过程数据（不进界面表格）。</summary>
        public void AppendRaw(SampleRowModel row)
        {
            RawRows.Add(row);
            while (RawRows.Count > RawCapacity) RawRows.RemoveAt(0);
            RawRowAppended?.Invoke(row);
        }

        /// <summary>
        /// 清掉上一轮遗留的全过程行（新开一次试验时调用）。
        /// 这张表跟着流程表走、不随实例重建，原来只追加不清空 —— 连跑两轮后
        /// 报告里就会混进上一轮的行（用户 2026-12-30 反馈：曲线 X 轴重复几遍画断）。
        /// </summary>
        public void ClearRaw()
        {
            RawRows.Clear();
        }

        /// 下一行的序号（表里已有多少行 + 1）。
        public int NextNo => _rows.Count + 1;

        /// <summary>追加一行，只保留最新 capacity 行。</summary>
        public void Append(SampleRowModel row)
        {
            _rows.Add(row);
            while (_rows.Count > _capacity) _rows.RemoveAt(0);
        }
    }
}
