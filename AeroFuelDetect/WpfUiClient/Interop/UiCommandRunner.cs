using System;
using System.Threading.Tasks;
using System.Windows.Controls;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Interop
{
    /// <summary>
    /// 界面按钮的统一执行包装（所有会下发指令的按钮都该走这里）：
    ///   1) 先抢一个"命令槽"（CoreApi.TryAcquireCommandSlot）；抢不到说明后台还有命令在跑，
    ///      直接提示"操作忙"返回，不排队——这是现场定的"设备忙不排队"口径；
    ///   2) 执行期间把按钮置灰，防止连点导致同一动作重复下发（一条指令只执行一次）；
    ///   3) finally 里恢复按钮状态并释放槽位，异常也不会把按钮永久卡死。
    /// safetyCommand=true 用于急停/停止这类必须插队的动作，可越过普通命令的互斥。
    /// 命令槽属于这一份实例（AppHost.Ui），不是进程级静态。
    /// </summary>
    public sealed class UiCommandRunner
    {
        private readonly CoreApi _core;

        public UiCommandRunner(CoreApi core) => _core = core;

        public async Task<bool> RunAsync(
            Button button,
            StatusBarViewModel? status,
            Func<Task> action,
            bool safetyCommand = false)
        {
            var slot = _core.TryAcquireCommandSlot(safetyCommand);
            if (slot is null)
            {
                status?.AppendLog("操作忙：已有后台命令执行，本次请求未排队。");
                return false;
            }

            var wasEnabled = button.IsEnabled;
            button.IsEnabled = false;
            try
            {
                await action();
                return true;
            }
            finally
            {
                if (!button.Dispatcher.HasShutdownStarted)
                    button.IsEnabled = wasEnabled;
                slot.Dispose();
            }
        }
    }
}
