// =============================================================================
// StatusBarViewModel：窗口底部状态栏 + 只读回读灯 + 界面日志
//   设备/流程状态：DeviceState / PlcEndCode / CsvPath / LabelRUN1 / Label2T0 / Label2T1
//   回读灯：AckTemp / AckHeat / AckSample（DM0018 三个到位灯，只显示不下发）、
//           Out1..3（DM001A，D0014~D0016 输出回读）
//   原始监视：StatusLimitText（DM0018）/ StatusOutText（DM001A）/ O2 / CO
//   通讯：ModbusOk / ModbusSimulateText
//   时间：ElapsedMs（快照来）→ ElapsedText / RemainingText（由界面自己算，C++ 不再算 remaining_ms）
//   日志：LogText（界面显示，最多 MaxLogLines 行）+ AppendLog（同步落盘到 Ui\logs\ui_yyyyMMdd.log）
//
// 时间显示依赖两个外部口径：样品段秒数（SampleSeconds）和分钟数（TestMinutes），
// 这两个归 ConditionsModel，构造时用取值函数传进来，避免 VM 之间互相 new。
// =============================================================================
using System;
using System.Text;

using WpfAppUI.Model;
namespace WpfAppUI.ViewModels
{
    public sealed class StatusBarViewModel : NotifyVm
    {
        private readonly ConditionsModel _cond;

        public StatusBarViewModel(ConditionsModel cond)
        {
            _cond = cond;
            // 样品段时长/分钟数改了：倒计时文字要立刻重算（原来在 setter 里直接发通知）。
            cond.DurationChanged += () => OnPropertyChanged(nameof(RemainingText));
        }

        // ---------------- status page (original AForm4) ----------------
        private string _label2T0 = "";
        public string Label2T0 { get => _label2T0; set => Set(ref _label2T0, value); }

        private string _label2T1 = "";
        public string Label2T1 { get => _label2T1; set => Set(ref _label2T1, value); }

        private string _plcEndCode = "";
        public string PlcEndCode { get => _plcEndCode; set => Set(ref _plcEndCode, value); }

        private string _deviceState = "未连接";
        /// <summary>设备状态串：显示时按当前语言翻。通讯建立后写进来的是已经翻好的串，
        /// 再翻一次查不到词条会原样返回，所以两种来源都安全。</summary>
        public string DeviceState
        {
            get => Localization.Lang.Translate(_deviceState);
            set => Set(ref _deviceState, value);
        }

        private string _csvPath = "";
        public string CsvPath { get => _csvPath; set => Set(ref _csvPath, value); }

        private string _logText = "";
        public string LogText { get => _logText; set => Set(ref _logText, value); }

        // ---------------- operation page (original Form1D) ----------------
        private int _labelRUN1;
        public int LabelRUN1 { get => _labelRUN1; set => Set(ref _labelRUN1, value); }

        // ---------------- 回读提示（只读：界面只改文字和颜色，绝不下发） ----------------
        // DM0018 的三个到位灯：C++ 按旧工程口径取十进制位（右起第 3/2/1 位 == 1）算成 bool，界面只显示。
        // DM001A 是 D0014/D0015/D0016 的输出回读灯。
        private bool _ackTemp; public bool AckTemp { get => _ackTemp; set => Set(ref _ackTemp, value); }
        private bool _ackHeat; public bool AckHeat { get => _ackHeat; set => Set(ref _ackHeat, value); }
        private bool _ackSample; public bool AckSample { get => _ackSample; set => Set(ref _ackSample, value); }
        private bool _out1; public bool Out1 { get => _out1; set => Set(ref _out1, value); }
        private bool _out2; public bool Out2 { get => _out2; set => Set(ref _out2, value); }
        private bool _out3; public bool Out3 { get => _out3; set => Set(ref _out3, value); }

        private string _statusLimitText = "DM0018=----";
        public string StatusLimitText { get => _statusLimitText; set => Set(ref _statusLimitText, value); }

        private string _statusOutText = "DM001A=----";
        public string StatusOutText { get => _statusOutText; set => Set(ref _statusOutText, value); }

        private double _o2; public double O2 { get => _o2; set => Set(ref _o2, value); }
        private double _co; public double CO { get => _co; set => Set(ref _co, value); }

        private bool _modbusOk;
        public bool ModbusOk { get => _modbusOk; set => Set(ref _modbusOk, value); }

        // Modbus 仿真提示：none 时为空串（状态栏不占位），仿真时显示“Modbus 仿真（无报文）”。
        private string _modbusSimulateText = "";
        public string ModbusSimulateText { get => _modbusSimulateText; set => Set(ref _modbusSimulateText, value); }

        // ---------------- 时间 ----------------
        private long _elapsedMs;
        public long ElapsedMs
        {
            get => _elapsedMs;
            set
            {
                if (!Set(ref _elapsedMs, value)) return;
                OnPropertyChanged(nameof(ElapsedText));
                OnPropertyChanged(nameof(RemainingText));
            }
        }

        public string ElapsedText => $"{ElapsedMs / 1000 / 60:00}:{ElapsedMs / 1000 % 60:00}";
        // 倒计时由 WPF 自己算：TestMinutes 是本机 ini 的值，ElapsedMs 来自快照。
        // C++ 不再保存试验时长、也不再算 remaining_ms。
        public string RemainingText
        {
            get
            {
                if (ElapsedMs <= 0) return $"{_cond.TestMinutes:00}:00";
                var remain = Math.Max(0L, (long)_cond.SampleSeconds * 1000L - ElapsedMs);
                return remain <= 0 ? "00:00" : $"{remain / 1000 / 60:00}:{remain / 1000 % 60:00}";
            }
        }

        // ---------------- log ----------------
        private const int MaxLogLines = 400;

        public void AppendLog(string txt)
        {
            // 界面能看到的那份，同步落盘到 Ui\logs\ui_yyyyMMdd.log（按天，一份句柄）。
            AppHost.Current.Log.Append(txt);
            var sb = new StringBuilder(LogText);
            sb.Append(DateTime.Now.ToString("HH:mm:ss")).Append(' ').AppendLine(txt);
            var lines = sb.ToString().Split('\n');
            if (lines.Length > MaxLogLines)
            {
                sb.Clear();
                for (int i = lines.Length - MaxLogLines; i < lines.Length; i++)
                {
                    sb.AppendLine(lines[i]);
                }
            }
            LogText = sb.ToString();
        }
    }
}
