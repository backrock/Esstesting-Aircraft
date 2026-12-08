using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Services
{
    /// <summary>
    /// 曲线历史数据由 WPF 自己管：实时点（取 Modbus TCP 的工程值）每秒落一行到
    /// Ui\data\RYCURVE\curve_yyyyMMdd.csv，历史曲线直接读这份文件。
    /// 曲线不参与 Excel / 检测报告，串口数据也不混进来。
    /// 历史 CSV 的解析全部在这里（C++ 侧不再解析任何曲线文件）：
    ///   1) 本程序自己的 curve_*.csv：ts,pressure,temperature,flow
    ///   2) 旧工程 RYdata1 数据文件：Time,T1..T7（只有温度，压力/流量留空）
    ///   3) 旧工程 RYdata 台架文件：TDATE,Time,T1..T7,Tin,Tout,WaterL,W,KW/M2,KPA,TLiq,LiqFlow（17 列）
    ///   4) 采集会话文件：idx,timestamp_ms,...,run,t1_c,...,pressure,flow,plc_ok,...
    /// </summary>
    public static class TrendCsvStore
    {
        private const string Header = "ts,pressure,temperature,flow";
        private static string _day = "";
        private static long _lastWriteMs = long.MinValue;

        public static string Dir => Path.Combine(AppContext.BaseDirectory, "Ui", "data", "RYCURVE");

        public static string PathForDay(DateTime day) =>
            Path.Combine(Dir, "curve_" + day.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".csv");

        /// <summary>按 1 秒节流追加一行；非有限值（模块掉线/通道无效）留空，读回时是 NaN → 曲线断开。</summary>
        public static void Append(long ts, double pressure, double temperature, double flow)
        {
            try
            {
                if (ts <= 0) return;
                // 没有一条有效值（模块整条掉线）就不落盘：曲线历史只留真实数据，
                // 不拿一连串空行去撑时间轴。
                if (!double.IsFinite(pressure) && !double.IsFinite(temperature) && !double.IsFinite(flow)) return;
                if (_lastWriteMs != long.MinValue && ts - _lastWriteMs < 1000) return;
                _lastWriteMs = ts;

                Directory.CreateDirectory(Dir);
                var day = DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                var path = PathForDay(DateTime.Now);
                if (day != _day || !File.Exists(path))
                {
                    _day = day;
                    File.WriteAllText(path, Header + Environment.NewLine, new UTF8Encoding(true));
                }

                var line = string.Join(",",
                    ts.ToString(CultureInfo.InvariantCulture),
                    N(pressure), N(temperature), N(flow));
                File.AppendAllText(path, line + Environment.NewLine, new UTF8Encoding(true));
            }
            catch
            {
                // 曲线落盘失败不能影响采集/界面：静默即可，日志里已有别的痕迹。
            }
        }

        private static string N(double v) =>
            double.IsFinite(v) ? v.ToString("F4", CultureInfo.InvariantCulture) : "";

        /// <summary>最新一份曲线 CSV；没有就返回空串。</summary>
        public static string Newest()
        {
            try
            {
                if (!Directory.Exists(Dir)) return "";
                var files = Directory.GetFiles(Dir, "curve_*.csv");
                if (files.Length == 0) return "";
                Array.Sort(files, (a, b) => File.GetLastWriteTimeUtc(b).CompareTo(File.GetLastWriteTimeUtc(a)));
                return files[0];
            }
            catch { return ""; }
        }

        /// <summary>读 WPF 自己的曲线 CSV；不是这个格式（比如用户挑的旧台架文件）返回 false。</summary>
        public static bool TryLoad(string path, out List<TrendPoint> points, out string error)
        {
            var ok = TryLoadAny(path, out points, out _, out error);
            return ok;
        }

        /// <summary>
        /// 按内容识别格式并读出曲线点。source 供界面显示来源（curve / session / legacy / report）。
        /// 没有这一路通道的行（例如旧工程只有热电偶的文件）对应通道是 NaN，曲线断开，不画 0 线。
        /// </summary>
        public static bool TryLoadAny(string path, out List<TrendPoint> points, out string source, out string error)
        {
            points = new List<TrendPoint>();
            source = "curve";
            error = "";
            try
            {
                if (!File.Exists(path)) { error = "文件不存在"; return false; }
                var lines = File.ReadAllLines(path);          // 自动剥掉 UTF-8 BOM
                if (lines.Length < 2) { error = "有效数据不足"; return false; }

                var head = Split(lines[0]);
                if (head.Length >= 1 && head[0].Equals("idx", StringComparison.OrdinalIgnoreCase))
                {
                    source = "session";
                    return TryParseSession(path, lines, head, points, out error);
                }
                if (head.Length >= 1 && head[0].Equals("ts", StringComparison.OrdinalIgnoreCase))
                {
                    source = "curve";
                    return TryParseOwnCurve(lines, points, out error);
                }
                if (head.Length >= 2 && head[0].Equals("time", StringComparison.OrdinalIgnoreCase))
                {
                    // 旧工程 RYdata1：只有时间和七个热电偶。
                    source = "legacy";
                    return TryParseTcOnly(lines, points, out error);
                }
                if (head.Length >= 17)
                {
                    source = BaseName(path).StartsWith("rpt_", StringComparison.OrdinalIgnoreCase) ? "report" : "legacy";
                    return TryParseLegacy(lines, points, out error);
                }

                error = "文件格式不支持或有效数据不足";
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        // ---------------------------------------------------------------- 各格式

        private static bool TryParseOwnCurve(string[] lines, List<TrendPoint> points, out string error)
        {
            error = "";
            for (var i = 1; i < lines.Length; i++)
            {
                var parts = lines[i].Split(',');
                if (parts.Length < 4) continue;
                if (!long.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ts)) continue;
                points.Add(new TrendPoint
                {
                    Ts = ts,
                    Pressure = P(parts[1]),
                    Temperature = P(parts[2]),
                    Flow = P(parts[3])
                });
            }
            return Finish(points, out error);
        }

        private static bool TryParseSession(string path, string[] lines, string[] head,
                                            List<TrendPoint> points, out string error)
        {
            error = "";
            var onlyRun = BaseName(path).StartsWith("acq_", StringComparison.OrdinalIgnoreCase);
            var iTs = Index(head, "timestamp_ms");
            var iT1 = Index(head, "t1_c");
            var iP = Index(head, "pressure");
            var iF = Index(head, "flow");
            var iOk = Index(head, "plc_ok");
            var iRun = Index(head, "run");
            if (iTs < 0 || iT1 < 0 || iP < 0 || iF < 0) { error = "文件格式不支持或有效数据不足"; return false; }

            var stamps = new List<long>();
            var rows = new List<(double P, double Ti, double F)>();
            for (var i = 1; i < lines.Length; i++)
            {
                var f = Split(lines[i]);
                var maxIdx = Math.Max(Math.Max(iTs, iT1), Math.Max(iP, iF));
                if (f.Length <= maxIdx) continue;
                var ti = P0(f[iT1]);
                var p = P0(f[iP]);
                var fl = P0(f[iF]);
                // 试验外的行通道全 0；PLC 掉线时 t1_c=0，用它当有效闸门。
                if (Math.Abs(p) + Math.Abs(ti) + Math.Abs(fl) <= 1e-6) continue;
                if (!(ti > 1.0)) continue;
                if (iOk >= 0 && f.Length > iOk && f[iOk] != "1") continue;
                if (onlyRun && iRun >= 0 && f.Length > iRun && f[iRun] != "1") continue;
                rows.Add((p, ti, fl));
                stamps.Add(long.TryParse(f[iTs], NumberStyles.Integer, CultureInfo.InvariantCulture, out var st) ? st : 0);
            }
            if (stamps.Count < 2) { error = "有效数据不足"; return false; }
            var t0 = stamps[0];
            for (var i = 0; i < rows.Count; i++)
            {
                points.Add(new TrendPoint
                {
                    Ts = stamps[i] - t0,
                    Pressure = rows[i].P,
                    Temperature = rows[i].Ti,
                    Flow = rows[i].F
                });
            }
            return true;
        }

        /// <summary>旧工程 RYdata1 数据文件：时间(秒) + T1..T7，只有温度通道。</summary>
        private static bool TryParseTcOnly(string[] lines, List<TrendPoint> points, out string error)
        {
            error = "";
            for (var i = 1; i < lines.Length; i++)
            {
                var f = Split(lines[i]);
                if (f.Length < 2) continue;
                var sum = 0.0;
                var cnt = 0;
                for (var c = 1; c < f.Length && c <= 7; c++)
                {
                    var v = P0(f[c]);
                    if (v > 1.0) { sum += v; cnt++; }
                }
                if (cnt <= 0) continue;                    // 整行没有热电偶读数
                points.Add(new TrendPoint
                {
                    Ts = (long)Math.Round(P0(f[0]) * 1000.0),
                    Temperature = sum / cnt,
                    Pressure = double.NaN,
                    Flow = double.NaN
                });
            }
            return Finish(points, out error);
        }

        /// <summary>旧工程台架文件：TDATE,Time,T1..T7,Tin,Tout,WaterL,W,KW/M2,KPA,TLiq,LiqFlow（>=17 列）。</summary>
        private static bool TryParseLegacy(string[] lines, List<TrendPoint> points, out string error)
        {
            error = "";
            for (var i = 1; i < lines.Length; i++)
            {
                var f = Split(lines[i]);
                if (f.Length < 17) continue;
                var sum = 0.0;
                var cnt = 0;
                for (var c = 2; c <= 8; c++)
                {
                    var v = P0(f[c]);
                    if (Math.Abs(v) > 1e-6) { sum += v; cnt++; }
                }
                var ti = cnt > 0 ? sum / cnt : P0(f[15]);
                points.Add(new TrendPoint
                {
                    Ts = (long)Math.Round(P0(f[1]) * 1000.0),
                    Pressure = P0(f[14]) / 100.0,          // kPa -> bar
                    Temperature = ti,
                    Flow = P0(f[16])
                });
            }
            return Finish(points, out error);
        }

        // ---------------------------------------------------------------- 共通

        private static bool Finish(List<TrendPoint> points, out string error)
        {
            error = "";
            if (points.Count < 2) { error = "有效数据不足"; return false; }
            if (points.Count > 2000)
            {
                var thin = new List<TrendPoint>(2000);
                var step = (points.Count - 1) / 1999.0;
                for (var i = 0; i < 2000; i++) thin.Add(points[(int)(i * step)]);
                points.Clear();
                points.AddRange(thin);
            }
            return true;
        }

        private static string[] Split(string line)
        {
            var raw = line.Split(',');
            for (var i = 0; i < raw.Length; i++) raw[i] = raw[i].Trim().Trim('"');
            return raw;
        }

        private static int Index(string[] head, string name)
        {
            for (var i = 0; i < head.Length; i++)
                if (head[i].Equals(name, StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }

        private static string BaseName(string path)
        {
            var p = path.LastIndexOfAny(new[] { '\\', '/' });
            return p < 0 ? path : path.Substring(p + 1);
        }

        private static double P0(string s) =>
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0.0;

        private static double P(string s) =>
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN;
    }
}
