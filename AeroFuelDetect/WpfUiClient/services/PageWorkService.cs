// =============================================================================
// 页面后台事务（2026-12-29 合并：原来三个子类 PageSampleRunWork / PageTempCalWork /
// PageHeatCalWork 只差一条 while，其余取帧、累加、下发、等到位、倒计时、收口全一样，
// 现合并成这一个类，按 flowId 选循环体）：
//
//   MAIN → BodyMain         样品测试 18 步（预热→温度校准→温度段→热流校准→热流段→
//                           样品测试→样品段→回热流→热流段→回温度→温度段→结束）
//   TEMP → BodyCalibration  热电偶校准 6 步（预燃→0096 定位→等十位→温度段→结束）
//   HEAT → BodyCalibration  热流校准 6 步（预燃→0097 定位→等百位→热流段→结束）
//
// 后台 CS 里放这一页所有不需要 UI 的事情：
//   取帧（从 FrameRingService 整批取走）→ 累加 → 满 1 秒结算一行 → 温度段满 120 秒算一次热电偶均值 →
//   推进流程（下发动作、等到位、走倒计时、等操作员选择、停止、收口）。
//
// UI 线程一次都不参与统计：本类结算完只把纯数据包（FlowRowPacketModel / FlowAvgPacketModel /
// FlowNotePacket）扔进 BridgeService 的队列，由 UI 线程取走插行与赋值。
//
// 一条流程 = 一个线程 = 一个 while；本类所有方法都是“一拍内做完、立刻返回”，
// 没有一个会睡几十秒。唯一的时间推进是 20 ms 一拍。
//
// 步号与 FlowDefinitionsModel 里的显示表一一对应（那边只管文字和总步数，不管顺序）；
// Start 时 FlowEngineService 会用 StepCountOf 校验“显示表步数 == 循环步数”。
// =============================================================================
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Windows;
using WpfAppUI.Model;

namespace WpfAppUI.Services
{
    internal sealed class PageWorkService
    {
        /// <summary>MAIN（样品测试）循环步数：与 FlowDefinitionsModel 的 MAIN 显示表一致。</summary>
        private const int MainStepCount = 18;

        /// <summary>TEMP / HEAT（两条校准）循环步数：与各自显示表一致。</summary>
        private const int CalibrationStepCount = 6;

        private readonly string _flowId;
        private readonly int _stepCount;

        private readonly CoreApi _core;
        private readonly BridgeService _bridge;
        private readonly ConditionsModel _cond;
        private readonly FlowRowsModel _flows;
        private readonly StatusBarModel _status;
        private readonly ModeWatchModel _watch;
        private readonly FlowStateService _state;

        /// <summary>当前处理到第几步（就是界面上显示的步号，1 起）。0 表示流程走完了。</summary>
        private int _stage = 2;

        /// <summary>本步计时截止（单调毫秒，0 表示本步不限时）。</summary>
        private long _deadlineMs;

        private TestFlowDefinition _definition = new();

        private readonly SegmentService _sink;
        private readonly List<FlowRowPacketModel> _rowBuffer = new();
        private readonly List<FlowAvgPacketModel> _averageBuffer = new();
        private readonly List<FlowNotePacket> _noteBuffer = new();
        private bool _ignitionOutputPrev;

        private int _enteredStep = 0;

        internal PageWorkService(string flowId, CoreApi core, BridgeService bridge, ConditionsModel cond,
                                 FlowRowsModel flows, StatusBarModel status,
                                 ModeWatchModel watch, FlowStateService state)
        {
            _flowId = (flowId ?? "").ToUpperInvariant();
            _stepCount = _flowId switch
            {
                "MAIN" => MainStepCount,
                "TEMP" => CalibrationStepCount,
                "HEAT" => CalibrationStepCount,
                _ => 0
            };
            _core = core;
            _bridge = bridge;
            _cond = cond;
            _flows = flows;
            _status = status;
            _watch = watch;
            _state = state;
            _sink = new SegmentService();
        }

        /// <summary>本事务负责的流程号（MAIN / TEMP / HEAT）。</summary>
        internal string FlowId => _flowId;

        /// <summary>本流程的步号上限：与 FlowDefinitionsModel 的显示表对齐（给引擎做步数护栏）。</summary>
        internal int StepCountOf => _stepCount;

        /// <summary>跑一条流程（后台线程入口）：先选循环体，收口共用 Execute。</summary>
        internal void Run(TestFlowDefinition def, CancellationToken token)
            => Execute(def, token, () => Body(token));

