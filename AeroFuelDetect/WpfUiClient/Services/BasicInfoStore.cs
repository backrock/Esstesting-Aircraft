using System;
using System.Collections.Generic;
using WpfAppUI.ViewModels;

namespace WpfAppUI.Services
{
    /// <summary>
    /// 旧 Form1B 十项基本信息 ↔ IniSetting.ini 的 SCANSHUC1..10（语义按旧 Form1B.cs：
    /// 1 样品名称 / 2 检测依据 / 3 规格型号 / 4 环境温度 / 5 环境湿度 /
    /// 6 设备编号 / 7 燃油类型 / 8 报告编号 / 9 检测日期 / 10 防火时间 min）。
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
            info.FireMinutes = Get(ini, "SCANSHUC10");

            // 日期和防火时间：ini 里没有就保留页面默认值，不写成空。
            if (info.TestDate.Length == 0) info.TestDate = DateTime.Now.ToString("yyyy-MM-dd");
            if (info.FireMinutes.Length == 0) info.FireMinutes = "5";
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
                ["SCANSHUC10"] = (info.FireMinutes ?? "").Trim()
            };
            IniSettingStore.Save(kvs);
            return kvs.Count;
        }

        private static string Get(IReadOnlyDictionary<string, string> ini, string key)
            => ini.TryGetValue(key, out var v) ? v : "";
    }
}
