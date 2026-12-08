using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WpfAppUI.Interop
{
    /// <summary>
    /// Direct in-process calls into CommonLib.dll.
    /// There is no service process, no named pipe and no subscribe/publish: the WPF
    /// process loads the DLL and calls these functions, which own the serial ports,
    /// the PLC protocol, the test state machine and logging.
    /// </summary>
    public static class CoreApi
    {
        private const int BufSize = 1024 * 1024;   // snapshot + log ring fit easily
        private static readonly object CallQueueLock = new();
        private static Task _lastQueuedCall = Task.CompletedTask;
        private static readonly object CommandLock = new();
        private static bool _commandActive;
        private static bool _safetyCommandActive;

        /// <summary>
        /// Admits at most one ordinary UI command and one safety command. Rejected
        /// commands never enter the native-call queue; one safety command may be
        /// admitted while an ordinary command is active.
        /// </summary>
        public static IDisposable? TryAcquireCommandSlot(bool safetyCommand = false)
        {
            lock (CommandLock)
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
                return new CommandSlot(safetyCommand);
            }
        }

        private sealed class CommandSlot : IDisposable
        {
            private readonly bool _safetyCommand;
            private int _disposed;

            public CommandSlot(bool safetyCommand) => _safetyCommand = safetyCommand;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                lock (CommandLock)
                {
                    if (_safetyCommand) _safetyCommandActive = false;
                    else _commandActive = false;
                }
            }
        }

        /// <summary>Runs native API calls in request order, away from the WPF dispatcher.</summary>
        public static Task<T> RunAsync<T>(Func<T> call)
        {
            lock (CallQueueLock)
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
        private static extern int Core_GetConfig(StringBuilder outJson, int outCap);

        [DllImport("CommonLib.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern int Core_GetLogs(long sinceId, StringBuilder outJson, int outCap);

        [DllImport("CommonLib.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern int Core_Action(string act, string? argsJson, StringBuilder outJson, int outCap);

        [DllImport("CommonLib.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern int Core_StartTest(StringBuilder outJson, int outCap);

        [DllImport("CommonLib.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern int Core_StopTest(StringBuilder outJson, int outCap);

        [DllImport("CommonLib.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern int Core_SendPosition(string valuesJson, StringBuilder outJson, int outCap);

        // 报告 / Excel 全归 WPF：C++ 不再有报告 CSV 接口。
        public static bool IsRunning => Core_IsRunning() != 0;

        public static string LastError()
        {
            var p = Core_LastError();
            return p == IntPtr.Zero ? "" : Marshal.PtrToStringAnsi(p) ?? "";
        }

        public static bool Start(string cfgPath, out string error)
        {
            var rc = Core_Start(cfgPath ?? "");
            error = rc == 0 ? "" : LastError();
            return rc == 0;
        }

        public static void Stop() => Core_Stop();

        public static JsonElement? Snapshot() => Parse(Core_GetSnapshot);
        public static JsonElement? State() => Parse(Core_GetState);
        public static JsonElement? Config() => Parse(Core_GetConfig);

        public static (string[] Lines, long Cursor) Logs(long since)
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

        /// <summary>Sends one named action; returns whether the DLL accepted it.</summary>
        public static bool Action(string act, object? args, out string detail)
        {
            var ok = CallWithAct(act,
                args is null ? null : JsonSerializer.Serialize(args),
                (sb, cap, a) => Core_Action(act, a, sb, cap),
                out detail);
            // 下发成功后只登记"该等哪个回读灯"，界面据此显示提示；不重发、不补发。
            CoreBridge.NoteAction(act, ok);
            return ok;
        }

        public static bool StartTest(out string detail)
            => Call(sb => Core_StartTest(sb, BufSize), out detail);

        public static bool StopTest(out string detail)
            => Call(sb => Core_StopTest(sb, BufSize), out detail);

        public static bool SendPosition(string[] values, out string detail)
        {
            var json = JsonSerializer.Serialize(values);
            return Call(sb => Core_SendPosition(json, sb, BufSize), out detail);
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

        private static bool Call(Func<StringBuilder, int> call, out string detail)
        {
            var sb = new StringBuilder(BufSize);
            var rc = call(sb);
            var data = rc == 0 ? UnwrapData(sb.ToString()) : null;
            detail = rc != 0 ? FailureText(sb.ToString(), rc, "调用失败") : ExtractDetail(data);
            return rc == 0 && data is not null;
        }

        /// <summary>Same as Call but pulls data.path (the generated xlsx file).</summary>
        private static bool CallPath(Func<StringBuilder, int> call, out string path, out string detail)
        {
            var sb = new StringBuilder(BufSize);
            var rc = call(sb);
            var data = rc == 0 ? UnwrapData(sb.ToString()) : null;
            path = "";
            detail = rc != 0 ? FailureText(sb.ToString(), rc, "调用失败") : ExtractDetail(data);
            if (rc != 0 || data is null) return false;
            if (data.Value.ValueKind == JsonValueKind.Object &&
                data.Value.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String)
                path = p.GetString() ?? "";
            return true;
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