        /// <summary>按 flowId 选循环体。未知流程号直接抛：引擎侧 WorkerFor 只给三个已知号。</summary>
        private void Body(CancellationToken token)
        {
            switch (_flowId)
            {
                case "MAIN":
                    BodyMain(token);
                    return;

                case "TEMP":
                    // 热电偶校准：0096 定位、等十位、温度段要算热电偶平均值
                    BodyCalibration(token, "MODE_TEMP_CAL", "ack_temp", "温度段",
                                    thermoAverage: true, _cond.CalBurnSeconds);
                    return;

                case "HEAT":
                    // 热流校准：0097 定位、等百位、热流段不算热电偶平均值
                    BodyCalibration(token, "MODE_HEAT_CAL", "ack_heat", "热流段",
                                    thermoAverage: false, _cond.HeatBurnSeconds);
                    return;

                default:
                    throw new InvalidOperationException($"未配置后台事务的流程：{_flowId}");
            }
        }

        // =====================================================================
        // 外壳：一条流程跑完/停止/异常，收口那几件事一样，写在这里；while 按流程分开。
        // =====================================================================
        private void Execute(TestFlowDefinition def, CancellationToken token, Action body)
        {
            _definition = def;
            _stage = 2;
            _enteredStep = 0;
            _deadlineMs = 0;
            _sink.ResetForNewRun();      // 只在“开始试验”这一刻清；流程中途换段不再清平均值
            _state.SetPhase(TestFlowPhase.Running, "");

            // 2026-12-17：收尾必须结算本段数据。“停止”按钮不下发 001F，PLC 的 RUN1 一直是 1，
            // 原来只靠 run 位触发导出，手动停止时一条数据都不落 Excel。
            string finishReason = "流程完成";

            try
            {
                body();
                EndSegment(null);            // 正常走完时若还在段里，先把这一段收干净
                _state.SetPhase(TestFlowPhase.Done, "");
                lock (_state.Mu)
                {
                    _state.Step = _stepCount;
                    _state.ActiveSegment = null;
                }
                UiLog($"流程完成：{def.Title}");
            }
            catch (OperationCanceledException)
            {
                EndSegment(null);
                _state.SetPhase(TestFlowPhase.Stopping);
                UiLog($"流程已停止：{def.Title}");
                // 旧工程“停止”按钮只终止流程、不碰设备；回原点按钮才发 STOP_TEST。
                // 2026-12-18 起手停也出检测报告，规则只剩一条：报告表格里有数据就出，没有就不出
                // （判定在 ReportAutoSaveService，全过程数据 RYDATA 无论有没有报告都落盘）。
                bool silent;
                lock (_state.Mu) silent = _state.SilentStop;
                if (silent)
                {
                    UiLog("未下发停止指令：设备保持当前状态（火/供油如仍开着，请现场手动关）");
                    finishReason = "中途停止";
                }
                else
                {
                    finishReason = "回原点";
                    StopDevice();
                }
                _state.SetPhase(TestFlowPhase.Stopped);
            }
            catch (Exception ex)
            {
                EndSegment(null);
                _state.SetPhase(TestFlowPhase.FatalStop, ex.Message);
                UiLog($"流程异常停止：{ex.Message}");
                finishReason = "异常停止";
                StopDevice();
            }
            finally
            {
                lock (_state.Mu)
                {
                    _state.GateActive = false;
                    _state.ManualArrival = false;
                    _state.ActiveSegment = null;
                    _state.SilentStop = false;
                }
                CancelPositionReadTail();     // 流程收口：续读尾巴一并掐掉
                _bridge.SetCapture(false);
                _state.FreezeElapsed();
                ClearModeWatch();
                // 主触发点：正常完成 / 停止 / 回原点 / 异常，这里的每一段数据都要落 Excel。
                _bridge.RequestExport(finishReason, withReport: true);
            }
        }

