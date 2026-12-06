using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;

namespace WpfAppUI.Views
{
    /// <summary>
    /// ④临时测试 → 探针台。
    ///
    /// 所有探针逻辑都只有一份实现，在 CppService.exe 里（--probe* 系列）。这个页面
    /// 只是给它配按钮：按钮把参数交给 exe，把 stdout 原样贴到右边。这样命令行和
    /// 界面永远不会出现两套行为，也不会出现"UI 版能跑、现场版跑不了"的情况。
    ///
    /// 除 --io-pulse 外全部只读；批量按钮走 --probe-all，已确认过的探针会被跳过。
    /// 2026-12-01 改：--io-pulse 已废弃，写设备改由命令行 --io-on / --io-off 各发一帧；
    /// 本页不提供任何写按钮，批量合集里也没有写帧（写指令禁止自动执行）。
    /// </summary>
    public partial class PageProbeConsole : Page
    {
        private bool _running;

        public PageProbeConsole()
        {
            InitializeComponent();
        }

        private void OnClear(object sender, RoutedEventArgs e) => Output.Clear();

        private void OnOpenLogs(object sender, RoutedEventArgs e)
        {
            var exe = FindServiceExe();
            if (exe is null) { Output.Text = "找不到 CppService.exe（先编译 CppService）"; return; }
            var logs = Path.Combine(Path.GetDirectoryName(exe)!, "Engine", "logs");
            if (Directory.Exists(logs)) Process.Start(new ProcessStartInfo("explorer.exe", logs) { UseShellExecute = true });
            else Output.Text = "日志目录还不存在：" + logs;
        }

        private void OnProbe(object sender, RoutedEventArgs e)
        {
            if (sender is not Button b || b.Tag is not string args) return;
            if (_running) return;
            _ = RunProbeAsync(args, b.Content?.ToString() ?? args);
        }

        private async System.Threading.Tasks.Task RunProbeAsync(string args, string title)
        {
            var exe = FindServiceExe();
            if (exe is null)
            {
                Output.Text = "找不到 CppService.exe。先编译 CppService（build.ps1），再回来点。";
                return;
            }

            _running = true;
            RunTitle.Text = "执行中：" + title + "   (" + args + ")";
            Output.Clear();
            Output.AppendText("> CppService.exe " + args + "\r\n\r\n");

            try
            {
                var psi = new ProcessStartInfo(exe)
                {
                    WorkingDirectory = Path.GetDirectoryName(exe)!,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                };
                foreach (var a in SplitArgs(args)) psi.ArgumentList.Add(a);

                using var proc = new Process { StartInfo = psi };
                proc.OutputDataReceived += (_, ev) =>
                {
                    if (ev.Data is not null) Dispatcher.BeginInvoke(new Action(() => Append(ev.Data)));
                };
                proc.ErrorDataReceived += (_, ev) =>
                {
                    if (ev.Data is not null) Dispatcher.BeginInvoke(new Action(() => Append("! " + ev.Data)));
                };
                proc.Start();
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();
                await System.Threading.Tasks.Task.Run(() => proc.WaitForExit());

                Append("");
                Append("--- 退出码 " + proc.ExitCode +
                       (proc.ExitCode == 0 ? "（命中/正常）" : "（静默或失败，详见 logs 目录）") + " ---");
                RunTitle.Text = "完成：" + title;
            }
            catch (Exception ex)
            {
                Append("! 启动失败: " + ex.Message);
                RunTitle.Text = "失败：" + title;
            }
            finally
            {
                _running = false;
            }
        }

        private void Append(string line)
        {
            Output.AppendText(line + "\r\n");
            Output.ScrollToEnd();
        }

        /// <summary>"--probe-all --force" -> ["--probe-all","--force"]</summary>
        private static string[] SplitArgs(string s) =>
            s.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        /// <summary>
        /// Find the colocated diagnostic executable first, then fall back to the
        /// legacy CppService\bin location for older output folders.
        /// </summary>
        private static string? FindServiceExe()
        {
            try
            {
                var dir = new DirectoryInfo(AppContext.BaseDirectory);
                for (int i = 0; i < 10 && dir is not null; i++)
                {
                    var candidate = Path.Combine(dir.FullName, "CppService.exe");
                    if (File.Exists(candidate)) return candidate;
                    candidate = Path.Combine(dir.FullName, "CppService", "bin", "CppService.exe");
                    if (File.Exists(candidate)) return candidate;
                    dir = dir.Parent;
                }
            }
            catch { /* fall through */ }
            return null;
        }
    }
}
