// =============================================================================
// 流程执行器（原 TestFlowEngine.cs 的一部分，2026-12-14 拆出）
//
// 只干“往下跑”：等待、下发动作、等 DM0024 到位、停止指令、收口写日志与触发报告。
// 状态全部读写 FlowState；步骤表全部来自 FlowDefinitions；本类自己不留状态。
// =============================================================================
using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using WpfAppUI.Interop;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Services
{
    internal sealed class FlowRunner
    {
        private readonly CoreApi _core;
        private readonly CoreBridge _bridge;
        private readonly ConditionsViewModel _cond;
        private readonly FlowRowsViewModel _flows;
        private readonly StatusBarViewModel _status;
        private readonly ModeWatchViewModel _watch;
        private readonly FlowState _state;

        internal FlowRunner(CoreApi core, CoreBridge bridge, ConditionsViewModel cond,
                            FlowRowsViewModel flows, StatusBarViewModel status,
                            ModeWatchViewModel watch, FlowState state)
        {
            _core = core;
            _bridge = bridge;
            _cond = cond;
            _flows = flows;
            _status = status;
            _watch = watch;
            _state = state;
        }

        internal ConditionsViewModel Cond => _cond;

        /// <summary>走到“等待选择”步时触发（后台线程），页面订阅后弹窗问。</summary>
        internal event Action? ChoiceRequested;

        /// <summary>START_TEST 是纯内存动作（不碰串口），走同步路径直接在调用线程上做完。</summary>
        internal bool StartSession(string flowId, out string detail)
            => _core.Action("START_TEST", new { flow = flowId }, out detail);

        internal Task PostRun(TestFlowDefinition def, CancellationToken token)
            => Task.Run(() => RunAsync(def, token));

        /// <summary>人工放行：回读位不会因为人工确认变亮，状态栏同步改成“已人工确认到位”。</summary>
        internal void MarkManualArrival(string stepName)
        {
            UiLog("人工确认到位，继续下一步：" + stepName);
            _watch.MarkModeAckManual();
        }

        internal void LogContinueHeat() => UiLog("选择：继续热流校准");
        internal void LogChooseOrigin() => UiLog("选择：回原点（跳过热流段，直接执行停止 / 回原点）");

        /// <summary>“等待选择”步的握手：谁先到谁定，超时/取消按取消走。</summary>
        internal async Task<bool> WaitChoiceAsync(CancellationToken token)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_state.Mu)
            {
                _state.ChoiceTcs = tcs;
                _state.ChoiceActive = true;
                _state.ChoiceOrigin = false;
            }
            var reg = token.Register(() => tcs.TrySetCanceled(token));
            try
            {
                try { ChoiceRequested?.Invoke(); }
                catch { /* 弹窗失败不影响流程本身 */ }
                return await tcs.Task;
            }
            finally
            {
                reg.Dispose();
                lock (_state.Mu)
                {
                    _state.ChoiceActive = false;
                    _state.ChoiceTcs = null;
                }
            }
        }

        private int VmSeconds(string which) => which switch
        {
            "preheat" => Math.Clamp(_cond.PreheatSeconds, 0, 36000),
            "temp" => Math.Clamp(_cond.TempHoldSeconds, 0, 36000),
            "heat" => Math.Clamp(_cond.HeatHoldSeconds, 0, 36000),
            "sample" => Math.Clamp(_cond.SampleSeconds, 0, 36000),
            _ => 0
        };

        private async Task RunAsync(TestFlowDefinition def, CancellationToken token)
        {
            try
            {
                for (var i = 1; i < def.Steps.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var step = def.Steps[i];
                    _state.EnterStep(i + 1);
                    UiLog($"流程 {def.Id} 第 {i + 1}/{def.Steps.Count} 步：{step.Name}");

                    if (step.WaitTestMinutes)
                    {
                        var minutes = _cond.TestMinutes > 0 ? _cond.TestMinutes : 5;
                        _state.BeginWait(TimeSpan.FromMinutes(minutes).Ticks / TimeSpan.TicksPerMillisecond);
                        await Task.Delay(TimeSpan.FromMinutes(minutes), token);
                    }
                    else if (step.WaitCalPreBurn)
                    {
                        // 合并流程只有一个预燃等待，整条流程共用页面上的 CalPreBurnSeconds。
                        var seconds = Math.Max(0, _cond.CalPreBurnSeconds);
                        _state.BeginWait(seconds * 1000L);
                        await Task.Delay(TimeSpan.FromSeconds(seconds), token);
                    }
                    else if (step.WaitCalBurn)
                    {
                        var seconds = Math.Max(0, _cond.CalBurnSeconds);
                        _state.BeginWait(seconds * 1000L);
                        await Task.Delay(TimeSpan.FromSeconds(seconds), token);
                    }
                    else if (step.WaitCalBurnHeat)
                    {
                        var seconds = Math.Max(0, _cond.HeatBurnSeconds);
                        _state.BeginWait(seconds * 1000L);
                        await Task.Delay(TimeSpan.FromSeconds(seconds), token);
                    }
                    else if (step.WaitChoice)
                    {
                        // 热电偶段烧完，停下来等人选：继续热流校准 / 回原点。
                        // 选继续就往下跑热流段；选回原点就把 i 挪到最后一步之前，
                        // 循环 i++ 后正好落到“停止 / 回原点 001F”，按正常流程走完。
                        var go = await WaitChoiceAsync(token);
                        if (!go) throw new OperationCanceledException(token);
                        bool origin;
                        lock (_state.Mu) { origin = _state.ChoiceOrigin; _state.ChoiceOrigin = false; }
                        if (origin) i = def.Steps.Count - 2;
                    }
                    else if (!string.IsNullOrEmpty(step.WaitVmSeconds))
                    {
                        var seconds = VmSeconds(step.WaitVmSeconds!);
                        _state.BeginWait(seconds * 1000L);
                        if (seconds > 0) await Task.Delay(TimeSpan.FromSeconds(seconds), token);
                    }
                    else if (step.WaitMs > 0)
                    {
                        _state.BeginWait(step.WaitMs);
                        await Task.Delay(step.WaitMs, token);
                    }

                    if (!string.IsNullOrWhiteSpace(step.Action))
                    {
                        var act = step.Action!;
                        var result = await _core.SubmitActionAsync(act, null, 15000);
                        if (!result.Ok)
                        {
                            // 流程可能在后台跑、操作员已切到别的页：失败结论同时亮到状态栏。
                            AppHost.Current.Nav.Host?.ShowMessage($"流程第 {i + 1} 步动作 {act} 失败：{result.Detail}");
                            throw new InvalidOperationException($"动作 {act} 失败：{result.Detail}");
                        }
                        // 下发成功才登记“该等哪个回读灯”（失败不登记，免得把“没发出去”显示成“未到位”）。
                        ArmModeWatch(act);
                    }

                    if (!string.IsNullOrWhiteSpace(step.Gate))
                    {
                        await WaitGateAsync(step, token);
                    }
                }

                _state.SetPhase(TestFlowPhase.Done, "");
                lock (_state.Mu) { _state.Step = def.Steps.Count; }
                UiLog($"流程完成：{def.Title}");
            }
            catch (OperationCanceledException)
            {
                _state.SetPhase(TestFlowPhase.Stopping);
                UiLog($"流程已停止：{def.Title}");
                await StopDeviceAsync();
                _state.SetPhase(TestFlowPhase.Stopped);
            }
            catch (Exception ex)
            {
                _state.SetPhase(TestFlowPhase.FatalStop, ex.Message);
                UiLog($"流程异常停止：{ex.Message}");
                await StopDeviceAsync();
            }
            finally
            {
                _state.FreezeElapsed();
                // 流程收口后不再盯模式字：否则 STOP_TEST 把 DM0024 打回 0，
                // 状态栏会一直挂着“已下发 · 回读未到位 xx s”。
                ClearWatch();
                TriggerReport();
            }
        }

        private async Task WaitGateAsync(TestFlowStep step, CancellationToken token)
        {
            lock (_state.Mu) { _state.GateActive = true; _state.ManualArrival = false; }
            try
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    lock (_state.Mu) if (_state.ManualArrival) return;

                    var snapshot = _bridge.LatestSnapshot;
                    if (GateIsOn(snapshot, step.Gate!)) return;
                    await Task.Delay(250, token);
                }
            }
            finally
            {
                lock (_state.Mu) { _state.GateActive = false; _state.ManualArrival = false; }
            }
        }

        private static bool GateIsOn(JsonElement? snapshot, string channel)
        {
            if (snapshot is null || snapshot.Value.ValueKind != JsonValueKind.Object) return false;
            if (!snapshot.Value.TryGetProperty(channel, out var v)) return false;
            return v.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.Number => v.GetDouble() != 0,
                _ => false
            };
        }

        /// <summary>
        /// 停止指令走提交路径（DevBus 安全队列，排在所有普通写之前）。
        /// 超时只给 300 ms：这一帧正常几十毫秒就回来，等太久只会让界面误以为"已经停了"。
        /// 失败不再静默：原因写进界面日志（同时落 ui_*.log），由人工确认设备实际状态。
        /// </summary>
        private async Task StopDeviceAsync()
        {
            const int StopTimeoutMs = 300;
            try
            {
                var result = await _core.SubmitActionAsync("STOP_TEST", null, StopTimeoutMs);
                if (!result.Ok)
                {
                    UiLog($"停止指令下发失败：{result.Detail}——设备可能仍在运行，请现场确认急停/实际状态。");
                }
            }
            catch (Exception ex)
            {
                // 停止本身失败时流程状态仍要收口，但必须留痕，不能让界面显示"已停止"了事。
                UiLog($"停止指令异常：{ex.Message}——设备可能仍在运行，请现场确认急停/实际状态。");
            }
        }

        private void TriggerReport()
        {
            var app = Application.Current;
            if (app is null)
            {
                if (_flows.ReportArmed) AppHost.Current.Saver.OnRunStopped("流程结束");
                return;
            }
            app.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_flows.ReportArmed) AppHost.Current.Saver.OnRunStopped("流程结束");
            }));
        }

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

        /// <summary>动作下发成功后告诉界面“该开始等哪个回读灯”；跨线程一律回 UI 线程。</summary>
        private void ArmModeWatch(string act)
        {
            var app = Application.Current;
            if (app is null || app.Dispatcher.CheckAccess())
            {
                _watch.ArmModeWatch(act);
                return;
            }
            app.Dispatcher.BeginInvoke(new Action(() => _watch.ArmModeWatch(act)));
        }

        private void ClearWatch()
        {
            var app = Application.Current;
            if (app is null || app.Dispatcher.CheckAccess())
            {
                _watch.ClearModeWatch();
                return;
            }
            app.Dispatcher.BeginInvoke(new Action(() => _watch.ClearModeWatch()));
        }
    }
}