        // =====================================================================
        // 循环体一：MAIN 样品测试 18 步
        // 预热 → 温度校准 → 温度段 → 热流校准 → 热流段 → 样品测试 → 样品段 →
        // 回热流 → 热流段 → 回温度 → 温度段 → 停止 / 回原点。
        // =====================================================================
        private void BodyMain(CancellationToken token)
        {
            while (_stage > 0)
            {
                Tick(token);
                PumpFrames();      // 取帧 → 累加 → 满 1 秒结算（仅温度段满 120 秒算一次热电偶均值）

                switch (_stage)
                {
                    // ---- 2 预热（页面设定）----
                    case 2:
                        if (Enter(2)) WaitSeconds(SecondsOf("preheat"));
                        if (WaitUp()) _stage = 3;
                        break;

                    // ---- 3 温度校准 0096 ----
                    case 3:
                        if (Enter(3)) Submit("MODE_TEMP_CAL");
                        _stage = 4;
                        break;

                    // ---- 4 等 DM0018 十位（温度到位）----
                    case 4:
                        if (Enter(4)) ArmGate();
                        if (GateUp("ack_temp")) _stage = 5;
                        break;

                    // ---- 5 温度段（页面设定），试验段；全流程唯一算热电偶平均值的一段 ----
                    case 5:
                        if (Enter(5)) WaitSeconds(SecondsOf("temp"), "温度段", thermoAverage: true, report: false);
                        if (WaitUp()) _stage = 6;
                        break;

                    // ---- 6 热流校准 0097 ----
                    case 6:
                        if (Enter(6)) Submit("MODE_HEAT_CAL");
                        _stage = 7;
                        break;

                    // ---- 7 等 DM0018 百位（热流到位）----
                    case 7:
                        if (Enter(7)) ArmGate();
                        if (GateUp("ack_heat")) _stage = 8;
                        break;

                    // ---- 8 热流段（页面设定），试验段；只记数据，热电偶平均值不算 ----
                    case 8:
                        if (Enter(8)) WaitSeconds(SecondsOf("heat"), "热流段", thermoAverage: false, report: false);
                        if (WaitUp()) _stage = 9;
                        break;

                    // ---- 9 样品测试 0098 ----
                    case 9:
                        if (Enter(9)) Submit("MODE_SAMPLE_TEST");
                        _stage = 10;
                        break;

                    // ---- 10 等 DM0018 千位（样品到位）----
                    case 10:
                        if (Enter(10)) ArmGate();
                        if (GateUp("ack_sample")) _stage = 11;
                        break;

                    // ---- 11 样品段（按试验时长），试验段；只记数据，热电偶平均值不算 ----
                    case 11:
                        if (Enter(11)) WaitSeconds(SecondsOf("sample"), "样品段", thermoAverage: false, report: true);
                        if (WaitUp()) _stage = 12;
                        break;

                    // ---- 12 回热流校准 0097 ----
                    case 12:
                        if (Enter(12)) Submit("MODE_HEAT_CAL");
                        _stage = 13;
                        break;

                    // ---- 13 等 DM0018 百位（热流到位）----
                    case 13:
                        if (Enter(13)) ArmGate();
                        if (GateUp("ack_heat")) _stage = 14;
                        break;

                    // ---- 14 第二热流段（页面设定），回段：照样落盘，但不进报告表格、不算热电偶平均值 ----
                    case 14:
                        if (Enter(14)) WaitSeconds(SecondsOf("heat"), "热流段", thermoAverage: false, report: false);
                        if (WaitUp()) _stage = 15;
                        break;

                    // ---- 15 回温度校准 0096 ----
                    case 15:
                        if (Enter(15)) Submit("MODE_TEMP_CAL");
                        _stage = 16;
                        break;

                    // ---- 16 等 DM0018 十位（温度到位）----
                    case 16:
                        if (Enter(16)) ArmGate();
                        if (GateUp("ack_temp")) _stage = 17;
                        break;

                    // ---- 17 第二温度段（页面设定），回段：照样落盘，但不进报告表格、不算热电偶平均值 ----
                    case 17:
                        if (Enter(17)) WaitSeconds(SecondsOf("temp"), "温度段", thermoAverage: false, report: false);
                        if (WaitUp()) _stage = 18;
                        break;

                    // ---- 18 流程结束（2026-12-18：不再默认回原点，回原点由人工操作）----
                    case 18:
                        if (Enter(18))
                            UiLog("流程结束：设备保持原位、不回原点；需要回原点请人工按页面“回原点 / 停止”。");
                        _stage = 0;
                        break;
                }
            }
        }

