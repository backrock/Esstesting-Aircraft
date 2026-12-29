// =============================================================================
// IniService：IniSetting.ini 的唯一读写入口（2026-12-29 合并）
//
//   合并前是三个文件各管一段：IniSettingStore（物理读写）、BasicInfoStore（SCANSHUC1..9/40/41）、
//   TestConditions（SCANSHUC21..29/30/31/33/37..39）。三者读写的是同一个 ini、同一批键，
//   却分散三处、各自还绕一圈 JsonElement 自造视图，现场改一个字要点三个文件才能对上。
//   现在只有这一个文件、一个类，按键的业务归属分段：
//     通用      —— Load / Save（GBK 原子落盘）
//     基本信息  —— LoadBasicInfo / SaveBasicInfo（旧 Form1B 十一项）
//     边界条件  —— LoadConditions / SaveConditions / ValidateConditions / SnapshotConditions
//
//   文件落点：<bin>\Ui\config\IniSetting.ini（GBK，[Parameter] 段）。
//   C++ 侧不读盘、也不持有副本，所以 WPF 是这份文件的唯一主人。
//
//   解析缓存：启动时 ini 会被读好几遍（定位页、采集参数页、BridgeService 载入），
//   合并前每遍都完整解析一次；现在按“文件写下时间 + 长度”缓存，文件没变就直接复用。
// =============================================================================
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using WpfAppUI.Model;

namespace WpfAppUI.Services
{
    /// <summary>IniSetting.ini 的唯一读写入口：基本信息、边界条件、定位坐标都从这一份文件进出。</summary>
    public static class IniService
    {
        public static string ConfigPath =>
            Path.Combine(AppContext.BaseDirectory, "Ui", "config", "IniSetting.ini");

        // ---------------- 通用：物理读写 ----------------

        /// <summary>上次解析结果与当时的文件时间戳，用来判断文件有没有被改过。</summary>
        private static Dictionary<string, string>? _cachedValues;
        private static DateTime _cachedWriteTimeUtc;
        private static long _cachedLength = -1;

        /// <summary>
        /// 读整份 ini 成键值表（键名不分大小写）。文件没变化时直接用上次的解析结果，
        /// 省掉启动阶段重复解析四遍的开销；现场手改了文件，时间戳一变就重读。
        /// </summary>
        public static Dictionary<string, string> Load()
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!File.Exists(ConfigPath))
            {
                _cachedValues = values;
                _cachedWriteTimeUtc = DateTime.MinValue;
                _cachedLength = -1;
                return values;
            }

            var info = new FileInfo(ConfigPath);
            if (_cachedValues is not null
                && info.LastWriteTimeUtc == _cachedWriteTimeUtc
                && info.Length == _cachedLength)
                return _cachedValues;

