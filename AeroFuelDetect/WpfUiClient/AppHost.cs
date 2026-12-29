// =============================================================================
// AppHost：进程内唯一的服务容器（不是“状态大杂烩”，只是装配点）
//
// 以前这些服务都是 static 工具类（CoreApi 的调用队列/命令槽、UiLogFile 的常开句柄、
// TrendCsvStore 的按天游标、ReportAutoSaver 的防重入标志、ThemeHelper、Nav 的当前页、
// TestFlowEngine 的单例），状态挂在进程上，谁都能改、谁也不知道谁改的。
// 现在统一收进这一份实例：可变状态全部是实例字段，进程里只有一份。
//
// 运行时数据按“谁写谁读”拆成八个窄模型，各自一份、各自发通知，互相不转发：
//   Live   —— 实时值（只读显示），写的人只有 CoreBridge
//   Avg    —— 120 s 平均值 / 秒平均
//   Pos    —— ini 环境值、定位坐标、基本信息表
//   Cond   —— 试验条件、时长、边界条件、曲线轴范围
//   Flows  —— 两条流程各自的表与输出目标
//   Status —— 状态栏、回读灯、界面日志、用时/倒计时
//   Watch  —— 模式字回读跟踪
//   Trend  —— 曲线数据源与内存缓冲
// 服务按需取用（构造注入），页面在自己的 VM 里只引用自己用到的那几个。
//
// 取用方式：AppHost.Current —— 只是个"取当前实例"的无状态访问器（等价于
// Application.Current 的用法），不保存任何状态。
// =============================================================================
using WpfAppUI.Interop;
using WpfAppUI.Navigation;
using WpfAppUI.Services;
using WpfAppUI.ViewModels;

using WpfAppUI.Model;
namespace WpfAppUI
{
    public sealed class AppHost
    {
        public static AppHost Current => ((App)System.Windows.Application.Current).Host;

        /// <summary>原生 DLL 调用入口：调用队列 + 命令槽（原来都是 CoreApi 的静态字段）。</summary>
        public CoreApi Core { get; }

        /// <summary>按钮命令包装，持有上面那份 CoreApi 的命令槽。</summary>
        public UiCommandRunner Ui { get; }

        /// <summary>界面日志落盘（常开句柄、按天滚动）。</summary>
        public UiLogFile Log { get; }

        /// <summary>曲线 CSV 追加与历史读取。</summary>
        public TrendCsvStore Curves { get; }

        /// <summary>试验结束自动导出，防重入标志在实例里。</summary>
        public ReportAutoSaver Saver { get; }

        /// <summary>试验实例（TestRun）存储与索引：run.json + raw.json（按段分块），列表/工作台的数据源。</summary>
        public RunStore Runs { get; }

        /// <summary>主题切换，当前主题名在实例里。</summary>
        public ThemeHelper Theme { get; }

        /// <summary>试验流程引擎（唯一一份编排器，不再有 TestFlowEngine.Instance）。</summary>
        public TestFlowEngine Engine { get; }

        /// <summary>导航状态：当前页/查询串/宿主窗口（页面在 Frame 里保活，不靠静态保存）。</summary>
        public Nav Nav { get; }

        // ---------------- 运行时数据：八个窄模型 ----------------
        public LiveValuesViewModel Live { get; }
        // 三条流程的数据完全独立：平均值与顶部读数各一份，互不影响、互不清除。
        public AverageViewModel AvgMain { get; }
        public AverageViewModel AvgTemp { get; }
        public AverageViewModel AvgHeat { get; }
        public FlowTopViewModel TopMain { get; }
        public FlowTopViewModel TopTemp { get; }
        public FlowTopViewModel TopHeat { get; }
        // 定位：手填坐标、实时位置回显、目标位置回填（原 EnvironmentViewModel，2026-12-29 改名）
        public PositioningViewModel Pos { get; }
        /// <summary>基本信息页（旧 Form1B）那十一项的唯一对象：页面直接绑它，报告也读它。</summary>
        public BasicInfo BasicInfo { get; }
        public ConditionsModel Cond { get; }
        public FlowRowsViewModel Flows { get; }
        public StatusBarViewModel Status { get; }
        public ModeWatchViewModel Watch { get; }
        public TrendFeedViewModel Trend { get; }

        /// <summary>取数桥：快照、段累加器、采集状态都在它里面（依赖上面那些模型，自己不存数据）。</summary>
        public CoreBridge Bridge { get; }

        public AppHost()
        {
            Core = new CoreApi();
            Log = new UiLogFile();
            Curves = new TrendCsvStore();
            Theme = new ThemeHelper();
            Nav = new Nav();

            Live = new LiveValuesViewModel();
            Pos = new PositioningViewModel();
            // 基本信息页的初始值：日期取今天、防火时间默认 300 秒（旧 Form1B 的默认口径）。
            BasicInfo = new BasicInfo
            {
                TestDate = System.DateTime.Now.ToString("yyyy-MM-dd"),
                FireSeconds = "300"
            };
            Cond = new ConditionsModel(Live);
            Status = new StatusBarViewModel(Cond);
            AvgMain = new AverageViewModel(Live, () => Bridge!.ResetAvgAccumulators("MAIN"), s => Status.AppendLog(s));
            AvgTemp = new AverageViewModel(Live, () => Bridge!.ResetAvgAccumulators("TEMP"), s => Status.AppendLog(s));
            AvgHeat = new AverageViewModel(Live, () => Bridge!.ResetAvgAccumulators("HEAT"), s => Status.AppendLog(s));
            TopMain = new FlowTopViewModel();
            TopTemp = new FlowTopViewModel();
            TopHeat = new FlowTopViewModel();
            Flows = new FlowRowsViewModel();
            Watch = new ModeWatchViewModel(Status);
            Trend = new TrendFeedViewModel();

            Ui = new UiCommandRunner(Core);
            Bridge = new CoreBridge(Core, Live, AvgMain, AvgTemp, AvgHeat, TopMain, TopTemp, TopHeat,
                                    Pos, BasicInfo, Cond, Flows, Status, Watch, Trend);
            Engine = new TestFlowEngine(Core, Bridge, Cond, Flows, Status, Watch);
            Saver = new ReportAutoSaver(Live, AvgMain, AvgTemp, AvgHeat, Pos, BasicInfo, Cond, Flows, Status, Trend);

            // 试验实例存储：冷启动扫一次恢复历史；之后运行期全靠程序内调用 + Changed 事件。
            // 引擎启动成功只认 MAIN（样品测试）建/转实例，校准两条流程不建实例。
            Runs = new RunStore(Flows, Pos, BasicInfo, Cond, Status);
            Runs.Load();
            Engine.FlowStarted += id => Runs.BeginIfSample(id);
        }
    }
}