        // =====================================================================
        // 循环体二：TEMP / HEAT 两条校准（都是 6 步，只差定位指令、到位通道、段名、
        // 要不要算热电偶平均值、燃烧计时用哪个配置项 —— 这些全部由调用方传参）。
        // 预燃 → 定位 → 等到位 → 燃烧计时 → 结束。
        // =====================================================================
        private void BodyCalibration(CancellationToken token, string modeAction, string ackChannel,
                                     string segmentName, bool thermoAverage, int burnSeconds)
        {
            while (_stage > 0)
            {
                Tick(token);
                PumpFrames();      // 取帧 → 累加 → 满 1 秒结算；热电偶段段末结算一次平均值

                switch (_stage)
                {
                    // ---- 2 预燃等待（页面配置）----
                    case 2:
                        if (Enter(2)) WaitSeconds(Math.Clamp(_cond.CalPreBurnSeconds, 0, 3600));
                        if (WaitUp()) _stage = 3;
                        break;

                    // ---- 3 定位（热电偶 0096 / 热流 0097）----
                    case 3:
                        if (Enter(3)) Submit(modeAction);
                        _stage = 4;
                        break;

                    // ---- 4 等到位（热电偶看十位 / 热流看百位）----
                    case 4:
                        if (Enter(4)) ArmGate();
                        if (GateUp(ackChannel)) _stage = 5;
                        break;

                    // ---- 5 燃烧计时（页面配置）：热电偶段算平均值，热流段不算 ----
                    case 5:
                        if (Enter(5)) WaitSeconds(Math.Clamp(burnSeconds, 0, 3600), segmentName,
                                                  thermoAverage: thermoAverage, report: true);
                        if (WaitUp()) _stage = 6;
                        break;

                    // ---- 6 流程结束（不回原点，回原点由人工操作）----
                    case 6:
                        if (Enter(6))
                            UiLog("流程结束：设备保持原位、不回原点；需要回原点请人工按页面“回原点 / 停止”。");
                        _stage = 0;
                        break;
                }
            }
        }

        // =====================================================================
        // 一拍
        // =====================================================================

        /// <summary>一拍的全部等待：查取消 + 20 ms。除它之外本类不睡任何时间。</summary>
        private void Tick(CancellationToken token)
        {
            if (token.IsCancellationRequested) throw new OperationCanceledException(token);
            token.WaitHandle.WaitOne(20);
        }

        /// <summary>
        /// 取帧并结算：环里不管有多少帧都一次取空（不在段内就丢掉，免得环积压）。
        /// 在段内时每帧进累加器，满 1 秒出一行，满 120 秒定版；顺带看“关火”。
        /// </summary>
        private void PumpFrames()
        {
            if (_sink.Active && _bridge.TryConsumeResetRequest(_flowId)) _sink.ResetAverage();

            var frameCount = _bridge.TakeFrames(out var frames, out var droppedCount);
            if (frameCount == 0) return;
            if (droppedCount > 0) UiLog($"取帧丢了 {droppedCount} 帧（后台事务落后于 300 ms 取帧泵）");

            if (!_sink.Active) return;

            var elapsed = _state.ElapsedMsNow;
            _rowBuffer.Clear(); _averageBuffer.Clear(); _noteBuffer.Clear();
            foreach (var frame in frames) _sink.Feed(frame, elapsed, _rowBuffer, _averageBuffer, _noteBuffer);

            // 关火：点火输出由亮变灭，试验段提前结束，按本段数据导出。
            var ignitionOutput = SnapshotFlag("out2");
            if (_ignitionOutputPrev && !ignitionOutput)
            {
                _noteBuffer.Add(new FlowNotePacket("检测到点火输出已关闭（关火），停止数据加载并按本段数据导出。", false));
                EndSegment(null);
                _bridge.RequestExport("手动关火");
                return;
            }
            _ignitionOutputPrev = ignitionOutput;

            Publish();
        }

        /// <summary>进入某一步（同一拍里只进一次）：写步号、清上一步留下的倒计时/段名、打日志。</summary>
        private bool Enter(int step)
        {
            if (_enteredStep == step) return false;
            _enteredStep = step;
            _deadlineMs = 0;
            EndSegment(null);                    // 上一段（如果还开着）先收干净，再进新步
            _state.EnterStep(step);
            lock (_state.Mu) _state.ActiveSegment = null;
            UiLog($"流程 {_flowId} 第 {step}/{_stepCount} 步：{FlowDefinitionsModel.StepNameAt(_definition, step)}");
            return true;
        }

