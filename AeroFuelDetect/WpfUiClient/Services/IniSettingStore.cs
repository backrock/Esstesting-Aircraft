using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace WpfAppUI.Services
{
    /// <summary>
    /// IniSetting.ini 归 WPF：<bin>\Ui\config\IniSetting.ini（GBK，[Parameter]）。
    /// C++ 侧不读盘、也不持有副本，保存后只留在 WPF 自己的内存与文件里。
    /// </summary>
    public static class IniSettingStore
    {
        public static string ConfigPath =>
            Path.Combine(AppContext.BaseDirectory, "Ui", "config", "IniSetting.ini");

        public static Dictionary<string, string> Load()
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!File.Exists(ConfigPath)) return values;
            var text = GbkToUtf8(File.ReadAllBytes(ConfigPath));
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] == ';' || line[0] == '#') continue;
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var key = line[..eq].Trim();
                var val = line[(eq + 1)..].Trim();
                if (key.Length > 0 && !values.ContainsKey(key)) values[key] = val;
            }
            return values;
        }

        public static void Save(IReadOnlyDictionary<string, string> keys)
        {
            if (keys.Count == 0) return;
            var path = ConfigPath;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var text = File.Exists(path) ? GbkToUtf8(File.ReadAllBytes(path)) : "";
            var lines = new List<string>(text.Replace("\r\n", "\n").Split('\n'));
            if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);

            var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var inParam = false;
            var paramFound = false;
            var insertAt = -1;
            for (var i = 0; i < lines.Count; i++)
            {
                var t = lines[i].Trim();
                if (t.StartsWith('['))
                {
                    if (inParam) insertAt = i;
                    inParam = t.EndsWith(']') && t[1..^1].Trim() == "Parameter";
                    if (inParam) paramFound = true;
                    continue;
                }
                if (!inParam) continue;
                var eq = t.IndexOf('=');
                if (eq <= 0) continue;
                var key = t[..eq].Trim();
                if (!keys.ContainsKey(key) || done.Contains(key)) continue;
                lines[i] = key + "=" + keys[key];
                done.Add(key);
            }
            if (inParam) insertAt = lines.Count;
            if (!paramFound)
            {
                lines.Add("[Parameter]");
                insertAt = lines.Count;
            }
            var extra = new List<string>();
            foreach (var kv in keys)
                if (!done.Contains(kv.Key)) extra.Add(kv.Key + "=" + kv.Value);
            if (extra.Count > 0) lines.InsertRange(insertAt < 0 ? lines.Count : insertAt, extra);

            var outText = string.Join("\r\n", lines) + "\r\n";
            var tmp = path + ".tmp";
            var bytes = Utf8ToGbk(outText);
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(true);
            }
            File.Move(tmp, path, overwrite: true);
        }

        /// <summary>与 C++ IniStore::View 同形，供现有页面直接消费。</summary>
        public static JsonElement LoadView()
        {
            var v = Load();
            string S(string k, string d = "") => v.TryGetValue(k, out var s) ? s : d;
            double D(string k) => double.TryParse(S(k), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
            int I(string k, int dflt) => int.TryParse(S(k), NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : dflt;

            var view = new
            {
                values = v,
                basic = new
                {
                    // 键语义按旧 Form1B.cs：1 样品名称 / 2 检测依据 / 3 规格型号。
                    // hose_model 是“规格型号”，不能再用 2（那是检测依据）。
                    sample_id = S("SCANSHUC1"),
                    hose_model = S("SCANSHUC3"),
                    test_basis = S("SCANSHUC2"),
                    temp_c = D("SCANSHUC4"),
                    humidity_pct = D("SCANSHUC5"),
                    date = S("SCANSHUC9"),
                    // 样品段时长只有 SCANSHUC40（秒）一个键，这里原样给出秒，不做分钟换算。
                    sample_seconds = I("SCANSHUC40", 300)
                },
                position = new
                {
                    temp_cal_h = I("SCANSHUC11", 0),
                    temp_cal_d = I("SCANSHUC12", 0),
                    heat_cal_h = I("SCANSHUC13", 0),
                    heat_cal_d = I("SCANSHUC14", 0),
                    sample_h = I("SCANSHUC15", 0),
                    sample_d = I("SCANSHUC16", 0),
                    safe_move = I("SCANSHUC17", 0),
                    heat_capacity = I("SCANSHUC18", 0)
                },
                test = new
                {
                    // 与 Services.TestConditions.Fields 一一对应（21..29），名字必须跟界面一致：
                    // 24 振幅、25 加速度、26 流体压力 kPa、28 流体温度。原来 24/25 叫
                    // vibration2/vibration3、28 叫 water_in_c（进水温度），与报告口径相反。
                    air_velocity = D("SCANSHUC21"),
                    hose_diameter = D("SCANSHUC22"),
                    vibration_hz = D("SCANSHUC23"),
                    amplitude_mm = D("SCANSHUC24"),
                    accel_g = D("SCANSHUC25"),
                    pressure_kpa = D("SCANSHUC26"),
                    flow_lmin = D("SCANSHUC27"),
                    fluid_temp_c = D("SCANSHUC28"),
                    water_rate = D("SCANSHUC29")
                }
            };
            return JsonSerializer.SerializeToElement(view);
        }

        // ---- GBK (code page 936), without pulling in a NuGet encoding package ----
        private const int CpGbk = 936;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern int MultiByteToWideChar(int codePage, uint flags, byte[] bytes, int byteCount,
            [Out] char[] chars, int charCount);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern int WideCharToMultiByte(int codePage, uint flags, char[] chars, int charCount,
            [Out] byte[] bytes, int byteCount, IntPtr defaultChar, IntPtr usedDefaultChar);

        private static string GbkToUtf8(byte[] bytes)
        {
            if (bytes.Length == 0) return "";
            var n = MultiByteToWideChar(CpGbk, 0, bytes, bytes.Length, null!, 0);
            if (n <= 0) return Encoding.UTF8.GetString(bytes);
            var chars = new char[n];
            MultiByteToWideChar(CpGbk, 0, bytes, bytes.Length, chars, n);
            return new string(chars);
        }

        private static byte[] Utf8ToGbk(string text)
        {
            var chars = text.ToCharArray();
            var n = WideCharToMultiByte(CpGbk, 0, chars, chars.Length, null!, 0, IntPtr.Zero, IntPtr.Zero);
            if (n <= 0) return Encoding.UTF8.GetBytes(text);
            var bytes = new byte[n];
            WideCharToMultiByte(CpGbk, 0, chars, chars.Length, bytes, n, IntPtr.Zero, IntPtr.Zero);
            return bytes;
        }
    }
}
