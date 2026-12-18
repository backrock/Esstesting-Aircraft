// =============================================================================
// ModeWatchViewModel：模式字（0096/0097/0098）下发后的“回读到位”跟踪
//   点过 MODE_TEMP_CAL / MODE_HEAT_CAL / MODE_SAMPLE_TEST 之后由界面自己计秒：
//     wait → ok / late（XAML 按 ModeWatchState 上色），“manual” 表示人工确认到位。
//   到位就绿；超 ModeAckTimeoutSec 只变红并提示查联锁，程序绝不补发任何帧。
//   回读位（AckTemp/AckHeat/AckSample）来自 StatusBarViewModel（只读）。
// =============================================================================
using System;

namespace WpfAppUI.ViewModels
{
    public sealed class ModeWatchViewModel : NotifyVm
    {
        /// <summary>下发后等回读的上限（秒），超了只提示，不补发。</summary>
        public const int AckTimeoutSec = 60;

        private readonly StatusBarViewModel _status;

        public ModeWatchViewModel(StatusBarViewModel status) => _status = status;

        private string _modeWatchText = Localization.Lang.IsEnglish
            ? "Read-back: waiting for the mode word"
            : "回读：等待下发模式字";
        public string ModeWatchText { get => _modeWatchText; set => Set(ref _modeWatchText, value); }

        private string _modeWatchState = "idle";   // idle / wait / ok / late（XAML 按它上色）
        public string ModeWatchState { get => _modeWatchState; set => Set(ref _modeWatchState, value); }

        private string _watchKey = "";
        private DateTime _watchAt = DateTime.MinValue;

        // 语言切换时不用重建：标签每次现算，下一个 tick 就跟着变。
        private string WatchLabel()
        {
            var en = Localization.Lang.IsEnglish;
            switch (_watchKey)
            {
                case "temp": return en ? "Temperature calibration" : "温度校准";
                case "heat": return en ? "Heat-flux calibration" : "热流校准";
                case "sample": return en ? "Sample test" : "样品测试";
                default: return "";
            }
        }

        /// <summary>模式字下发成功后调用：开始计秒，等 DM0018 对应灯亮。</summary>
        public void ArmModeWatch(string act)
        {
            string key;
            switch (act.Trim().ToUpperInvariant())
            {
                case "MODE_TEMP_CAL": key = "temp"; break;
                case "MODE_HEAT_CAL": key = "heat"; break;
                case "MODE_SAMPLE_TEST": key = "sample"; break;
                default: return;
            }
            _watchKey = key;
            _watchAt = DateTime.Now;
            ModeWatchState = "wait";
            TickModeWatch();
        }

        /// <summary>人工放行（DM0018 等不到位时点“标记已到位”）：状态栏改成人工确认，别再红着报未到位。</summary>
        public void MarkModeAckManual()
        {
            if (_watchKey.Length == 0) return;
            ModeWatchState = "manual";
            var label = WatchLabel();
            ModeWatchText = Localization.Lang.IsEnglish
                ? $"{label} arrival confirmed manually"
                : $"{label} 已人工确认到位";
        }

        /// <summary>流程结束 / 停止 / 超时收口：停止盯模式字，避免结束后继续报“未到位”。</summary>
        public void ClearModeWatch()
        {
            _watchKey = "";
            _watchAt = DateTime.MinValue;
            ModeWatchState = "idle";
            ModeWatchText = Localization.Lang.IsEnglish
                ? "Read-back: waiting for the mode word"
                : "回读：等待下发模式字";
        }

        /// <summary>每个快照 tick 调一次。只读 DM0018 的三个灯，不产生任何写动作。</summary>
        public void TickModeWatch()
        {
            // 空闲态也每 tick 刷新一次：切换中英文后这句提示要立刻跟着变。
            if (_watchKey.Length == 0)
            {
                var idle = Localization.Lang.IsEnglish
                    ? "Read-back: waiting for the mode word"
                    : "回读：等待下发模式字";
                if (ModeWatchText != idle) ModeWatchText = idle;
                return;
            }
            // 人工放行过就定住：回读位不会亮，但人已经确认，不能再刷成“未到位”。
            if (ModeWatchState == "manual")
            {
                ModeWatchText = Localization.Lang.IsEnglish
                    ? $"{WatchLabel()} arrival confirmed manually"
                    : $"{WatchLabel()} 已人工确认到位";
                return;
            }
            // 已经到位过就定住，别因为后面 STOP_TEST 把灯打回 0 又报“未到位”。
            if (ModeWatchState == "ok")
            {
                var secOk = (int)Math.Max(0, (DateTime.Now - _watchAt).TotalSeconds);
                var lblOk = WatchLabel();
                ModeWatchText = Localization.Lang.IsEnglish
                    ? $"{lblOk} ack confirmed · {secOk}s"
                    : $"{lblOk} 回读已到位 · 用时 {secOk}s";
                return;
            }
            var on = _watchKey == "temp" ? _status.AckTemp : _watchKey == "heat" ? _status.AckHeat : _status.AckSample;
            var sec = (int)Math.Max(0, (DateTime.Now - _watchAt).TotalSeconds);
            var en = Localization.Lang.IsEnglish;
            var label = WatchLabel();
            if (on)
            {
                ModeWatchState = "ok";
                ModeWatchText = en
                    ? $"{label} ack confirmed · {sec}s"
                    : $"{label} 回读已到位 · 用时 {sec}s";
                return;
            }
            if (sec >= AckTimeoutSec)
            {
                ModeWatchState = "late";
                ModeWatchText = en
                    ? $"{label} dispatched {sec}s ago, still not acknowledged (check PLC interlocks; no auto resend)"
                    : $"{label} 已下发 {sec}s 仍未到位（查 PLC 联锁；程序不会自动补发）";
                return;
            }
            ModeWatchState = "wait";
            ModeWatchText = en
                ? $"{label} dispatched · not acknowledged {sec}s (limit {AckTimeoutSec}s)"
                : $"{label} 已下发 · 回读未到位 {sec}s（上限 {AckTimeoutSec}s）";
        }
    }
}
