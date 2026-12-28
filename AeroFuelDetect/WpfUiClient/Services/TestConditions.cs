using System;
using System.Collections.Generic;
using System.Globalization;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Services
{
    /// <summary>
    /// 试验边界条件九项（IniSetting.ini [Parameter] SCANSHUC21..29）。
    /// 2026-12-08：这三个试验页（样品测试 / 热电偶校准 / 热流校准）原来各自读 TextBox、
    /// 各自拼键写 ini，谁后保存谁覆盖。这里收成唯一一份：
    ///   读 → LoadInto(cond)，写 → Save(cond)，值都走 cond.BC1..BC9，键语义只此一张表。
    /// 键义按旧工程 Form1D 的 TextBox6..9 顺序：26 流体压力、27 流量、28 温度、29 水流速率。
    /// </summary>
    public static class TestConditions
    {
        public readonly record struct Field(int Key, string Name, string Unit);

        public static readonly Field[] Fields =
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

        public static string KeyOf(int index) => "SCANSHUC" + Fields[index].Key;

        public static string[] Values(ConditionsViewModel cond) => new[]
        {
            cond.BC1, cond.BC2, cond.BC3, cond.BC4, cond.BC5, cond.BC6, cond.BC7, cond.BC8, cond.BC9
        };

        private static void Assign(ConditionsViewModel cond, int index, string value)
        {
            value ??= "";
            switch (index)
            {
                case 0: cond.BC1 = value; break;
                case 1: cond.BC2 = value; break;
                case 2: cond.BC3 = value; break;
                case 3: cond.BC4 = value; break;
                case 4: cond.BC5 = value; break;
                case 5: cond.BC6 = value; break;
                case 6: cond.BC7 = value; break;
                case 7: cond.BC8 = value; break;
                case 8: cond.BC9 = value; break;
            }
        }

        /// <summary>ini → cond.BC1..BC9（BC9 的 setter 会同步表格用的 WaterRate），外加两个校准计时。</summary>
        public static void LoadInto(ConditionsViewModel cond)
        {
            var ini = IniSettingStore.Load();
            for (var i = 0; i < Fields.Length; i++)
                Assign(cond, i, ini.TryGetValue(KeyOf(i), out var s) ? s : "");

            cond.CalPreBurnSeconds = ParseInt(ini, "SCANSHUC30", cond.CalPreBurnSeconds);
            cond.CalBurnSeconds = ParseInt(ini, "SCANSHUC31", cond.CalBurnSeconds);
            // SCANSHUC32 是旧“热流页预燃等待”，两页合并后只剩一个预燃；该键已从 ini 清掉，代码不再读写。
            cond.HeatBurnSeconds = ParseInt(ini, "SCANSHUC33", cond.HeatBurnSeconds);

            // 样品测试（MAIN）三段保温时长，单位秒：37 预热、38 温度段保温、39 热流段保温。
            // 旧 34/35/36 是分钟口径，已弃用（不再读也不再写），避免 5 被当成 5 秒。
            cond.PreheatSeconds = ParseInt(ini, "SCANSHUC37", cond.PreheatSeconds);
            cond.TempHoldSeconds = ParseInt(ini, "SCANSHUC38", cond.TempHoldSeconds);
            cond.HeatHoldSeconds = ParseInt(ini, "SCANSHUC39", cond.HeatHoldSeconds);
            // 样品段秒数：唯一来源就是 SCANSHUC40。老键 SCANSHUC10（分钟）已废除，代码不再读。
            var sampleSec = ini.TryGetValue("SCANSHUC40", out var s40) && int.TryParse((s40 ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v40)
                ? Math.Clamp(v40, 0, 36000)
                : cond.SampleSeconds;
            cond.SampleSeconds = sampleSec;
        }

        /// <summary>
        /// 预燃等待 / 燃烧计时是 2026-12-09 新增的两项，旧工程没有对应编号，接在 30..33：
        /// 30/31 = 热电偶校准页，32/33 = 热流校准页，两页各一套，不许共用。
        /// </summary>
        private static int ParseInt(IReadOnlyDictionary<string, string> ini, string key, int dflt)
            => ini.TryGetValue(key, out var s)
               && int.TryParse((s ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)
                ? Math.Max(0, v)
                : dflt;

        /// <summary>返回第一条非法输入的中文提示；全部合法返回 null。</summary>
        /// <param name="checkBoundary">
        /// 2026-12-23：九个边界条件框已从样品测试 / 热流校准 / 热电偶校准三页移到“基本信息”页，
        /// 那三页只留流程时长，页面上没有 BC1..BC9 可填，所以保存时不再校验这九项；只有基本信息页校验。
        /// </param>
        public static string? Validate(ConditionsViewModel cond, bool checkBoundary = true)
        {
            if (checkBoundary)
            {
                var vals = Values(cond);
                for (var i = 0; i < vals.Length; i++)
                {
                    if (!double.TryParse((vals[i] ?? "").Trim(), NumberStyles.Float,
                                         CultureInfo.InvariantCulture, out _))
                        return Fields[i].Name + " 不是有效数字，未保存。";
                }
            }
            if (cond.CalPreBurnSeconds < 0) return "校准测试的预燃等待时间不能为负数，未保存。";
            if (cond.CalBurnSeconds < 0) return "热电偶段的燃烧时间不能为负数，未保存。";
            if (cond.HeatBurnSeconds < 0) return "热流段的燃烧时间不能为负数，未保存。";
            if (cond.PreheatSeconds < 0 || cond.PreheatSeconds > 36000) return "预热时间要在 0~36000 秒之间，未保存。";
            if (cond.TempHoldSeconds < 0 || cond.TempHoldSeconds > 36000) return "温度段保温时间要在 0~36000 秒之间，未保存。";
            if (cond.HeatHoldSeconds < 0 || cond.HeatHoldSeconds > 36000) return "热流段保温时间要在 0~36000 秒之间，未保存。";
            if (cond.TestMinutes < 0 || cond.TestMinutes > 600) return "样品段时长要在 0~600 分钟之间，未保存。";
            if (cond.SampleSeconds < 0 || cond.SampleSeconds > 36000) return "样品段时长要在 0~36000 秒之间，未保存。";
            return null;
        }

        /// <summary>
        /// 这 16 项打成一张键值表（不落盘）：21..29 九个边界条件 + 30/31/33 校准计时
        /// + 37/38/39/40 样品四段时长。写 ini 与写试验实例（runs\&lt;id&gt;\info.json）共用这一份，
        /// 保证“文件里”和“记录里”是同一批键、同一批值。
        /// </summary>
        public static Dictionary<string, string> Snapshot(ConditionsViewModel cond)
        {
            var vals = Values(cond);
            var kvs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < vals.Length; i++)
                kvs[KeyOf(i)] = (vals[i] ?? "").Trim();
            kvs["SCANSHUC30"] = cond.CalPreBurnSeconds.ToString(CultureInfo.InvariantCulture);
            kvs["SCANSHUC31"] = cond.CalBurnSeconds.ToString(CultureInfo.InvariantCulture);
            kvs["SCANSHUC33"] = cond.HeatBurnSeconds.ToString(CultureInfo.InvariantCulture);
            // 样品测试（MAIN）三段保温秒数 + 样品段时长（防火时间），统一落 SCANSHUC40（秒）。
            kvs["SCANSHUC37"] = cond.PreheatSeconds.ToString(CultureInfo.InvariantCulture);
            kvs["SCANSHUC38"] = cond.TempHoldSeconds.ToString(CultureInfo.InvariantCulture);
            kvs["SCANSHUC39"] = cond.HeatHoldSeconds.ToString(CultureInfo.InvariantCulture);
            kvs["SCANSHUC40"] = cond.SampleSeconds.ToString(CultureInfo.InvariantCulture);
            return kvs;
        }

        public static int Save(ConditionsViewModel cond)
        {
            // 老的 SCANSHUC10（分钟）已废止：就这一个键，不再反写第二份值。
            var kvs = Snapshot(cond);
            IniSettingStore.Save(kvs);
            return kvs.Count;
        }
    }
}
