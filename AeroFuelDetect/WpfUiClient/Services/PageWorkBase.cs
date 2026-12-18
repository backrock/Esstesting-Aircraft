// =============================================================================
// 每个页面那条“后台事务”的公共底座（2026-12-14 v5）
//
// 一个页面 = 两个文件：页面自己的 UI（xaml.cs，只摆控件、刷显示）＋ 这个后台 CS。
// 后台 CS 里放这一页所有不需要 UI 的事情：
//   取帧（从 FrameRing 整批取走）→ 累加 → 满 1 秒结算一行 → 温度段满 120 秒算一次热电偶均值 →
//   推进流程（下发动作、等到位、走倒计时、等操作员选择、停止、收口）。
//
// UI 线程一次都不参与统计：本类结算完只把纯数据包（FlowRowPacket / FlowAvgPacket /
// FlowNotePacket）扔进 CoreBridge 的队列，由 UI 线程取走插行与赋值。
//
// 一条流程 = 一个线程 = 一个 while（外循环在子类里）；本类所有方法都是“一拍内做完、
// 立刻返回”，没有一个会睡几十秒。唯一的时间推进是 20 ms 一拍。
// =============================================================================
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using WpfAppUI.Interop;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Services
{
    internal abstract class PageWorkBase
    {
        protected readonly CoreApi Core;
        protected readonly CoreBridge Bridge;
        protected readonly ConditionsViewModel Cond;
        protected readonly FlowRowsViewModel Flows;
        protected readonly StatusBarViewModel Status;
        protected readonly ModeWatchViewModel Watch;
        protected readonly FlowState State;

        /// <summary>当前处理到第几步（就是界面上显示的步号，1 起）。0 表示流程走完了。</summary>
        protected int Stage = 2;

        /// <summary>本步计时截止（单调毫秒，0 表示本步不限时）。</summary>
        protected long DeadlineMs;

        protected TestFlowDefinition Def = new();

        private readonly SegmentSink _sink;
        private readonly List<FlowRowPacket> _rowBuf = new();
        private readonly List<FlowAvgPacket> _avgBuf = new();
        private readonly List<FlowNotePacket> _noteBuf = new();
        private bool _out2Prev;

        private int _enteredStep = 0;
        private TaskCompletionSource<bool>? _choiceTcs;

        /// <summary>走到“等待选择”步时触发（本流程线程上），页面订阅后弹窗问。</summary>
        internal event Action? ChoiceRequested;

        protected PageWorkBase(CoreApi core, CoreBridge bridge, ConditionsViewModel cond,
                               FlowRowsViewModel flows, StatusBarViewModel status,
                               ModeWatchViewModel watch, FlowState state)
        {
            Core = core;
            Bridge = bridge;
            Cond = cond;
            Flows = flows;
            Status = status;
            Watch = watch;
            State = state;
            _sink = new SegmentSink(() => bridge.HeatCapacity);
        }

        protected abstract string FlowId { get; }

        /// <summary>本流程的步号上限：由各自的循环自己给（与 FlowDefinitions 的显示表对齐）。</summary>
        protected abstract int PerStepLimit { get; }

        /// <summary>跑一条流程（后台线程入口）：顺序在各自的 while 里，收口共用 Execute。</summary>
        internal abstract void Run(TestFlowDefinition def, CancellationToken token);

        // =====================================================================
        // 外壳：一条流程跑完/停止/异常，收口那几件事一样，写在这里；
        // while 本身留给子类，顺序不共用。
        // =====================================================================
        protected void Execute(TestFlowDefinition def, CancellationToken token, Action body)
        {
            Def = def;
            Stage = 2;
            _enteredStep = 0;
            DeadlineMs = 0;
            _sink.ResetForNewRun();      // 只在“开始试验”这一刻清；流程中途换段不再清平均值
            State.SetPhase(TestFlowPhase.Running, "");

            // 2026-12-17：收尾必须结算本段数据。“停止”按钮不下发 001F，PLC 的 RUN1 一直是 1，
            // 原来只靠 run 位触发导出，手动停止时一条数据都不落 Excel。
            string finishReason = "流程完成";
            bool onlyDataExcel = false;

            try
            {
                body();
                EndSegment(null);            // 正常走完时若还在段里，先把这一段收干净
                State.SetPhase(TestFlowPhase.Done, "");
                lock (State.Mu) { State.Step = PerStepLimit; State.ActiveSegment = null; }
                UiLog($"流程完成：{def.Title}");
            }
            catch (OperationCanceledException)
            {
                EndSegment(null);
                State.SetPhase(TestFlowPhase.Stopping);
                UiLog($"流程已停止：{def.Title}");
                // 旧工程“停止”按钮只终止流程、不碰设备；回原点按钮才发 STOP_TEST。
                // 样品测试的中途停止只存数据 Excel、不出检测报告；校准流程无论选停止还是
                // 回原点都出报告（现场要求：校准数据要留报告）。
                bool silent;
                lock (State.Mu) silent = State.SilentStop;
                if (silent)
                {
                    UiLog("未下发停止指令：设备保持当前状态（火/供油如仍开着，请现场手动关）");
                    finishReason = "中途停止";
                    onlyDataExcel = string.Equals(FlowId, "MAIN", StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    finishReason = "回原点";
                    StopDevice();
                }
                State.SetPhase(TestFlowPhase.Stopped);
            }
            catch (Exception ex)
            {
                EndSegment(null);
                State.SetPhase(TestFlowPhase.FatalStop, ex.Message);
                UiLog($"流程异常停止：{ex.Message}");
                finishReason = "异常停止";
                StopDevice();
            }
            finally
            {
                lock (State.Mu)
                {
                    State.GateActive = false;
                    State.ManualArrival = false;
                    State.ChoiceActive = false;
                    State.ChoiceTcs = null;
                    State.ActiveSegment = null;
                    State.SilentStop = false;
                }
                _choiceTcs = null;
                CancelArTail();       // 流程收口：续读尾巴一并掐掉
                Bridge.SetCapture(false);
                State.FreezeElapsed();
                ClearWatch();
                // 主触发点：正常完成 / 停止 / 回原点 / 异常，这里的每一段数据都要落 Excel。
                Bridge.RequestExport(finishReason, withReport: !onlyDataExcel);
            }
        }

        // =====================================================================
        // 一拍
        // =====================================================================

        /// <summary>一拍的全部等待：查取消 + 20 ms。除它之外本类不睡任何时间。</summary>
        protected void Tick(CancellationToken token)
        {
            if (token.IsCancellationRequested) throw new OperationCanceledException(token);
            token.WaitHandle.WaitOne(20);
        }

        /// <summary>
        /// 取帧并结算：环里不管有多少帧都一次取空（不在段内就丢掉，免得环积压）。
        /// 在段内时每帧进累加器，满 1 秒出一行，满 120 秒定版；顺带看“关火”。
        /// </summary>
        protected void PumpFrames()
        {
            if (_sink.Active && Bridge.TryConsumeResetRequest(FlowId)) _sink.ResetAverage();

            var n = Bridge.TakeFrames(out var frames, out var dropped);
            if (n == 0) return;
            if (dropped > 0) UiLog($"取帧丢了 {dropped} 帧（后台事务落后于 300 ms 取帧泵）");

            if (!_sink.Active) return;

            var elapsed = State.ElapsedMsNow;
            _rowBuf.Clear(); _avgBuf.Clear(); _noteBuf.Clear();
            foreach (var f in frames) _sink.Feed(f, elapsed, _rowBuf, _avgBuf, _noteBuf);

            // 关火：点火输出由亮变灭，试验段提前结束，按本段数据导出。
            var out2 = SnapshotFlag("out2");
            if (_out2Prev && !out2)
            {
                _noteBuf.Add(new FlowNotePacket("检测到点火输出已关闭（关火），停止数据加载并按本段数据导出。", false));
                EndSegment(null);
                Bridge.RequestExport("手动关火");
                return;
            }
            _out2Prev = out2;

            Publish();
        }

        /// <summary>进入某一步（同一拍里只进一次）：写步号、清上一步留下的倒计时/段名、打日志。</summary>
        protected bool Enter(int step)
        {
            if (_enteredStep == step) return false;
            _enteredStep = step;
            DeadlineMs = 0;
            EndSegment(null);                    // 上一段（如果还开着）先收干净，再进新步
            State.EnterStep(step);
            lock (State.Mu) State.ActiveSegment = null;
            UiLog($"流程 {FlowId} 第 {step}/{PerStepLimit} 步：{FlowDefinitions.StepNameAt(Def, step)}");
            return true;
        }

        /// <summary>下发一条动作并等到结果（15 秒超时），失败就弹窗 + 抛。</summary>
        protected void Submit(string action)
        {
            var result = Core.SubmitActionAsync(action, null, 15000).GetAwaiter().GetResult();
            if (!result.Ok)
            {
                ShowMessage($"流程第 {_enteredStep}/{PerStepLimit} 步动作 {action} 失败：{result.Detail}");
                throw new InvalidOperationException($"动作 {action} 失败：{result.Detail}");
            }
            ArmWatch(action);
        }

        /// <summary>起一个倒计时（秒数由页面给，可为 0＝立刻过去）。段名非空表示这一步是试验段。
        /// thermoAverage=true 表示这一段要算热电偶平均值：两条流程各自只在温度段给 true，每流程只算一次。</summary>
        protected void WaitSeconds(int seconds, string? segment = null, bool thermoAverage = false)
        {
            var ms = Math.Max(0, seconds) * 1000L;
            DeadlineMs = Environment.TickCount64 + ms;
            State.BeginWait(ms);
            lock (State.Mu) State.ActiveSegment = segment;
            if (!string.IsNullOrEmpty(segment)) StartSegment(segment!, thermoAverage);
        }

        protected bool WaitUp() => DeadlineMs > 0 && Environment.TickCount64 >= DeadlineMs;

        protected int SecondsOf(string which) => which switch
        {
            "preheat" => Math.Clamp(Cond.PreheatSeconds, 0, 36000),
            "temp" => Math.Clamp(Cond.TempHoldSeconds, 0, 36000),
            "heat" => Math.Clamp(Cond.HeatHoldSeconds, 0, 36000),
            "sample" => Math.Clamp(Cond.SampleSeconds, 0, 36000),
            _ => 0
        };

        /// <summary>开始等一个到位灯（DM0018 的某一位）。</summary>
        protected void ArmGate()
        {
            lock (State.Mu)
            {
                State.GateActive = true;
                State.ManualArrival = false;
            }
        }

        /// <summary>这一拍到位了没有：自动到位灯亮，或操作员点了“人工确认”。</summary>
        protected bool GateUp(string channel)
        {
            bool manual;
            lock (State.Mu) manual = State.ManualArrival;
            var on = manual || SnapshotFlag(channel);
            if (on)
            {
                lock (State.Mu)
                {
                    State.GateActive = false;
                    State.ManualArrival = false;
                }
                // 到位了先不关窗：再续读 2 秒，看清“判到位那一刻离目标还差多少、之后又走了多少”。
                // 放行条件不变（只认 D0018），续读在后台跑，不耽误下一步。
                StartArTail(channel);
            }
            return on;
        }

        // ---- 判到位之后的“续读尾巴”口径 ----
        // 目标值 = 最后一次下发的坐标原文（Env.LastPosWords 里某个距离字），
        // 读数 = A322 距离显示值（ArDist/10），两边直接比，不做单位换算。
        private const long ArTailMs = 2000;          // 续读最长 2 秒
        private const double ArTailGap = 3.0;        // 差值 < 3（下发口径）就提前停
        private CancellationTokenSource? _arTailCts;

        /// <summary>判到位之后继续读 A 区：差值进 3 以内立刻停，否则 2 秒到就停。</summary>
        protected void StartArTail(string channel)
        {
            int idx = channel switch
            {
                "ack_temp" => 1,     // 字2 = 温度位距离
                "ack_heat" => 3,     // 字4 = 热流位距离
                "ack_sample" => 5,   // 字6 = 样品位距离
                _ => -1
            };
            var words = AppHost.Current?.Env.LastPosWords;
            int target;
            if (idx < 0 || words is null || words.Length <= idx || !int.TryParse(words[idx], out target))
            {
                StopArWatch();       // 没下发过坐标（或该轴没有目标）：保持老行为，到位即停
                return;
            }

            _arTailCts?.Cancel();
            var cts = new CancellationTokenSource();
            _arTailCts = cts;
            UiLog($"到位后续读 {ArTailMs} ms（目标 {target}，差值 < {ArTailGap:F0} 即停）");

            Task.Run(async () =>
            {
                var start = Environment.TickCount64;
                double last = double.NaN;
                string why;
                while (true)
                {
                    if (cts.IsCancellationRequested) return;
                    var env = AppHost.Current?.Env;
                    if (env is not null && env.ArOk)
                    {
                        last = env.ArDist / 10.0;
                        var gap = Math.Abs(last - target);
                        if (gap < ArTailGap)
                        {
                            why = $"差值 {gap:F1} 已小于 {ArTailGap:F0}（目标 {target}，读数 {last:F1}），提前停";
                            break;
                        }
                    }
                    if (Environment.TickCount64 - start >= ArTailMs)
                    {
                        why = double.IsNaN(last)
                            ? $"{ArTailMs} ms 到，期内没读到 A 区（目标 {target}）"
                            : $"{ArTailMs} ms 到，差值 {Math.Abs(last - target):F1}（目标 {target}，读数 {last:F1}）";
                        break;
                    }
                    try { await Task.Delay(200, cts.Token); } catch (OperationCanceledException) { return; }
                }
                UiLog("A 区续读停止：" + why);
                StopArWatch();
            });
        }

        /// <summary>流程收口时把续读尾巴也掐掉（停了就不再发 A 区帧）。</summary>
        protected void CancelArTail()
        {
            _arTailCts?.Cancel();
            _arTailCts = null;
        }

        /// <summary>关掉 A 区当前位置的按需读窗口：到位/流程收口时调，失败只记日志。</summary>
        protected void StopArWatch()
        {
            try
            {
                if (!Core.ArRead("stop", out var why) && !string.IsNullOrEmpty(why))
                    UiLog("关闭当前位置读取失败：" + why);
            }
            catch (Exception ex)
            {
                UiLog("关闭当前位置读取异常：" + ex.Message);
            }
        }

        /// <summary>进入“等待选择”步：挂握手对象，再让页面弹窗。</summary>
        protected void StartChoice()
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (State.Mu)
            {
                State.ChoiceTcs = tcs;
                State.ChoiceActive = true;
                State.ChoiceOrigin = false;
                State.ChoiceStop = false;
            }
            _choiceTcs = tcs;
            try { ChoiceRequested?.Invoke(); }
            catch { /* 弹窗失败不影响流程 */ }
        }

        /// <summary>这一拍操作员点了没有；choice 给出选的是哪一路，由调用方决定往哪走。</summary>
        protected bool ChoiceUp(out CalChoice choice)
        {
            choice = CalChoice.ContinueHeat;
            var tcs = _choiceTcs;
            if (tcs is null || !tcs.Task.IsCompleted) return false;
            lock (State.Mu)
            {
                choice = State.ChoiceStop ? CalChoice.Stop
                       : State.ChoiceOrigin ? CalChoice.Origin
                       : CalChoice.ContinueHeat;
                State.ChoiceOrigin = false;
                State.ChoiceStop = false;
                State.ChoiceActive = false;
                State.ChoiceTcs = null;
            }
            _choiceTcs = null;
            return true;
        }

        // =====================================================================
        // 段（试验数据）的开与关：全部在后台线程里，UI 只收结果
        // =====================================================================

        private void StartSegment(string segment, bool thermoAverage)
        {
            _sink.BeginSegment(segment, thermoAverage);
            Bridge.SetCapture(true);
            _out2Prev = SnapshotFlag("out2");

            _noteBuf.Clear(); _avgBuf.Clear(); _rowBuf.Clear();
            _noteBuf.Add(new FlowNotePacket("—— " + Localization.Lang.Translate(segment) + " ——", true));
            _noteBuf.Add(new FlowNotePacket(
                $"{FlowDefinitions.StepNameAt(Def, _enteredStep)}：开始按秒记录试验数据。"
                + (thermoAverage ? "本段算热电偶平均值（满 120 秒才结算，不足 120 秒不出值）。" : "本段只记数据，不算热电偶平均值。"), false));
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
            _rowBuf.Clear(); _avgBuf.Clear(); _noteBuf.Clear();
            _sink.EndSegment(_rowBuf);
            if (!string.IsNullOrEmpty(log)) _noteBuf.Add(new FlowNotePacket(log!, false));
            Publish();
            Bridge.SetCapture(false);
        }

        private void Publish()
        {
            if (_rowBuf.Count > 0) Bridge.PublishRows(FlowId, _rowBuf);
            if (_avgBuf.Count > 0) Bridge.PublishAverages(FlowId, _avgBuf);
            if (_noteBuf.Count > 0) Bridge.PublishNotes(FlowId, _noteBuf);
            _rowBuf.Clear(); _avgBuf.Clear(); _noteBuf.Clear();
        }

        // =====================================================================
        // 收口用的小事（日志 / 回读灯 / 停止），一律回 UI 线程
        // =====================================================================

        internal void UiLog(string text)
        {
            var app = Application.Current;
            if (app is null || app.Dispatcher.CheckAccess())
            {
                Status.AppendLog(text);
                return;
            }
            app.Dispatcher.BeginInvoke(new Action(() => Status.AppendLog(text)));
        }

        private void ShowMessage(string text)
        {
            var app = Application.Current;
            if (app is null) return;
            app.Dispatcher.BeginInvoke(new Action(() => AppHost.Current.Nav.Host?.ShowMessage(text)));
        }

        private void ArmWatch(string act)
        {
            var app = Application.Current;
            if (app is null || app.Dispatcher.CheckAccess())
            {
                Watch.ArmModeWatch(act);
                return;
            }
            app.Dispatcher.BeginInvoke(new Action(() => Watch.ArmModeWatch(act)));
        }

        private void ClearWatch()
        {
            var app = Application.Current;
            if (app is null || app.Dispatcher.CheckAccess())
            {
                Watch.ClearModeWatch();
                return;
            }
            app.Dispatcher.BeginInvoke(new Action(() => Watch.ClearModeWatch()));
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
                var result = Core.SubmitActionAsync("STOP_TEST", null, StopTimeoutMs).GetAwaiter().GetResult();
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
            var snapshot = Bridge.LatestSnapshot;
            if (snapshot is null || snapshot.Value.ValueKind != JsonValueKind.Object) return false;
            if (!snapshot.Value.TryGetProperty(channel, out var v)) return false;
            return v.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.Number => v.GetDouble() != 0,
                _ => false
            };
        }
    }
}
