using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using WpfAppUI.Services;
using WpfAppUI.Control;

using WpfAppUI.Model;
namespace WpfAppUI.Pages
{
    /// <summary>
    /// 报告列表（原型 reports，2026-12-24）。
    ///
    /// 数据口径：扫 Ui\data\RYREPT2\*.xlsx 文件名，一个文件一行，不建索引、不按样品去重：
    ///   文件名「报告类型_样品名称_yyyyMMdd_HHmmss.xlsx」（报告类型：检测报告 / 热电偶校准报告 / 热流校准报告）；
    ///   缺样品名称的旧文件仍列出，样品列显示占位横杠；
    ///   没有时间戳的文件也照原样列出来（按修改时间排序）。
    /// 「预览」= 直接用默认程序打开 xlsx；「导出」= 打开报告所在目录。
    /// </summary>
    public partial class PageReportList : Page
    {
        private static readonly Regex StampRe = new Regex(@"(\d{8}_\d{6})", RegexOptions.Compiled);

        /// <summary>表里的一行（一个报告文件）。</summary>
        private sealed class ReportItem
        {
            public string Sample = "—";       // 样品名称（文件名里没有就是占位横杠）
            public string Kind = "";          // 报告类型
            public string No = "";            // 报告编号（yyyyMMdd_HHmmss）
            public string Created = "";       // 生成时间
            public string Format = "xlsx";
            public string Path = "";
            public DateTime At = DateTime.MinValue;
        }

        private readonly List<ReportItem> _rows = new List<ReportItem>();
        private bool _ready;

        public PageReportList()
        {
            InitializeComponent();
            Loaded += (_, _) =>
            {
                // 表体是代码拼出来的（格式胶囊、状态、预览/导出按钮），Lang.Apply 翻不到，
                // 只能订阅语言切换事件自己重画一遍；离开页面就摘掉。
                Localization.Lang.Changed += OnLangChanged;
                Scan();
            };
            Unloaded += (_, _) => Localization.Lang.Changed -= OnLangChanged;
        }

        /// <summary>语言切了：表头由 Lang.Apply 负责，表体这几处硬拼的字重画一次。</summary>
        private void OnLangChanged(object? sender, EventArgs e) => Rebuild();

        /// <summary>扫报告目录，按时间倒序排（一个文件一行）。</summary>
        private void Scan()
        {
            _rows.Clear();
            try
            {
                foreach (var p in Directory.GetFiles(ReportService.ReportDir, "*.xlsx"))
                {
                    // 跳过 Excel 打开时留下的临时锁文件（~$xxx.xlsx）
                    if (Path.GetFileName(p).StartsWith("~$", StringComparison.Ordinal)) continue;
                    var stem = Path.GetFileNameWithoutExtension(p);
                    var stamp = StampOf(stem);
                    var kind = KindOf(stem, stamp);
                    var sample = SampleOf(stem, stamp);
                    var at = ParseStamp(stamp) ?? File.GetLastWriteTime(p);
                    _rows.Add(new ReportItem
                    {
                        Sample = sample,
                        Kind = kind,
                        No = stamp.Length > 0 ? stamp : stem,
                        Created = at.ToString("yyyy-MM-dd HH:mm"),
                        At = at,
                        Path = p
                    });
                }
            }
            catch (Exception)
            {
                // 报告目录不存在（全新装机）时列表为空，页面显示空提示。
            }

            _rows.Sort((a, b) => b.At.CompareTo(a.At));
            Rebuild();
        }

        /// <summary>按搜索框重画表体（样品名称、报告类型、编号都能搜）。</summary>
        private void Rebuild()
        {
            if (RowHost == null) return;

            var key = (SearchBox?.Text ?? "").Trim();
            var shown = _rows.Where(r => key.Length == 0
                                         || r.Sample.Contains(key, StringComparison.OrdinalIgnoreCase)
                                         || r.Kind.Contains(key, StringComparison.OrdinalIgnoreCase)
                                         || r.No.Contains(key, StringComparison.OrdinalIgnoreCase))
                             .ToList();

            RowHost.Children.Clear();
            foreach (var r in shown) RowHost.Children.Add(BuildRow(r));

            EmptyHint.Visibility = shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            _ready = true;
        }