        /// <summary>下发一条动作并等到结果（15 秒超时），失败就弹窗 + 抛。</summary>
        private void Submit(string action)
        {
            var result = _core.SubmitActionAsync(action, null, 15000).GetAwaiter().GetResult();
            if (!result.Ok)
            {
                ShowMessage($"流程第 {_enteredStep}/{_stepCount} 步动作 {action} 失败：{result.Detail}");
                throw new InvalidOperationException($"动作 {action} 失败：{result.Detail}");
            }
            ArmModeWatch(action);
        }

        /// <summary>起一个倒计时（秒数由页面给，可为 0＝立刻过去）。段名非空表示这一步是试验段。
        /// thermoAverage=true 表示这一段要算热电偶平均值：只在温度段给 true，每流程只算一次。
        /// report=true 表示这一段的行进报告表格（只有样品段给 true）；其余段照样落盘，只是不进报告。</summary>
        private void WaitSeconds(int seconds, string? segment = null, bool thermoAverage = false, bool report = false)
        {
            var milliseconds = Math.Max(0, seconds) * 1000L;
            _deadlineMs = Environment.TickCount64 + milliseconds;
            _state.BeginWait(milliseconds);
            lock (_state.Mu) _state.ActiveSegment = segment;
            if (!string.IsNullOrEmpty(segment)) StartSegment(segment!, thermoAverage, report);
        }

        private bool WaitUp() => _deadlineMs > 0 && Environment.TickCount64 >= _deadlineMs;

        /// <summary>按配置项取秒数：预热 / 温度段 / 热流段 / 样品段（全部夹到 0~36000 秒）。</summary>
        private int SecondsOf(string which) => which switch
        {
            "preheat" => Math.Clamp(_cond.PreheatSeconds, 0, 36000),
            "temp" => Math.Clamp(_cond.TempHoldSeconds, 0, 36000),
            "heat" => Math.Clamp(_cond.HeatHoldSeconds, 0, 36000),
            "sample" => Math.Clamp(_cond.SampleSeconds, 0, 36000),
            _ => 0
        };

        /// <summary>开始等一个到位灯（DM0018 的某一位）。</summary>
        private void ArmGate()
        {
            lock (_state.Mu)
            {
                _state.GateActive = true;
                _state.ManualArrival = false;
            }
        }

        /// <summary>这一拍到位了没有：自动到位灯亮，或操作员点了“人工确认”。</summary>
        private bool GateUp(string channel)
        {
            bool manual;
            lock (_state.Mu) manual = _state.ManualArrival;
            var arrived = manual || SnapshotFlag(channel);
            if (arrived)
            {
                lock (_state.Mu)
                {
                    _state.GateActive = false;
                    _state.ManualArrival = false;
                }
                // 到位了不改窗口：关窗判据全在 C++（fuel_device.cpp "关窗的唯一判据" 段）：
                // 到位标志变 1 后再等 6 秒、三轴位置连续 3 秒不变才关，最长 180 秒安全网。
                // WPF 不比目标、不续读，也不提前关窗。
            }
            return arrived;
        }

        // A 区窗口的开关与判据全在 C++（关窗唯一实现），WPF 只剩"流程收口时掐掉"这一个动作。

        /// <summary>流程收口/停止时提前关窗（停了就不再发 A 区帧）。</summary>
        private void CancelPositionReadTail()
        {
            StopPositionRead();
        }

        /// <summary>关掉 A 区当前位置的按需读窗口：到位/流程收口时调，失败只记日志。</summary>
        private void StopPositionRead()
        {
            try
            {
                if (!_core.ArRead("stop", out var reason) && !string.IsNullOrEmpty(reason))
                    UiLog("关闭当前位置读取失败：" + reason);
            }
            catch (Exception ex)
            {
                UiLog("关闭当前位置读取异常：" + ex.Message);
            }
        }

        // =====================================================================
        // 段（试验数据）的开与关：全部在后台线程里，UI 只收结果
        // =====================================================================

        private void StartSegment(string segment, bool thermoAverage, bool report)
        {
            _sink.BeginSegment(segment, thermoAverage, report);
            _bridge.SetCapture(true);
            _ignitionOutputPrev = SnapshotFlag("out2");

            _noteBuffer.Clear(); _averageBuffer.Clear(); _rowBuffer.Clear();
            _noteBuffer.Add(new FlowNotePacket("—— " + Localization.Lang.Translate(segment) + " ——", true));
            _noteBuffer.Add(new FlowNotePacket(
                $"{FlowDefinitionsModel.StepNameAt(_definition, _enteredStep)}：开始按秒记录试验数据，全过程每秒一条照样落盘。"
                + (report ? $"燃烧满 {SegmentService.MinReportSeconds} 秒后才进报告表格。" : "本段不进报告表格。")
                + (thermoAverage ? $"本段算热电偶平均值，燃烧满 {SegmentService.MinReportSeconds} 秒才结算一次。" : "本段不算热电偶平均值。"), false));
            Publish();
        }