            var text = GbkToUtf8(File.ReadAllBytes(ConfigPath));
            foreach (var rawLine in text.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line[0] == ';' || line[0] == '#') continue;
                var equalIndex = line.IndexOf('=');
                if (equalIndex <= 0) continue;
                var key = line[..equalIndex].Trim();
                var value = line[(equalIndex + 1)..].Trim();
                if (key.Length > 0 && !values.ContainsKey(key)) values[key] = value;
            }

            _cachedValues = values;
            _cachedWriteTimeUtc = info.LastWriteTimeUtc;
            _cachedLength = info.Length;
            return values;
        }

        /// <summary>
        /// 把给定键写回 [Parameter] 段：已有键就地改值、没有的键补在段尾，其余行原样保留。
        /// 落盘是原子写（先写 .tmp 再替换），中途掉电不会留下半份文件。
        /// </summary>
        public static void Save(IReadOnlyDictionary<string, string> keys)
        {
            if (keys.Count == 0) return;
            var path = ConfigPath;
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            var text = File.Exists(path) ? GbkToUtf8(File.ReadAllBytes(path)) : "";
            var lines = new List<string>(text.Replace("\r\n", "\n").Split('\n'));
            if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);

            var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var insideParameter = false;
            var parameterFound = false;
            var insertAt = -1;
            for (var index = 0; index < lines.Count; index++)
            {
                var trimmed = lines[index].Trim();
                if (trimmed.StartsWith('['))
                {
                    if (insideParameter) insertAt = index;
                    insideParameter = trimmed.EndsWith(']') && trimmed[1..^1].Trim() == "Parameter";
                    if (insideParameter) parameterFound = true;
                    continue;
                }
                if (!insideParameter) continue;
                var equalIndex = trimmed.IndexOf('=');
                if (equalIndex <= 0) continue;
                var key = trimmed[..equalIndex].Trim();
                if (!keys.ContainsKey(key) || written.Contains(key)) continue;
                lines[index] = key + "=" + keys[key];
                written.Add(key);
            }
            if (insideParameter) insertAt = lines.Count;
            if (!parameterFound)
            {
                lines.Add("[Parameter]");
                insertAt = lines.Count;
            }
            var appended = new List<string>();
            foreach (var pair in keys)
                if (!written.Contains(pair.Key)) appended.Add(pair.Key + "=" + pair.Value);
            if (appended.Count > 0) lines.InsertRange(insertAt < 0 ? lines.Count : insertAt, appended);

            var outText = string.Join("\r\n", lines) + "\r\n";
            var tempPath = path + ".tmp";
            var bytes = Utf8ToGbk(outText);
            using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
            File.Move(tempPath, path, overwrite: true);

            // 刚写过，缓存里的旧值一律作废，下一次 Load 重新解析。
            _cachedValues = null;
            _cachedLength = -1;
        }

        /// <summary>按键取字符串，缺省返回给定默认值。</summary>
        public static string Text(IReadOnlyDictionary<string, string> values, string key, string fallback = "")
            => values.TryGetValue(key, out var found) ? found : fallback;

        /// <summary>按键取数值，解析不了就用默认值（含空字串）。</summary>
        public static double Number(IReadOnlyDictionary<string, string> values, string key, double fallback = 0)
            => values.TryGetValue(key, out var found)
               && double.TryParse((found ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : fallback;

        // ---------------- 基本信息（旧 Form1B 十一项） ----------------

        /// <summary>
        /// 旧 Form1B 十项基本信息 ↔ IniSetting.ini 的 SCANSHUC1..9 + SCANSHUC40 + SCANSHUC41。
        /// 语义按旧 Form1B.cs：1 样品名称 / 2 检测依据 / 3 规格型号 / 4 环境温度 / 5 环境湿度 /
        /// 6 设备编号 / 7 燃油类型 / 8 报告编号 / 9 检测日期 / 41 操作员。
        /// 第 10 项“防火时间”不再用 SCANSHUC10（分钟），统一落到 SCANSHUC40（秒），
        /// 与样品测试页的样品段时长共用一个值。
        /// </summary>
        public static void LoadBasicInfo(BasicInfoModel info)
        {
            var values = Load();
            info.SampleName = Text(values, "SCANSHUC1");
            info.TestBasis = Text(values, "SCANSHUC2");
            info.SpecModel = Text(values, "SCANSHUC3");
            info.AmbientTemp = Text(values, "SCANSHUC4");
            info.AmbientHumidity = Text(values, "SCANSHUC5");
            info.DeviceNo = Text(values, "SCANSHUC6");
            info.FuelType = Text(values, "SCANSHUC7");
            info.ReportNo = Text(values, "SCANSHUC8");
            info.TestDate = Text(values, "SCANSHUC9");
            info.Operator = Text(values, "SCANSHUC41");
            info.FireSeconds = Text(values, "SCANSHUC40");

            // 日期和防火时间：ini 里没有就保留默认值，不写成空。
            if (info.TestDate.Length == 0) info.TestDate = DateTime.Now.ToString("yyyy-MM-dd");
            if (info.FireSeconds.Length == 0) info.FireSeconds = "300";
        }

        /// <summary>写回基本信息，返回写入的键数。</summary>
        public static int SaveBasicInfo(BasicInfoModel info)
        {
            var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["SCANSHUC1"] = (info.SampleName ?? "").Trim(),
                ["SCANSHUC2"] = (info.TestBasis ?? "").Trim(),
                ["SCANSHUC3"] = (info.SpecModel ?? "").Trim(),
                ["SCANSHUC4"] = (info.AmbientTemp ?? "").Trim(),
                ["SCANSHUC5"] = (info.AmbientHumidity ?? "").Trim(),
                ["SCANSHUC6"] = (info.DeviceNo ?? "").Trim(),
                ["SCANSHUC7"] = (info.FuelType ?? "").Trim(),
                ["SCANSHUC8"] = (info.ReportNo ?? "").Trim(),
                ["SCANSHUC9"] = (info.TestDate ?? "").Trim(),
                ["SCANSHUC40"] = (info.FireSeconds ?? "").Trim(),
                ["SCANSHUC41"] = (info.Operator ?? "").Trim()
            };
            Save(keys);
            return keys.Count;
        }

        // ---------------- 边界条件九项 + 各段时长 ----------------

        /// <summary>边界条件九项：ini 键号 + 界面名字 + 单位（键义按旧工程 Form1D 的 TextBox6..9 顺序）。</summary>
        public readonly record struct ConditionField(int Key, string Name, string Unit);

        private static readonly ConditionField[] ConditionFields =
        {
            new(21, "试件位置气流速度", "m/s"),
            new(22, "软管内径", "寸"),
            new(23, "振动频率", "Hz"),
            new(24, "振幅", "mm"),
            new(25, "加速度", "g"),
            new(26, "流体压力", "MPa"),
            new(27, "流量", "L/min"),
            new(28, "温度", "℃"),
            new(29, "水流速率", "L/min"),
        };

        private static string ConditionKey(int index) => "SCANSHUC" + ConditionFields[index].Key;

        private static string[] ConditionValues(ConditionsModel conditions) => new[]
        {
            conditions.BC1, conditions.BC2, conditions.BC3, conditions.BC4, conditions.BC5,
            conditions.BC6, conditions.BC7, conditions.BC8, conditions.BC9
        };

        private static void AssignCondition(ConditionsModel conditions, int index, string value)
        {
            value ??= "";
            switch (index)
            {
                case 0: conditions.BC1 = value; break;
                case 1: conditions.BC2 = value; break;
                case 2: conditions.BC3 = value; break;
                case 3: conditions.BC4 = value; break;
                case 4: conditions.BC5 = value; break;
                case 5: conditions.BC6 = value; break;
                case 6: conditions.BC7 = value; break;
                case 7: conditions.BC8 = value; break;
                case 8: conditions.BC9 = value; break;
            }
        }

        /// <summary>ini → cond.BC1..BC9（BC9 的 setter 会同步表格用的 WaterRate），外加各段计时。</summary>
        public static void LoadConditions(ConditionsModel conditions)
        {
            var values = Load();
            for (var index = 0; index < ConditionFields.Length; index++)
                AssignCondition(conditions, index, Text(values, ConditionKey(index)));

            conditions.CalPreBurnSeconds = Integer(values, "SCANSHUC30", conditions.CalPreBurnSeconds);
            conditions.CalBurnSeconds = Integer(values, "SCANSHUC31", conditions.CalBurnSeconds);
            // SCANSHUC32 是旧“热流页预燃等待”，两页合并后只剩一个预燃；该键已从 ini 清掉，代码不再读写。
            conditions.HeatBurnSeconds = Integer(values, "SCANSHUC33", conditions.HeatBurnSeconds);

            // 样品测试（MAIN）三段保温时长，单位秒：37 预热、38 温度段保温、39 热流段保温。
            // 旧 34/35/36 是分钟口径，已弃用（不再读也不再写），避免 5 被当成 5 秒。
            conditions.PreheatSeconds = Integer(values, "SCANSHUC37", conditions.PreheatSeconds);
            conditions.TempHoldSeconds = Integer(values, "SCANSHUC38", conditions.TempHoldSeconds);
            conditions.HeatHoldSeconds = Integer(values, "SCANSHUC39", conditions.HeatHoldSeconds);

            // 样品段秒数：唯一来源就是 SCANSHUC40。老键 SCANSHUC10（分钟）已废除，代码不再读。
            var sampleSeconds = Integer(values, "SCANSHUC40", conditions.SampleSeconds);
            conditions.SampleSeconds = Math.Clamp(sampleSeconds, 0, 36000);
        }

        /// <summary>按键取非负整数，缺键或解析失败就用默认值。</summary>
        private static int Integer(IReadOnlyDictionary<string, string> values, string key, int fallback)
            => values.TryGetValue(key, out var found)
               && int.TryParse((found ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? Math.Max(0, parsed)
                : fallback;

        /// <summary>返回第一条非法输入的中文提示；全部合法返回 null。</summary>
        /// <param name="checkBoundary">
        /// 2026-12-23：九个边界条件框已从样品测试 / 热流校准 / 热电偶校准三页移到“基本信息”页，
        /// 那三页只留流程时长，页面上没有 BC1..BC9 可填，所以保存时不再校验这九项；只有基本信息页校验。
        /// </param>
        public static string? ValidateConditions(ConditionsModel conditions, bool checkBoundary = true)
        {
            if (checkBoundary)
            {
                var values = ConditionValues(conditions);
                for (var index = 0; index < values.Length; index++)
                {
                    if (!double.TryParse((values[index] ?? "").Trim(), NumberStyles.Float,
                                         CultureInfo.InvariantCulture, out _))
                        return ConditionFields[index].Name + " 不是有效数字，未保存。";
                }
            }
            if (conditions.CalPreBurnSeconds < 0) return "校准测试的预燃等待时间不能为负数，未保存。";
            if (conditions.CalBurnSeconds < 0) return "热电偶段的燃烧时间不能为负数，未保存。";
            if (conditions.HeatBurnSeconds < 0) return "热流段的燃烧时间不能为负数，未保存。";
            if (conditions.PreheatSeconds < 0 || conditions.PreheatSeconds > 36000) return "预热时间要在 0~36000 秒之间，未保存。";
            if (conditions.TempHoldSeconds < 0 || conditions.TempHoldSeconds > 36000) return "温度段保温时间要在 0~36000 秒之间，未保存。";
            if (conditions.HeatHoldSeconds < 0 || conditions.HeatHoldSeconds > 36000) return "热流段保温时间要在 0~36000 秒之间，未保存。";
            if (conditions.TestMinutes < 0 || conditions.TestMinutes > 600) return "样品段时长要在 0~600 分钟之间，未保存。";
            if (conditions.SampleSeconds < 0 || conditions.SampleSeconds > 36000) return "样品段时长要在 0~36000 秒之间，未保存。";
            return null;
        }

        /// <summary>
        /// 这 16 项打成一张键值表（不落盘）：21..29 九个边界条件 + 30/31/33 校准计时
        /// + 37/38/39/40 样品四段时长。写 ini 与写试验实例（runs\&lt;id&gt;\info.json）共用这一份，
        /// 保证“文件里”和“记录里”是同一批键、同一批值。
        /// </summary>
        public static Dictionary<string, string> SnapshotConditions(ConditionsModel conditions)
        {
            var values = ConditionValues(conditions);
            var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < values.Length; index++)
                keys[ConditionKey(index)] = (values[index] ?? "").Trim();
            keys["SCANSHUC30"] = conditions.CalPreBurnSeconds.ToString(CultureInfo.InvariantCulture);
            keys["SCANSHUC31"] = conditions.CalBurnSeconds.ToString(CultureInfo.InvariantCulture);
            keys["SCANSHUC33"] = conditions.HeatBurnSeconds.ToString(CultureInfo.InvariantCulture);
            // 样品测试（MAIN）三段保温秒数 + 样品段时长（防火时间），统一落 SCANSHUC40（秒）。
            keys["SCANSHUC37"] = conditions.PreheatSeconds.ToString(CultureInfo.InvariantCulture);
            keys["SCANSHUC38"] = conditions.TempHoldSeconds.ToString(CultureInfo.InvariantCulture);
            keys["SCANSHUC39"] = conditions.HeatHoldSeconds.ToString(CultureInfo.InvariantCulture);
            keys["SCANSHUC40"] = conditions.SampleSeconds.ToString(CultureInfo.InvariantCulture);
            return keys;
        }

        /// <summary>写回边界条件与各段时长，返回写入的键数。</summary>
        public static int SaveConditions(ConditionsModel conditions)
        {
            // 老的 SCANSHUC10（分钟）已废止：就这一个键，不再反写第二份值。
            var keys = SnapshotConditions(conditions);
            Save(keys);
            return keys.Count;
        }

        // ---------------- GBK（代码页 936），不引第三方编码包 ----------------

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
            var length = MultiByteToWideChar(CpGbk, 0, bytes, bytes.Length, null!, 0);
            if (length <= 0) return Encoding.UTF8.GetString(bytes);
            var chars = new char[length];
            MultiByteToWideChar(CpGbk, 0, bytes, bytes.Length, chars, length);
            return new string(chars);
        }

        private static byte[] Utf8ToGbk(string text)
        {
            var chars = text.ToCharArray();
            var length = WideCharToMultiByte(CpGbk, 0, chars, chars.Length, null!, 0, IntPtr.Zero, IntPtr.Zero);
            if (length <= 0) return Encoding.UTF8.GetBytes(text);
            var bytes = new byte[length];
            WideCharToMultiByte(CpGbk, 0, chars, chars.Length, bytes, length, IntPtr.Zero, IntPtr.Zero);
            return bytes;
        }
    }
}
