// =============================================================================
// DashboardPageState：工作台（原型 dashboard）
//   只读聚合，不写任何状态：
//     当前试验卡  —— 4 个实时读数直接绑 Live，进度条用 Status.ElapsedMs 与本机试验时长算比例
//     最近报告卡  —— 扫 RYREPT2 目录文件名，取最近 5 个报告（一文件一报告，不建索引）
//     设备健康卡  —— PLC（FINS）与油站采集（Modbus TCP）两路在线状态，取 Live.PlcOk / Status.ModbusOk
//
// 计数类数据（最后一帧时间、通讯成功/错误次数）主站侧本期没有统计出口，
// 界面上就留「—」，不在界面里编数（用户口径：界面显示真实值，不造假）。
// =============================================================================
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using WpfAppUI.Services;

using WpfAppUI.Model;
namespace WpfAppUI.Pages
{
    public sealed class RecentReport
    {
        public string No { get; init; } = "";
        public string Kind { get; init; } = "";
        /// <summary>样品名称（测试报告要带上；旧报告文件名里没有就显示占位横杠）。</summary>
        public string Sample { get; init; } = "—";
        public string Created { get; init; } = "";
        public string Path { get; init; } = "";
    }

    public sealed class HealthRow
    {
        public string Name { get; init; } = "";
        /// <summary>ok / warn / ""（空串 = 未接）。</summary>
        public string Led { get; init; } = "";
        public string Addr { get; init; } = "";
        public string Online { get; init; } = "";
        public string LastFrame { get; init; } = "—";
        public string OkCount { get; init; } = "—";
        public string ErrCount { get; init; } = "—";
    }

    public sealed class DashboardPageState : NotifyModel
    {
        private readonly ConditionsModel _cond;
        private readonly RunService _runs;
        private readonly FlowEngineService _engine;
        private const int RecentTake = 5;

        public DashboardPageState(LiveValuesModel live, StatusBarModel status, ConditionsModel cond,
                                  RunService runs, FlowEngineService engine)
        {
            Live = live;
            Status = status;
            _cond = cond;
            _runs = runs;
            _engine = engine;
            // 进度条与已用/剩余跟着快照走（Status.ElapsedMs 一变就重算，别的通知不动）。
            status.PropertyChanged += OnStatusChanged;
            // 试验实例有增删改（新建 / 开始 / 结束 / 存档）即刻重画本卡，不轮询。
            _runs.Changed += OnRunsChanged;
            // 校准两条流程不建实例，卡片靠这两条事件知道“开工了 / 收工了”，别等状态栏 tick。
            _engine.FlowStarted += _ => OnRunsChanged();
            _engine.FlowFinished += _ => OnRunsChanged();
            // 这份 VM 是全应用单例，语言一换就把卡片上几句拼好的文案重算一遍（RunTag / 进度 / 副标题）。
            Localization.Lang.Changed += OnLangChanged;
            Refresh();
        }

        private void OnLangChanged(object? s, EventArgs e)
        {
            OnPropertyChanged(nameof(RunTag));
            OnPropertyChanged(nameof(ProgressLabel));
            OnPropertyChanged(nameof(SubTitle));
            // 设备健康那张表的设备名与在线/离线也是这里拼的，切语言后重填一次。
            Refresh();
        }

        public LiveValuesModel Live { get; }
        public StatusBarModel Status { get; }

        public ObservableCollection<RecentReport> Recent { get; } = new();
        public ObservableCollection<HealthRow> Health { get; } = new();

        private void OnStatusChanged(object? s, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(StatusBarModel.ElapsedMs))
            {
                OnPropertyChanged(nameof(ProgressPercent));
                OnPropertyChanged(nameof(ProgressLabel));
                OnPropertyChanged(nameof(Running));
                OnPropertyChanged(nameof(RunTag));
                OnPropertyChanged(nameof(RunState));
                OnPropertyChanged(nameof(RunElapsedText));
            }
            // 副标题里带设备状态（“在线 / 未连接 · 试验时长”），状态字一变就得重拼。
            if (e.PropertyName == nameof(StatusBarModel.DeviceState))
            {
                OnPropertyChanged(nameof(SubTitle));
            }
        }

