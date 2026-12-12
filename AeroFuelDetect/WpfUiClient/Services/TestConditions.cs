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
    ///   读 → LoadInto(vm)，写 → Save(vm)，值都走 vm.BC1..BC9，键语义只此一张表。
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

        public static string[] Values(MainViewModel vm) => new[]
        {
            vm.BC1, vm.BC2, vm.BC3, vm.BC4, vm.BC5, vm.BC6, vm.BC7, vm.BC8, vm.BC9
        };

        private static void Assign(MainViewModel vm, int index, string value)
        {
            value ??= "";
            switch (index)
            {
                case 0: vm.BC1 = value; break;
                case 1: vm.BC2 = value; break;
                case 2: vm.BC3 = value; break;
                case 3: vm.BC4 = value; break;
                case 4: vm.BC5 = value; break;
                case 5: vm.BC6 = value; break;
                case 6: vm.BC7 = value; break;
                case 7: vm.BC8 = value; break;
                case 8: vm.BC9 = value; break;
            }
        }

        /// <summary>ini → vm.BC1..BC9（BC9 的 setter 会同步表格用的 WaterRate），外加两个校准计时。</summary>
        public static void LoadInto(MainViewModel vm)
        {
            var ini = IniSettingStore.Load();
            for (var i = 0; i < Fields.Length; i++)
                Assign(vm, i, ini.TryGetValue(KeyOf(i), out var s) ? s : "");

            vm.CalPreBurnSeconds = ParseInt(ini, "SCANSHUC30", vm.CalPreBurnSeconds);
            vm.CalBurnSeconds = ParseInt(ini, "SCANSHUC31", vm.CalBurnSeconds);
            // SCANSHUC32 是旧“热流页预燃等待”，两页合并后只剩一个预燃；该键已从 ini 清掉，代码不再读写。
            vm.HeatBurnSeconds = ParseInt(ini, "SCANSHUC33", vm.HeatBurnSeconds);

            // 样品测试（MAIN）三段保温时长，单位秒：37 预热、38 温度段保温、39 热流段保温。
            // 旧 34/35/36 是分钟口径，已弃用（不再读也不再写），避免 5 被当成 5 秒。
            vm.PreheatSeconds = ParseInt(ini, "SCANSHUC37", vm.PreheatSeconds);
            vm.TempHoldSeconds = ParseInt(ini, "SCANSHUC38", vm.TempHoldSeconds);
            vm.HeatHoldSeconds = ParseInt(ini, "SCANSHUC39", vm.HeatHoldSeconds);
            // 样品段秒数：有 40 就用 40（精确到秒），没有就按 10 的分钟数折算（老配置兼容）。
            var sampleSec = ini.TryGetValue("SCANSHUC40", out var s40) && int.TryParse((s40 ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v40)
                ? Math.Clamp(v40, 0, 36000)
                : Math.Clamp(vm.TestMinutes, 0, 600) * 60;
            vm.SampleSeconds = sampleSec;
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
        public static string Validate(MainViewModel vm)
        {
            var vals = Values(vm);
            for (var i = 0; i < vals.Length; i++)
            {
                if (!double.TryParse((vals[i] ?? "").Trim(), NumberStyles.Float,
                                     CultureInfo.InvariantCulture, out _))
                    return Fields[i].Name + " 不是有效数字，未保存。";
            }
            if (vm.CalPreBurnSeconds < 0) return "校准测试的预燃等待时间不能为负数，未保存。";
            if (vm.CalBurnSeconds < 0) return "热电偶段的燃烧时间不能为负数，未保存。";
            if (vm.HeatBurnSeconds < 0) return "热流段的燃烧时间不能为负数，未保存。";
            if (vm.PreheatSeconds < 0 || vm.PreheatSeconds > 36000) return "预热时间要在 0~36000 秒之间，未保存。";
            if (vm.TempHoldSeconds < 0 || vm.TempHoldSeconds > 36000) return "温度段保温时间要在 0~36000 秒之间，未保存。";
            if (vm.HeatHoldSeconds < 0 || vm.HeatHoldSeconds > 36000) return "热流段保温时间要在 0~36000 秒之间，未保存。";
            if (vm.TestMinutes < 0 || vm.TestMinutes > 600) return "样品段时长要在 0~600 分钟之间，未保存。";
            if (vm.SampleSeconds < 0 || vm.SampleSeconds > 36000) return "样品段时长要在 0~36000 秒之间，未保存。";
            return null;
        }

        public static int Save(MainViewModel vm)
        {
            var vals = Values(vm);
            var kvs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < vals.Length; i++)
                kvs[KeyOf(i)] = (vals[i] ?? "").Trim();
            kvs["SCANSHUC30"] = vm.CalPreBurnSeconds.ToString(CultureInfo.InvariantCulture);
            kvs["SCANSHUC31"] = vm.CalBurnSeconds.ToString(CultureInfo.InvariantCulture);
            kvs["SCANSHUC33"] = vm.HeatBurnSeconds.ToString(CultureInfo.InvariantCulture);
            // 样品测试（MAIN）三段保温秒数 + 样品段时长（防火时间 SCANSHUC10，基本信息页同一份值）。
            kvs["SCANSHUC37"] = vm.PreheatSeconds.ToString(CultureInfo.InvariantCulture);
            kvs["SCANSHUC38"] = vm.TempHoldSeconds.ToString(CultureInfo.InvariantCulture);
            kvs["SCANSHUC39"] = vm.HeatHoldSeconds.ToString(CultureInfo.InvariantCulture);
            kvs["SCANSHUC40"] = vm.SampleSeconds.ToString(CultureInfo.InvariantCulture);
            kvs["SCANSHUC10"] = Math.Max(0, (int)Math.Round(vm.SampleSeconds / 60.0, MidpointRounding.AwayFromZero)).ToString(CultureInfo.InvariantCulture);
            IniSettingStore.Save(kvs);
            return kvs.Count;
        }
    }
}
