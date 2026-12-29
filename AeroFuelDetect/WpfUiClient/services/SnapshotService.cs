// =============================================================================
// 快照字段解析（原 BridgeService.cs 的 tolerant JSON helpers，2026-12-14 拆出）
//
// 纯函数：只读 JsonElement，不碰 VM、不碰状态、不碰设备。
// 曲线源摘要、状态字文案、通道取值都在这里，改解析口径不用进桥接层。
// =============================================================================
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using WpfAppUI.Localization;

namespace WpfAppUI.Services
{
    internal static class SnapshotService
    {
        public static double GetDouble(JsonElement e, string name, double def)
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var p)) return def;
            if (p.ValueKind == JsonValueKind.Number) return p.GetDouble();
            if (p.ValueKind == JsonValueKind.String) return double.TryParse(p.GetString(), out var v) ? v : def;
            return def;
        }

        public static bool GetBool(JsonElement e, string name, bool def)
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var p)) return def;
            return p.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number => p.GetDouble() != 0,
                JsonValueKind.String => p.GetString() == "true" || p.GetString() == "1",
                _ => def
            };
        }

        public static string GetString(JsonElement e, string name, string def)
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var p)) return def;
            return p.ValueKind switch
            {
                JsonValueKind.String => p.GetString() ?? def,
                JsonValueKind.Number => p.ToString(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => def
            };
        }

        /// <summary>
        /// 取以太网模块某个通道的工程值：字段不存在（模块掉线时 C++ 侧会把该通道
        /// 从 values 里删掉）或落在 invalid 列表里，一律返回 NaN，由界面画成断点/--。
        /// </summary>
        public static double ModuleValue(JsonElement values, HashSet<string> invalid, string name)
        {
            if (invalid.Contains(name)) return double.NaN;
            if (!values.TryGetProperty(name, out var p)) return double.NaN;
            if (p.ValueKind == JsonValueKind.Number)
            {
                var v = p.GetDouble();
                return double.IsFinite(v) ? v : double.NaN;
            }
            if (p.ValueKind == JsonValueKind.String && double.TryParse(p.GetString(), out var s)) return s;
            return double.NaN;
        }

        /// <summary>
        /// 状态字标签："DM0018=0x07DA（2010）"（值本身是十六进制，括号里补十进制）。
        /// 取位在 C++ 侧已算成 bool，这里只是显示。
        /// D 区地址按 PLC 编程软件的十进制写法：plcWords[i] 就是 DM00ii，别再折算成十六进制
        /// （把 24 写成 "D0018" 会和真正的 D0018（索引 18 的位置加权字）撞车）。
        /// </summary>
        public static string StatusWordText(string tag, JsonElement e, string name)
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var p)) return tag + "=----";
            if (p.ValueKind != JsonValueKind.Number) return tag + "=----";
            var v = (int)p.GetDouble() & 0xFFFF;
            return tag + "=0x" + v.ToString("X4", CultureInfo.InvariantCulture)
                 + "（" + v.ToString("D4", CultureInfo.InvariantCulture) + "）";
        }

        /// <summary>
        /// 曲线数据到底是哪一路来的，逐台写清在线状态与换算链。
        /// 主源（从站汇总口）在线时备用模块是被代码主动标成 standby 的，不是设备故障，
        /// 必须照实写“待命（主源在线，未轮询）”；直连模式下把 raw 与换算后的工程值
        /// 一起给出，现场能一眼核对两点标定算得对不对。
        /// </summary>
        public static string DescribeSource(JsonElement mb)
        {
            if (!mb.TryGetProperty("devices", out var devs) || devs.ValueKind != JsonValueKind.Array)
                return Lang.Translate("未知（快照里没有 devices）");

            var lines = new List<string>();
            foreach (var d in devs.EnumerateArray())
            {
                string role = GetString(d, "role", "");
                string kind = role == "aggregator" ? Lang.Translate("汇总口(APP)") : Lang.Translate("直连模块");
                string addr = string.Format(CultureInfo.InvariantCulture, "{0}:{1} unit{2} FC{3} {4}×{5}",
                    GetString(d, "ip", "?"), (int)GetDouble(d, "port", 502),
                    (int)GetDouble(d, "unit", 1), (int)GetDouble(d, "function", 4),
                    (int)GetDouble(d, "start", 0), (int)GetDouble(d, "count", 0));
                bool enabled = GetBool(d, "enabled", true);
                bool online = GetBool(d, "online", false);
                string err = GetString(d, "error", "");

                if (!enabled)
                {
                    lines.Add(kind + " " + addr + " " + Lang.Translate("未启用（当前不是这一路）"));
                    continue;
                }
                if (!online)
                {
                    lines.Add(err.IndexOf("standby", StringComparison.OrdinalIgnoreCase) >= 0
                        ? kind + " " + addr + " " + Lang.Translate("待命（主源在线，未轮询）")
                        : kind + " " + addr + " " + Lang.Translate("离线/无应答"));
                    continue;
                }
                lines.Add(kind + " " + addr + " " + Lang.Translate("在线") + DescribeEng(d, role));
            }
            return lines.Count > 0 ? string.Join("\n", lines) : Lang.Translate("下位机未连接（无设备在线）");
        }

        /// <summary>在线设备：raw 原值 → 工程值，直连模式核对标定用；汇总口直接给 APP 算好的值。</summary>
        public static string DescribeEng(JsonElement d, string role)
        {
            if (!d.TryGetProperty("raw", out var raw) || raw.ValueKind != JsonValueKind.Array) return "";
            var rawParts = new List<string>();
            foreach (var w in raw.EnumerateArray())
                rawParts.Add(((int)w.GetDouble()).ToString(CultureInfo.InvariantCulture));

            if (!d.TryGetProperty("eng", out var eng) || eng.ValueKind != JsonValueKind.Object) return "";
            var engParts = new List<string>();
            foreach (var p in eng.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.Number) continue;
                string unit = p.Name == "pressure" ? " bar" : p.Name == "flow" ? " L/min" : p.Name == "pt1" ? " ℃" : "";
                engParts.Add(p.Name + " " + p.Value.GetDouble().ToString("F3", CultureInfo.InvariantCulture) + unit);
            }
            string tail = role == "aggregator"
                ? Lang.Translate("（APP 已算工程量）")
                : Lang.Translate("（本机标定换算）");   // 括号后缀是界面文案，按当前语言取词
            string rawText = rawParts.Count > 6
                ? string.Join(",", rawParts.GetRange(0, 6)) + ",…"
                : string.Join(",", rawParts);
            return " · raw " + rawText + " → " + string.Join(" / ", engParts) + tail;
        }

        /// <summary>
        /// 精简版数据源摘要，一行说完：每台设备只写角色 + ip:port + 状态，不带 raw 与逐通道工程量。
        /// 顶部小看板与底部状态行只用这个，免得每次刷新都刷出一屏数字把曲线区域挤掉。
        /// </summary>
        public static string DescribeSourceBrief(JsonElement mb)
        {
            if (!mb.TryGetProperty("devices", out var devs) || devs.ValueKind != JsonValueKind.Array)
                return Lang.Translate("未知（快照里没有 devices）");

            var parts = new List<string>();
            foreach (var d in devs.EnumerateArray())
            {
                string role = GetString(d, "role", "");
                string kind = role == "aggregator" ? Lang.Translate("汇总口(APP)") : Lang.Translate("直连模块");
                string addr = string.Format(CultureInfo.InvariantCulture, "{0}:{1}",
                    GetString(d, "ip", "?"), (int)GetDouble(d, "port", 502));
                bool enabled = GetBool(d, "enabled", true);
                bool online = GetBool(d, "online", false);
                string err = GetString(d, "error", "");
                string state;
                if (!enabled) state = Lang.Translate("未启用");
                else if (online) state = Lang.Translate("在线");
                else if (err.IndexOf("standby", StringComparison.OrdinalIgnoreCase) >= 0) state = Lang.Translate("待命");
                else state = Lang.Translate("离线");
                parts.Add(kind + " " + addr + " " + state);
            }
            return parts.Count > 0 ? string.Join(" · ", parts) : Lang.Translate("下位机未连接（无设备在线）");
        }
    }
}
