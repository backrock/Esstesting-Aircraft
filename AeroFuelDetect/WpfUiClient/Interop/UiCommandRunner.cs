using System;
using System.Threading.Tasks;
using System.Windows.Controls;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Interop
{
    public static class UiCommandRunner
    {
        public static async Task<bool> RunAsync(
            Button button,
            MainViewModel? vm,
            Func<Task> action,
            bool safetyCommand = false)
        {
            var slot = CoreApi.TryAcquireCommandSlot(safetyCommand);
            if (slot is null)
            {
                vm?.AppendLog("操作忙：已有后台命令执行，本次请求未排队。");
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