        /// <summary>一行：样品名称 / 报告类型 / 编号 / 生成时间 / 格式 / 状态 / 操作（列宽与 XAML 表头一致）。</summary>
        private FrameworkElement BuildRow(ReportItem r)
        {
            var grid = new Grid();
            var widths = new[] { 1.3, 1.1, 1.0, 1.1, 0.55, 0.6, 0.75 };
            foreach (var w in widths)
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w, GridUnitType.Star) });

            var host = new Border
            {
                Padding = new Thickness(12, 6, 12, 6),
                BorderBrush = UiResControl.Brush("Ui.Line.Border", Color.FromRgb(0xE5, 0xE7, 0xEB)),
                BorderThickness = new Thickness(0, 0, 0, 1)
            };

            var sample = new TextBlock
            {
                Text = r.Sample,
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(sample, 0);
            grid.Children.Add(sample);

            var kind = new TextBlock
            {
                Text = r.Kind,
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(kind, 1);
            grid.Children.Add(kind);

            var no = new TextBlock
            {
                Text = r.No,
                FontFamily = UiResControl.Mono,
                FontSize = 12,
                FontWeight = FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(no, 2);
            grid.Children.Add(no);

            var created = new TextBlock
            {
                Text = r.Created,
                FontSize = 12,
                Foreground = UiResControl.Brush("Ui.Text.Tertiary", Color.FromRgb(0x8A,0x90,0x99)),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(created, 3);
            grid.Children.Add(created);

            // 格式：原型是蓝色小胶囊（.tag.acc），不是灰文字
            var fmt = new Border
            {
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(8, 2, 8, 2),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Background = UiResControl.Brush("Ui.Accent.Soft", Color.FromRgb(0xE8, 0xF1, 0xFE)),
                Child = new TextBlock
                {
                    Text = r.Format.ToUpperInvariant(),
                    FontSize = 11,
                    Foreground = UiResControl.Brush("Ui.Accent", Color.FromRgb(0x2E, 0x7C, 0xF6))
                }
            };
            Grid.SetColumn(fmt, 4);
            grid.Children.Add(fmt);

            // 状态：目录里能列出来的都是已经落盘的报告，一律「完成」
            var tag = new Border
            {
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(8, 2, 8, 2),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Background = UiResControl.Brush("Ui.State.Ok.Soft", Color.FromRgb(0xE8, 0xF6, 0xEE)),
                Child = new TextBlock
                {
                    Text = Localization.Lang.Translate("完成"),
                    FontSize = 11,
                    Foreground = UiResControl.Brush("Ui.State.Ok", Color.FromRgb(0x22, 0xA0, 0x6B))
                }
            };
            Grid.SetColumn(tag, 5);
            grid.Children.Add(tag);

            var ops = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };
            ops.Children.Add(GhostBtn(Localization.Lang.Translate("预览"), () => OpenFile(r.Path)));
            ops.Children.Add(GhostBtn(Localization.Lang.Translate("导出"), () => ReportService.OpenFolder(ReportService.ReportDir, out _)));
            Grid.SetColumn(ops, 6);
            grid.Children.Add(ops);

            host.Child = grid;
            return host;
        }

        private Button GhostBtn(string text, Action onClick)
        {
            var b = new Button
            {
                Content = text,
                Margin = new Thickness(0, 0, 4, 0),
                Style = TryFindResource("UiBtnGhost") as Style
            };
            b.Click += (_, _) => onClick();
            return b;
        }

        private static void OpenFile(string path)
        {
            try
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                AppHost.Current.Status.AppendLog("打开报告失败：" + ex.Message);
            }
        }

        /// <summary>文件名里的 yyyyMMdd_HHmmss 段（没有就返回空）。</summary>
        private static string StampOf(string stem)
        {
            var m = StampRe.Match(stem);
            return m.Success ? m.Groups[1].Value : "";
        }

        /// <summary>报告类型 = 文件名里时间戳之前的第一段。</summary>
        private static string KindOf(string stem, string stamp)
        {
            var head = stamp.Length > 0 ? stem.Substring(0, stem.IndexOf(stamp, StringComparison.Ordinal)) : stem;
            head = head.TrimEnd('_');
            if (head.Length == 0) return "报告";
            var cut = head.IndexOf('_');
            return cut > 0 ? head.Substring(0, cut) : head;
        }

        /// <summary>样品名称 = 报告类型之后、时间戳之前的那一段（旧文件没有就返回占位横杠）。</summary>
        private static string SampleOf(string stem, string stamp)
        {
            var head = stamp.Length > 0 ? stem.Substring(0, stem.IndexOf(stamp, StringComparison.Ordinal)) : stem;
            head = head.TrimEnd('_');
            var cut = head.IndexOf('_');
            if (cut <= 0 || cut >= head.Length - 1) return "—";
            var rest = head.Substring(cut + 1).Trim();
            return rest.Length == 0 ? "—" : rest;
        }

        private static DateTime? ParseStamp(string stamp)
        {
            if (stamp.Length != 15) return null;
            try
            {
                var y = int.Parse(stamp.Substring(0, 4));
                var mo = int.Parse(stamp.Substring(4, 2));
                var d = int.Parse(stamp.Substring(6, 2));
                var h = int.Parse(stamp.Substring(9, 2));
                var mi = int.Parse(stamp.Substring(11, 2));
                var s = int.Parse(stamp.Substring(13, 2));
                return new DateTime(y, mo, d, h, mi, s);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private void OnFilterChanged(object s, TextChangedEventArgs e)
        {
            if (_ready) Rebuild();
        }

        private void Reload(object s, RoutedEventArgs e) => Scan();
    }
}