        /// <summary>试验实例变化 → 当前试验卡整块刷新（只通知，数据仍是只读）。</summary>
        private void OnRunsChanged()
        {
            var app = System.Windows.Application.Current;
            if (app is not null && !app.Dispatcher.CheckAccess())
            {
                app.Dispatcher.BeginInvoke(new Action(NotifyRunChanged));
                return;
            }
            NotifyRunChanged();
        }

        private void NotifyRunChanged()
        {
            OnPropertyChanged(nameof(CurrentRun));
            OnPropertyChanged(nameof(HasRun));
            OnPropertyChanged(nameof(RunKindText));
            OnPropertyChanged(nameof(RunSampleText));
            OnPropertyChanged(nameof(RunNoText));
            OnPropertyChanged(nameof(RunStartedText));
            OnPropertyChanged(nameof(RunElapsedText));
            OnPropertyChanged(nameof(Running));
            OnPropertyChanged(nameof(RunTag));
            OnPropertyChanged(nameof(RunState));
            OnPropertyChanged(nameof(ProgressPercent));
            OnPropertyChanged(nameof(ProgressLabel));
            OnPropertyChanged(nameof(RunRowVisibility));
            OnPropertyChanged(nameof(EmptyRowVisibility));
            OnPropertyChanged(nameof(ProgressRowVisibility));
            OnPropertyChanged(nameof(OpenRunVisibility));
            OnPropertyChanged(nameof(NewRunVisibility));
            // 副标题也要跟着校准/样品切换重拼（校准跑时去掉“试验时长”那半句）。
            OnPropertyChanged(nameof(SubTitle));
        }

        // ---------------- 当前试验（试验实例：类型 / 样品 / 编号 / 开始 / 状态） ----------------

        /// <summary>
        /// 正在跑的校准流程号（TEMP / HEAT）；没跑校准就是 null。样品流程（MAIN）不算，
        /// 它有真正的试验实例，仍按 CurrentRun 画。
        /// </summary>
        private string? RunningCalibration
        {
            get
            {
                var flowId = _engine.RunningFlowId;
                return flowId is "TEMP" or "HEAT" ? flowId : null;
            }
        }

        private bool Calibrating => RunningCalibration is not null;

        public TestRunModel? CurrentRun => _runs.Current;

        public bool HasRun => CurrentRun is not null;

        /// <summary>真在跑才算「进行中」；刚建没跑的一律「未开始」（用户 2026-12-24 口径）。
        /// 校准在跑也算「进行中」，它没有实例但有流程。</summary>
        public bool Running => _runs.Running is not null || Calibrating;

        public string RunTag => Localization.Lang.Translate(
            Calibrating || _runs.Running is not null ? "进行中" : HasRun ? "未开始" : "待机");

        public string RunKindText => Calibrating
            ? Localization.Lang.Translate(FlowDefinitionsModel.Find(RunningCalibration!)?.Title ?? "校准")
            : CurrentRun?.KindText ?? "—";

        public string RunSampleText
            => Calibrating || string.IsNullOrWhiteSpace(CurrentRun?.Sample) ? "—" : CurrentRun!.Sample;

        public string RunNoText
            => Calibrating || string.IsNullOrWhiteSpace(CurrentRun?.RunId) ? "—" : CurrentRun!.RunId;

        public string RunStartedText => Calibrating ? "—" : CurrentRun?.StartedText ?? "—";

        /// <summary>已用时长：跑起来按秒走；没跑留占位。校准用同一条会话计时（START_TEST 三条流程共用）。</summary>
        public string RunElapsedText => (Running) ? Status.ElapsedText : "—";

        public System.Windows.Visibility RunRowVisibility => HasRun || Calibrating ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        public System.Windows.Visibility EmptyRowVisibility => HasRun || Calibrating ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;

        /// <summary>校准没有“试验时长”这个分母，进度条一律不画（用户口径：宁可空着也不编数）。</summary>
        public System.Windows.Visibility ProgressRowVisibility => Running && !Calibrating ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        public System.Windows.Visibility OpenRunVisibility => HasRun || Calibrating ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        public System.Windows.Visibility NewRunVisibility => HasRun || Calibrating ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;

