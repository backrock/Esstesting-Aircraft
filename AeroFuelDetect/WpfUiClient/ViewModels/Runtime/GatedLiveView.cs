using System;
using System.ComponentModel;
using System.Windows.Threading;

namespace WpfAppUI.ViewModels
{
    /// <summary>
    /// “读取设备数据”那块的显示闸门：只有本页这条试验在跑（Running / Stopping）才透出实时值，
    /// 别的试验在跑或者没跑，一律显示 "--"。避免热电偶页/热流页显示的是样品测试的温度，
    /// 也避免同一块里一半有值一半是 "--"。
    /// </summary>
    public sealed class GatedLiveView : INotifyPropertyChanged
    {
        private const string Blank = "--";

        private readonly LiveValuesViewModel _live;
        private readonly Func<bool> _open;
        private readonly DispatcherTimer _timer;
        private bool _on;

        public GatedLiveView(LiveValuesViewModel live, Func<bool> open)
        {
            _live = live;
            _open = open;
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += (_, _) => Sync();
            _timer.Start();
        }

        private void Sync()
        {
            var on = _open();
            if (on == _on) return;
            _on = on;
            // 一次刷全部，省得十个属性逐个挂事件。
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }

        public string PressureDisplay => _on ? _live.PressureDisplay : Blank;
        public string FluidTempDisplay => _on ? _live.FluidTempDisplay : Blank;
        public string FlowDisplay => _on ? _live.FlowDisplay : Blank;
        public string T1Display => _on ? _live.T1Display : Blank;
        public string T2Display => _on ? _live.T2Display : Blank;
        public string T3Display => _on ? _live.T3Display : Blank;
        public string T4Display => _on ? _live.T4Display : Blank;
        public string T5Display => _on ? _live.T5Display : Blank;
        public string T6Display => _on ? _live.T6Display : Blank;
        public string T7Display => _on ? _live.T7Display : Blank;

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
