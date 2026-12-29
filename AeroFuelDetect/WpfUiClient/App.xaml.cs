using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Threading;

namespace WpfAppUI
{
    public partial class App : Application
    {
        /// <summary>进程内唯一的服务容器（日志/曲线/报告/主题/引擎/导航/命令槽都在里面）。</summary>
        public AppHost Host { get; } = new();

        /// <summary>
        /// Last-resort net: a faulty handler must never take the whole bench down.
        /// Any escaped exception is written to crash.log next to the exe and shown in
        /// the status bar; the process keeps running.
        /// </summary>
        public App()
        {
            DispatcherUnhandledException += OnDispatcherException;
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                WriteCrash("AppDomain", e.ExceptionObject as Exception);
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                WriteCrash("Task", e.Exception);
                e.SetObserved();
            };
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Ansi)]
        private static extern IntPtr CreateMutexA(IntPtr lpMutexAttributes, bool bInitialOwner, string lpName);

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            // 单实例：已有实例就直接退出（句柄不释放，进程结束系统自动关）
            CreateMutexA(IntPtr.Zero, true, @"Global\MyAppSingleton");
            if (Marshal.GetLastWin32Error() == 183 /* ERROR_ALREADY_EXISTS */) { Shutdown(0); return; }
            // 开发/测试版：菜单全量展开，不再用 --debug / --lab 屏蔽任何分组。
            // 现场就是真机测试，功能分开只是为了好找，不是为了藏起来。
            //默认加载浅色主题
            Host.Theme.ApplyTheme("Light");
        }

        private void OnDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            WriteCrash("Dispatcher", e.Exception);
            e.Handled = true;              // keep the UI alive
            try
            {
                (MainWindow as MainWindow)?.ShowMessage(
                    "界面异常已拦截：" + e.Exception.Message);
            }
            catch
            {
                // the status bar itself failed; the log is enough
            }
        }

        private static void WriteCrash(string tag, Exception? ex)
        {
            try
            {
                var path = Path.Combine(AppContext.BaseDirectory, "crash.log");
                var sb = new StringBuilder();
                sb.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {tag} {ex?.GetType().Name}: {ex?.Message}");
                sb.AppendLine(ex?.ToString());
                sb.AppendLine(new string('-', 60));
                File.AppendAllText(path, sb.ToString(), Encoding.UTF8);
            }
            catch
            {
                // nothing else we can do
            }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            // 报告用的隐藏 Excel 是进程内 COM 实例，程序退出时主动 Quit，别在任务管理器里留一个无头 EXCEL。
            try { Services.ExcelReportService.Shutdown(); } catch { }
            base.OnExit(e);
        }
    }
}