        /// <summary>当前试验卡头的副标题：设备状态 · 试验时长。校准跑时去掉“试验时长”那半句。</summary>
        public string SubTitle => Calibrating
            ? Status.DeviceState
            : Localization.Lang.IsEnglish
                ? $"{Status.DeviceState} · Duration {_cond.TestMinutes} min"
                : $"{Status.DeviceState} · 试验时长 {_cond.TestMinutes} 分钟";

        /// <summary>UiTagControl 的状态串：ok = 绿胶囊，none = 灰胶囊。</summary>
        public string RunState => Running ? "ok" : "none";

        /// <summary>进度条百分比（0~100）：已用时间 / 本机设定的试验时长；没跑就是 0。</summary>
        public double ProgressPercent
        {
            get
            {
                var total = Math.Max(1, _cond.SampleSeconds) * 1000.0;
                var p = Status.ElapsedMs / total * 100.0;
                return p < 0 ? 0 : (p > 100 ? 100 : p);
            }
        }

        public string ProgressLabel => Localization.Lang.IsEnglish
            ? $"Elapsed {Status.ElapsedText} / Left {Status.RemainingText}"
            : $"已用 {Status.ElapsedText} / 剩余 {Status.RemainingText}";

        /// <summary>扫 RYREPT2 取最近报告；文件名里的 yyyyMMdd_HHmmss 是排序与显示依据，后缀即试验类型。</summary>
        public void Refresh()
        {
            Recent.Clear();
            try
            {
                if (Directory.Exists(ReportService.ReportDir))
                {
                    var files = new DirectoryInfo(ReportService.ReportDir).GetFiles("*.xlsx")
                        .OrderByDescending(f => f.LastWriteTime)
                        .Take(RecentTake)
                        .ToList();
                    foreach (var f in files)
                    {
                        // 报告文件名口径：报告类型_样品名称_yyyyMMdd_HHmmss.xlsx（旧文件没有样品名称这一段）。
                        // 只按尾部两段时间戳切，中段有样品名称就带上，没有就显示占位横杠。
                        var stem = Path.GetFileNameWithoutExtension(f.Name);
                        var m = System.Text.RegularExpressions.Regex.Match(stem, @"^(.*?)(\d{8})_(\d{6})$");
                        var head = m.Success ? m.Groups[1].Value.TrimEnd('_') : stem;
                        var cut = head.IndexOf('_');
                        var kind = cut > 0 ? head.Substring(0, cut) : head;
                        var sample = cut > 0 && cut < head.Length - 1 ? head.Substring(cut + 1).Trim() : "—";
                        Recent.Add(new RecentReport
                        {
                            No = m.Success ? $"{m.Groups[2].Value}_{m.Groups[3].Value}" : stem,
                            Kind = KindName(kind),
                            Sample = sample.Length == 0 ? "—" : sample,
                            Created = f.LastWriteTime.ToString("yyyy-MM-dd HH:mm"),
                            Path = f.FullName
                        });
                    }
                }
            }
            catch
            {
                // 目录读不到就当没有报告，界面显示「暂无报告」，不弹错。
            }

            Health.Clear();
            Health.Add(new HealthRow
            {
                Name = Localization.Lang.Translate("可编程主控（PLC）"),
                Led = Live.PlcOk ? "ok" : "",
                Addr = "FINS/TCP",
                Online = Localization.Lang.Translate(Live.PlcOk ? "在线" : "离线"),
            });
            Health.Add(new HealthRow
            {
                Name = Localization.Lang.Translate("油站采集（网口模块）"),
                Led = Status.ModbusOk ? "ok" : "",
                Addr = "Modbus TCP",
                Online = Localization.Lang.Translate(Status.ModbusOk ? "在线" : "离线"),
            });
        }

        /// <summary>报告文件名前半段（去掉时间戳）就是报告标题，直接当试验类型显示。</summary>
        private static string KindName(string title)
            => string.IsNullOrWhiteSpace(title) ? Localization.Lang.Translate("检测报告") : title;
    }
}
