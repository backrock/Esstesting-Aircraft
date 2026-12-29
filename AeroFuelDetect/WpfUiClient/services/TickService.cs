// =============================================================================
// TickService：全局 1 秒心跳（多个控件只要"每秒刷一下"时共用这一个定时器）
//
// 原来有五个各自独立的 1 秒 DispatcherTimer：流程进度卡、门控实时值、段头信息、
// 试验列表的"进行中时长"、通讯诊断的三态灯。它们的节拍都是 1 秒、都在 UI 线程，
// 分开跑只是多几次定时器唤醒与回调派发，没有任何好处。
//
// 用法：在 Loaded 里 Subscribe(OnTick)，在 Unloaded / Dispose 里释放返回的 token；
// 没人订阅时定时器自动停，不会空转。回调里如果要退订，删的是快照，Pump 循环不受影响。
// =============================================================================
using System;
using System.Collections.Generic;
using System.Windows.Threading;

namespace WpfAppUI.Services
{
    public sealed class TickService
    {
        public static TickService Current { get; } = new();

        private readonly DispatcherTimer _timer;
        private readonly List<Action> _handlers = new();
        private Action[] _snapshot = Array.Empty<Action>();

        private TickService()
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += (_, _) => Pump();
        }

        public IDisposable Subscribe(Action handler)
        {
            _handlers.Add(handler);
            _snapshot = _handlers.ToArray();
            if (!_timer.IsEnabled) _timer.Start();
            return new Token(this, handler);
        }

        private void Unsubscribe(Action handler)
        {
            if (!_handlers.Remove(handler)) return;
            _snapshot = _handlers.ToArray();
            if (_handlers.Count == 0) _timer.Stop();
        }

        private void Pump()
        {
            // 用快照遍历：回调里退订/新订阅都不会破坏这次遍历，也不会每拍分配。
            var list = _snapshot;
            for (var i = 0; i < list.Length; i++)
            {
                try { list[i](); }
                catch (Exception ex) { AppHost.Current.Status.AppendLog("心跳回调异常：" + ex.Message); }
            }
        }

        private sealed class Token : IDisposable
        {
            private TickService? _hub;
            private readonly Action _handler;
            public Token(TickService hub, Action handler) { _hub = hub; _handler = handler; }
            public void Dispose()
            {
                var hub = _hub;
                _hub = null;
                hub?.Unsubscribe(_handler);
            }
        }
    }
}