        /// <summary>
        /// 收段：进/出水定版、清秒累加器，然后告诉界面“捕获结束”。
        /// 不再补“不满一秒”的残余行——表格只保留满 1 秒的行（操作员 2026-12-15 口径）。
        /// 也不再兜底结算热电偶平均值——必须满 120 秒才出，短段保持 --。
        /// </summary>
        private void EndSegment(string? log)
        {
            if (!_sink.Active) return;
            _rowBuffer.Clear(); _averageBuffer.Clear(); _noteBuffer.Clear();
            _sink.EndSegment(_averageBuffer, _noteBuffer);
            // 报告不完整（该出热电偶均值的温度段 / 该进报告的样品段没满 120 秒）：本轮试验判异常，不是“已完成”。
            if (_sink.IncompleteReason is { } incompleteReason) _bridge.MarkAbnormal(incompleteReason);
            if (!string.IsNullOrEmpty(log)) _noteBuffer.Add(new FlowNotePacket(log!, false));
            Publish();
            _bridge.SetCapture(false);
        }

        private void Publish()
        {
            if (_rowBuffer.Count > 0) _bridge.PublishRows(_flowId, _rowBuffer);
            if (_averageBuffer.Count > 0) _bridge.PublishAverages(_flowId, _averageBuffer);
            if (_noteBuffer.Count > 0) _bridge.PublishNotes(_flowId, _noteBuffer);
            _rowBuffer.Clear(); _averageBuffer.Clear(); _noteBuffer.Clear();
        }

        // =====================================================================
        // 收口用的小事（日志 / 回读灯 / 停止），一律回 UI 线程
        // =====================================================================

        internal void UiLog(string text)
        {
            var app = Application.Current;
            if (app is null || app.Dispatcher.CheckAccess())
            {
                _status.AppendLog(text);
                return;
            }
            app.Dispatcher.BeginInvoke(new Action(() => _status.AppendLog(text)));
        }

        private void ShowMessage(string text)
        {
            var app = Application.Current;
            if (app is null) return;
            app.Dispatcher.BeginInvoke(new Action(() => AppHost.Current.Nav.Host?.ShowMessage(text)));
        }

        private void ArmModeWatch(string action)
        {
            var app = Application.Current;
            if (app is null || app.Dispatcher.CheckAccess())
            {
                _watch.ArmModeWatch(action);
                return;
            }
            app.Dispatcher.BeginInvoke(new Action(() => _watch.ArmModeWatch(action)));
        }

        private void ClearModeWatch()
        {
            var app = Application.Current;
            if (app is null || app.Dispatcher.CheckAccess())
            {
                _watch.ClearModeWatch();
                return;
            }
            app.Dispatcher.BeginInvoke(new Action(() => _watch.ClearModeWatch()));
        }

        /// <summary>
        /// 停止指令走提交路径（安全队列，排在所有普通写之前）；在流程线程上同步等结果。
        /// 超时只给 300 ms：正常几十毫秒回来，等太久只会让界面误以为"已经停了"。
        /// 失败不静默：原因写进界面日志，由人工确认设备实际状态。
        /// </summary>
        private void StopDevice()
        {
            const int StopTimeoutMs = 300;
            try
            {
                var result = _core.SubmitActionAsync("STOP_TEST", null, StopTimeoutMs).GetAwaiter().GetResult();
                if (!result.Ok)
                {
                    UiLog($"停止指令下发失败：{result.Detail}——设备可能仍在运行，请现场确认急停/实际状态。");
                }
            }
            catch (Exception ex)
            {
                UiLog($"停止指令异常：{ex.Message}——设备可能仍在运行，请现场确认急停/实际状态。");
            }
        }

        private bool SnapshotFlag(string channel)
        {
            var snapshot = _bridge.LatestSnapshot;
            if (snapshot is null || snapshot.Value.ValueKind != JsonValueKind.Object) return false;
            if (!snapshot.Value.TryGetProperty(channel, out var value)) return false;
            return value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.Number => value.GetDouble() != 0,
                _ => false
            };
        }
    }
}
