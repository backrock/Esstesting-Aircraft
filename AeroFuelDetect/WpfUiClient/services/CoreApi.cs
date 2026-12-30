using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WpfAppUI.Services
{
    /// <summary>
    /// Direct in-process calls into CommonLib.dll.
    /// There is no service process, no named pipe and no subscribe/publish: the WPF
    /// process loads the DLL and calls these functions, which own the serial ports,
    /// the PLC protocol, the test state machine and logging.
    /// </summary>
    public sealed class CoreApi
    {
        private const int BufSize = 1024 * 1024;   // snapshot + log ring fit easily
        private readonly object _callQueueLock = new();
        private Task _lastQueuedCall = Task.CompletedTask;
        private readonly object _commandLock = new();
        private bool _commandActive;
        private bool _safetyCommandActive;

        /// <summary>
        /// Admits at most one ordinary UI command and one safety command. Rejected
        /// commands never enter the native-call queue; one safety command may be
        /// admitted while an ordinary command is active.
        /// </summary>
        public IDisposable? TryAcquireCommandSlot(bool safetyCommand = false)
        {
            lock (_commandLock)
            {
                if (safetyCommand)
                {
                    if (_safetyCommandActive) return null;
                    _safetyCommandActive = true;
                }
                else
                {
                    if (_commandActive || _safetyCommandActive) return null;
                    _commandActive = true;
                }
                return new CommandSlot(this, safetyCommand);
            }
        }

        private sealed class CommandSlot : IDisposable
        {
            private readonly CoreApi _owner;
            private readonly bool _safetyCommand;
            private int _disposed;

            public CommandSlot(CoreApi owner, bool safetyCommand)
            {
                _owner = owner;
                _safetyCommand = safetyCommand;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                lock (_owner._commandLock)
                {
                    if (_safetyCommand) _owner._safetyCommandActive = false;
                    else _owner._commandActive = false;
                }
            }
        }

        /// <summary>Runs native API calls in request order, away from the WPF dispatcher.</summary>
        public Task<T> RunAsync<T>(Func<T> call)
        {
            lock (_callQueueLock)
            {
                var next = _lastQueuedCall.ContinueWith(
                    _ => call(),
                    CancellationToken.None,
                    TaskContinuationOptions.None,
                    TaskScheduler.Default);
                _lastQueuedCall = next;
                return next;
            }
        }

        [DllImport("CommonLib.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern int Core_Start(string cfgPath);

        [DllImport("CommonLib.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void Core_Stop();

        [DllImport("CommonLib.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int Core_IsRunning();

        [DllImport("CommonLib.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern IntPtr Core_LastError();

        [DllImport("CommonLib.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern int Core_GetSnapshot(StringBuilder outJson, int outCap);

        [DllImport("CommonLib.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern int Core_GetState(StringBuilder outJson, int outCap);

        [DllImport("CommonLib.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern int Core_GetLogs(long sinceId, StringBuilder outJson, int outCap);

        [DllImport("CommonLib.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern int Core_Action(string act, string? argsJson, StringBuilder outJson, int outCap);

        // A 区当前位置（只读）：mode = once / start / stop。走设备总线 P3 低优先级，
        // 只在定位/回原点成功后或人工点按钮时才发帧。
        [DllImport("CommonLib.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern int Core_ArRead(string mode, StringBuilder outJson, int outCap);

        // 提交路径：Core_Submit 只分配槽 + 入队，立刻返回 token（0 = 被拒）；
        // Core_TakeResult 0 = 取到 / 1 = 还没好 / 2 = 失效；Core_AbandonResult 放弃。
        [DllImport("CommonLib.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern long Core_Submit(string act, string? argsJson);

        [DllImport("CommonLib.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern int Core_TakeResult(uint token, StringBuilder outJson, int outCap);

        [DllImport("CommonLib.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int Core_AbandonResult(uint token);

        /// <summary>提交动作的默认等待上限（L1 帧级最长 2.5 s + 前面最多两三条排队）。</summary>
        public const int DefaultSubmitTimeoutMs = 30000;

        /// <summary>
        /// 下发成功的广播：设备应答 ok 才触发，参数是动作名（MODE_TEMP_CAL / STOP_TEST 这类）。
        /// 订阅方（定位页的目标位置）只认自己关心的那几条动作，其余动作名直接忽略。
        /// 触发线程＝调用下发的那条线程（异步下发常在后台线程），订阅方要自己回 UI 线程再改绑定值。
        /// </summary>
        public event Action<string>? ActionSent;

        /// <summary>
        /// 提交语义：分配槽、入队、立刻返回；本方法只在自己的调用线程上按 token 轮询结果槽，
        /// 不阻塞 UI（轮询间隔 20 ms，靠 await Task.Delay）。
        /// 超时后 Core_AbandonResult，之后迟到的设备写入会被代数校验丢掉，不会串到别人。
        /// </summary>
        public async Task<(bool Ok, string Detail)> SubmitActionAsync(
            string act, object? args, int timeoutMs = DefaultSubmitTimeoutMs)
        {
            var argsJson = args is null ? null : JsonSerializer.Serialize(args);
            var token = Core_Submit(act, argsJson);
            if (token == 0)
            {
                var why = LastError();
                return (false, string.IsNullOrEmpty(why) ? "提交被拒（队列满或引擎未启动）" : why);
            }

            var started = Environment.TickCount64;
            var sb = new StringBuilder(BufSize);
            while (Environment.TickCount64 - started < timeoutMs)
            {
                var rc = Core_TakeResult((uint)token, sb, BufSize);
                if (rc == 0)
                {
                    var submitted = ParseSubmittedResult(sb.ToString());
                    // 只有设备应答成功才广播；失败的动作不能让订阅方把目标位置改成没走成的坐标。
                    if (submitted.Ok) ActionSent?.Invoke(act);
                    return submitted;
                }
                if (rc == 2) return (false, "结果已失效（任务被取消或引擎已停止）");
                await Task.Delay(20).ConfigureAwait(false);
            }
            Core_AbandonResult((uint)token);
            return (false, $"等待设备结果超时（{timeoutMs} ms）");
        }

        private static (bool Ok, string Detail) ParseSubmittedResult(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return (false, "结果为空");
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                var ok = root.TryGetProperty("ok", out var o) && o.ValueKind == JsonValueKind.True;
                var detail = ExtractString(json, "detail");
                var tx = ExtractString(json, "tx").Trim();
                var end = ExtractString(json, "end").Trim();
                if (ok && tx.Length > 0) detail = $"{detail} tx={tx} end={end}".Trim();
                else if (!ok && end.Length > 0) detail = $"{detail} end={end}".Trim();
                if (string.IsNullOrEmpty(detail)) detail = ok ? "已下发" : "下发失败（设备未应答）";
                return (ok, detail);
            }
            catch (JsonException)
            {
                return (false, "结果解析失败：" + json);
            }
        }

        // 报告 / Excel 全归 WPF：C++ 不再有报告 CSV 接口。
        public bool IsRunning => Core_IsRunning() != 0;

        public string LastError()
        {
            var p = Core_LastError();
            return p == IntPtr.Zero ? "" : Marshal.PtrToStringAnsi(p) ?? "";
        }

        public bool Start(string cfgPath, out string error)
        {
            var rc = Core_Start(cfgPath ?? "");
            error = rc == 0 ? "" : LastError();
            return rc == 0;
        }

        public void Stop() => Core_Stop();

        /// <summary>
        /// 取采集样本：返回的是<b>数组</b>——一次把 DLL 里"待取"的帧全部取走并清空，
        /// 一帧时长度 1，没新帧时长度 0（绝对不在调用线程上等设备）。
        /// 只允许多一个消费者（UI 的 PullAsync）；诊断工具走的是同一个接口，不要同时跑。
        /// </summary>
        public JsonElement? Samples() => Parse(Core_GetSnapshot);
        public JsonElement? State() => Parse(Core_GetState);

        public (string[] Lines, long Cursor) Logs(long since)
        {
            var data = Parse((sb, cap) => Core_GetLogs(since, sb, cap));
            if (data is null) return (Array.Empty<string>(), since);

            long cursor = data.Value.TryGetProperty("cursor", out var c) && c.ValueKind == JsonValueKind.Number
                ? c.GetInt64() : since;
            var list = new System.Collections.Generic.List<string>();
            if (data.Value.TryGetProperty("lines", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in arr.EnumerateArray())
                {
                    if (e.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                        list.Add(t.GetString() ?? "");
                }
            }
            return (list.ToArray(), cursor);
        }

        /// <summary>
        /// A 区当前位置的开关：once = 读一次，start = 开窗口，stop = 关窗口。
        /// 只改设备侧状态，不阻塞等结果；失败原因写进 detail 由调用方决定要不要提示。
        /// </summary>
        public bool ArRead(string mode, out string detail)
        {
            var sb = new StringBuilder(1024);
            var rc = Core_ArRead(mode ?? "once", sb, sb.Capacity);
            detail = rc == 0 ? "" : (LastError() is { Length: > 0 } e ? e : $"ar_read rc={rc}");
            return rc == 0;
        }

        /// <summary>Sends one named action; returns whether the DLL accepted it.</summary>
        public bool Action(string act, object? args, out string detail)
        {
            // “该等哪个回读灯”属界面状态，由调用方（持有 StatusBarModel 的一层）自己登记，
            // 这层只管把动作发出去，不再反向依赖 UI。
            var actionAccepted = CallWithAct(act,
                args is null ? null : JsonSerializer.Serialize(args),
                (sb, cap, a) => Core_Action(act, a, sb, cap),
                out detail);
            // 同步下发成功也广播一次：与 SubmitActionAsync 走同一条口径，订阅方不必分辨调用入口。
            if (actionAccepted) ActionSent?.Invoke(act);
            return actionAccepted;
        }

        // ---- 自动化流程已从 C++ 侧移除：流程由 WPF/单片机维护，不再有 Core_Auto* 导出 ----

        private static string ExtractError(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return "";
            return ExtractString(json, "message") is { Length: > 0 } m ? m : ExtractString(json, "error");
        }

        private static string ExtractString(string json, string name)
        {
            if (string.IsNullOrWhiteSpace(json)) return "";
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String)
                    return e.GetString() ?? "";
            }
            catch (JsonException)
            {
            }
            return "";
        }

        /// <summary>
        /// C++ 侧统一错误码：{ok:false, code:"E_...", message:"..."}。优先显示 message，再带 code；
        /// 拿不到结构化内容时退回 rc。
        /// </summary>
        private static string FailureText(string json, int rc, string fallbackPrefix)
        {
            var msg = ExtractError(json);
            var code = ExtractString(json, "code");
            if (!string.IsNullOrEmpty(msg))
                return string.IsNullOrEmpty(code) ? msg : $"{msg} [{code}]";
            return string.IsNullOrEmpty(code) ? $"{fallbackPrefix} rc={rc}" : $"{fallbackPrefix} rc={rc} [{code}]";
        }

        // ---------------------------------------------------------------- plumbing

        private static JsonElement? Parse(Func<StringBuilder, int, int> call)
        {
            var sb = new StringBuilder(BufSize);
            var rc = call(sb, BufSize);
            if (rc != 0) return null;
            return UnwrapData(sb.ToString());
        }

        private static JsonElement? UnwrapData(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (!root.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True) return null;
                if (!root.TryGetProperty("data", out var data)) return null;
                return data.Clone();
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static bool CallWithAct(string act, string? argsJson,
                                        Func<StringBuilder, int, string?, int> call, out string detail)
        {
            var sb = new StringBuilder(BufSize);
            var rc = call(sb, BufSize, argsJson);
            var data = rc == 0 ? UnwrapData(sb.ToString()) : null;
            detail = rc != 0 ? FailureText(sb.ToString(), rc, $"{act} 调用失败") : ExtractDetail(data);
            return rc == 0 && data is not null && !IsFalse(data, "ok");
        }

        private static bool IsFalse(JsonElement? data, string name)
        {
            if (data is null || data.Value.ValueKind != JsonValueKind.Object) return false;
            return data.Value.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.False;
        }

        private static string ExtractDetail(JsonElement? data)
        {
            if (data is null) return "";
            if (data.Value.ValueKind == JsonValueKind.Object &&
                data.Value.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.String)
                return d.GetString() ?? "";
            return "";
        }
    }
}
