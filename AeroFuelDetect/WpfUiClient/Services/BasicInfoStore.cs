using System;
using System.Collections.Generic;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Services
{
    /// <summary>
    /// 旧 Form1B 十项基本信息 ↔ IniSetting.ini 的 SCANSHUC1..9 + SCANSHUC40。
    /// 语义按旧 Form1B.cs：1 样品名称 / 2 检测依据 / 3 规格型号 / 4 环境温度 / 5 环境湿度 /
    /// 6 设备编号 / 7 燃油类型 / 8 报告编号 / 9 检测日期。
    /// 第 10 项“防火时间”不再用 SCANSHUC10（分钟），统一落到 SCANSHUC40（秒），
    /// 与样品测试页的样品段时长共用一个值。
    /// 读 → LoadInto，写 → Save，只有这一张表，别在别处再拼键名。
    /// </summary>
    public static class BasicInfoStore
    {
        public static void LoadInto(BasicInfo info)
        {
            var ini = IniSettingStore.Load();
            info.SampleName = Get(ini, "SCANSHUC1");
            info.TestBasis = Get(ini, "SCANSHUC2");
            info.SpecModel = Get(ini, "SCANSHUC3");
            info.AmbientTemp = Get(ini, "SCANSHUC4");
            info.AmbientHumidity = Get(ini, "SCANSHUC5");
            info.DeviceNo = Get(ini, "SCANSHUC6");
            info.FuelType = Get(ini, "SCANSHUC7");
            info.ReportNo = Get(ini, "SCANSHUC8");
            info.TestDate = Get(ini, "SCANSHUC9");
            info.Operator = Get(ini, "SCANSHUC41");

            // 防火时间：只有一个键 SCANSHUC40（秒）。老键 SCANSHUC10 已在 2026-12-17 废除，
            // 代码不再读它、也不产它；ini 里没有 40 就按默认 300 秒（5 分钟）。
            info.FireSeconds = Get(ini, "SCANSHUC40");

            // 日期和防火时间：ini 里没有就保留页面默认值，不写成空。
            if (info.TestDate.Length == 0) info.TestDate = DateTime.Now.ToString("yyyy-MM-dd");
            if (info.FireSeconds.Length == 0) info.FireSeconds = "300";
        }

        /// <summary>写回 IniSetting.ini，返回写入的键数。</summary>
        public static int Save(BasicInfo info)
        {
            var kvs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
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
            IniSettingStore.Save(kvs);
            // 只写 SCANSHUC40（秒）；SCANSHUC10 是已废除的老键，代码既不读也不写。
            return kvs.Count;
        }

        private static string Get(IReadOnlyDictionary<string, string> ini, string key)
            => ini.TryGetValue(key, out var v) ? v : "";
    }
}
