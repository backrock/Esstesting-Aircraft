using System;
using System.IO;
using System.Text;

namespace WpfAppUI.Services
{
    /// <summary>
    /// 界面日志落盘：Ui\logs\ui_yyyyMMdd.log，按天滚动，一份常开句柄。
    /// 行格式与 C++ 三份日志（Engine / Serial / Modbus）一致：
    ///   yyyy-MM-dd HH:mm:ss.fff [UI] 文本
    /// UTF-8 无 BOM，与 C++ 侧 util::FopenUtf8 写出的文件同一编码。
    /// 写失败一律吞掉：日志不能反过来影响界面。
    /// 句柄、锁、当前日期都是这一份实例的状态（AppHost.Log），不是进程级静态。
    /// </summary>
    public sealed class LogService
    {
        private readonly object _gate = new();
        private StreamWriter? _writer;
        private string _day = "";

        public string Dir => Path.Combine(AppContext.BaseDirectory, "Ui", "logs");

        public void Append(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            try
            {
                lock (_gate)
                {
                    var now = DateTime.Now;
                    var day = now.ToString("yyyyMMdd");
                    if (_writer is null || day != _day) Roll(day);
                    if (_writer is null) return;
                    // 界面面板的一行有时带内嵌换行（异常文本），落盘压成一行，保证"一行一个时间戳"。
                    var one = text.Replace("\r\n", " / ").Replace('\r', ' ').Replace('\n', ' ');
                    _writer.Write(now.ToString("yyyy-MM-dd HH:mm:ss.fff"));
                    _writer.Write(" [UI] ");
                    _writer.WriteLine(one);
                    _writer.Flush();
                }
            }
            catch
            {
                // 打不开/写不进去就放弃这一次，不抛、不弹窗。
            }
        }

        /// <summary>持锁调用：换天就关旧开新。</summary>
        private void Roll(string day)
        {
            try
            {
                if (_writer is not null)
                {
                    _writer.Flush();
                    _writer.Dispose();
                }
            }
            catch (Exception ex)
            {
                // 自己就是日志器，不能回调自己，只能走 Debug 输出。
                System.Diagnostics.Debug.WriteLine("ui 日志切换失败：" + ex.Message);
            }
            _writer = null;
            _day = day;
            try
            {
                Directory.CreateDirectory(Dir);
                var path = Path.Combine(Dir, "ui_" + day + ".log");
                _writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite),
                                           new UTF8Encoding(false)) { AutoFlush = false };
            }
            catch
            {
                _writer = null;
            }
        }
    }
}
