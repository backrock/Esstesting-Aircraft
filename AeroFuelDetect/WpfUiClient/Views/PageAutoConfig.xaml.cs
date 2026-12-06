using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WpfAppUI.Interop;

namespace WpfAppUI.Views
{
    /// <summary>
    /// 2026-12-06：5 条旧流程的结构写死在 C++（builtin_flows.cpp），本页只做两件事：
    /// 1) 改固定等待时间，保存为 bin\config\auto_flows.json 里的 waitMs 覆盖；
    /// 2) 在本页直接启动这条流程做试验。
    /// 步骤增删、动作、停止预算、启用开关一律不提供，避免把正式流程改坏。
    /// </summary>
    public partial class PageAutoConfig : Page
    {
        private sealed class FlowItem
        {
            public string Id { get; init; } = "";
            public string Title { get; init; } = "";
            public List<StepRow> Steps { get; } = new();
            public string Label => $"{Id}｜{Title}";
        }

        private sealed class StepRow : INotifyPropertyChanged
        {
            private int _waitMs;
            public string Name { get; init; } = "";
            public string WaitIni { get; init; } = "";
            public bool Editable => string.IsNullOrEmpty(WaitIni);
            public string ActText { get; init; } = "";
            public int WaitMs
            {
                get => _waitMs;
                set
                {
                    if (_waitMs == value) return;
                    _waitMs = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(WaitMs)));
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(WaitText)));
                }
            }
            public string WaitText => Editable
                ? (_waitMs > 0 ? _waitMs.ToString(CultureInfo.InvariantCulture) : "0")
                : $"{_waitMs}（取 ini {WaitIni}）";

            public event PropertyChangedEventHandler? PropertyChanged;
        }

        private readonly List<FlowItem> _flows = new();
        private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
        private bool _dirty;
        private bool _busy;

        public PageAutoConfig()
        {
            InitializeComponent();
            _timer.Tick += async (_, _) => await RefreshAsync();
            Loaded += async (_, _) =>
            {
                await ReloadRowsAsync();
                _timer.Start();
            };
            Unloaded += (_, _) => _timer.Stop();
            StepsGrid.CellEditEnding += (_, e) =>
            {
                if (e.EditAction == DataGridEditAction.Commit) _dirty = true;
            };
        }

        private string ConfigPath => Path.Combine(AppContext.BaseDirectory, "Engine", "config", "auto_flows.json");

        /// <summary>供 --smoke 断言：本页应列出 5 条内置流程。</summary>
        public int FlowCount => _flows.Count;

        private async Task ReloadRowsAsync()
        {
            try
            {
                var state = await CoreApi.RunAsync(CoreApi.AutoState);
                if (state is null)
                {
                    TbResult.Text = "引擎未启动：先在本机启动引擎（点启动会提示原因）。";
                    return;
                }
                FillFlows(state.Value);
                TbResult.Text = _dirty
                    ? "有未保存的等待时间修改。"
                    : "已读取当前生效的等待时间。";
            }
            catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException)
            {
                TbResult.Text = "读取流程失败：" + ex.Message;
            }
        }

        private void FillFlows(JsonElement state)
        {
            var selectedId = (CbFlows.SelectedItem as FlowItem)?.Id;
            _flows.Clear();
            if (state.TryGetProperty("flows", out var flows) && flows.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in flows.EnumerateArray())
                {
                    if (f.ValueKind != JsonValueKind.Object) continue;
                    var item = new FlowItem
                    {
                        Id = f.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "",
                        Title = f.TryGetProperty("title", out var t) ? t.GetString() ?? "" : ""
                    };
                    if (f.TryGetProperty("stepDetails", out var steps) && steps.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var s in steps.EnumerateArray())
                        {
                            if (s.ValueKind != JsonValueKind.Object) continue;
                            var act = s.TryGetProperty("act", out var a) ? a.GetString() ?? "" : "";
                            var value = s.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.Number
                                ? v.GetInt32() : -1;
                            var waitIni = s.TryGetProperty("waitIni", out var wi) ? wi.GetString() ?? "" : "";
                            var actText = !string.IsNullOrEmpty(act)
                                ? act + (value >= 0 ? $"  0x{value:X4}" : "")
                                : (s.TryGetProperty("words", out var w) && w.ValueKind == JsonValueKind.Array && w.GetArrayLength() > 0
                                    ? "批量写 " + w.GetArrayLength() + " 字"
                                    : "");
                            item.Steps.Add(new StepRow
                            {
                                Name = s.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                                WaitMs = s.TryGetProperty("waitMs", out var wm) && wm.ValueKind == JsonValueKind.Number
                                    ? wm.GetInt32() : 0,
                                WaitIni = waitIni,
                                ActText = actText
                            });
                        }
                    }
                    if (!string.IsNullOrEmpty(item.Id)) _flows.Add(item);
                }
            }
            CbFlows.ItemsSource = null;
            CbFlows.ItemsSource = _flows;
            var keep = _flows.FindIndex(x => x.Id == selectedId);
            CbFlows.SelectedIndex = keep >= 0 ? keep : (_flows.Count > 0 ? 0 : -1);
            ShowSelectedFlow();
            _dirty = false;
        }

        private void CbFlows_SelectionChanged(object sender, SelectionChangedEventArgs e) => ShowSelectedFlow();

        private void ShowSelectedFlow()
        {
            StepsGrid.ItemsSource = (CbFlows.SelectedItem as FlowItem)?.Steps;
        }

        private async void BtnSave_Click(object sender, RoutedEventArgs e) => await SaveWaitsAsync(showResult: true);

        private async Task<bool> SaveWaitsAsync(bool showResult)
        {
            if (_busy) return false;
            _busy = true;
            BtnSave.IsEnabled = false;
            try
            {
                var root = new JsonObject
                {
                    ["_comment"] = "只存固定等待时间覆盖（waitMs）。步骤、动作、判据写死在 builtin_flows.cpp，本文件改不动它们。",
                };
                var arr = new JsonArray();
                foreach (var flow in _flows)
                {
                    var steps = new JsonArray();
                    foreach (var step in flow.Steps)
                    {
                        steps.Add(new JsonObject
                        {
                            ["waitMs"] = step.Editable ? step.WaitMs : 0,
                            ["waitIni"] = step.WaitIni
                        });
                    }
                    arr.Add(new JsonObject { ["id"] = flow.Id, ["steps"] = steps });
                }
                root["flows"] = arr;

                var text = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
                await Task.Run(() => File.WriteAllText(ConfigPath, text, new UTF8Encoding(false)));

                var reloaded = await CoreApi.RunAsync(() => CoreApi.AutoReload(out var detail)
                    ? detail
                    : "重载失败：" + detail);
                bool ok = !(reloaded?.StartsWith("重载失败", StringComparison.Ordinal) ?? true);
                _dirty = false;
                TbResult.Text = ok
                    ? "等待时间已保存并生效：" + ConfigPath
                    : "已写入文件，但引擎没能重载：" + reloaded;
                if (showResult && !ok) MessageBox.Show(TbResult.Text, "保存等待时间", MessageBoxButton.OK, MessageBoxImage.Warning);
                return ok;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                TbResult.Text = "保存失败：" + ex.Message;
                if (showResult) MessageBox.Show(TbResult.Text, "保存等待时间", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
            finally
            {
                BtnSave.IsEnabled = true;
                _busy = false;
            }
        }

        private async void BtnReset_Click(object sender, RoutedEventArgs e)
        {
            var answer = MessageBox.Show(
                "清空后所有流程回到内置等待时间（会删除 bin\\Engine\\config\\auto_flows.json）。继续？",
                "清空覆盖", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return;
            try
            {
                if (File.Exists(ConfigPath)) File.Delete(ConfigPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                MessageBox.Show("删除失败：" + ex.Message, "清空覆盖", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            await CoreApi.RunAsync(() => CoreApi.AutoReload(out _));
            await ReloadRowsAsync();
            TbResult.Text = "已回到内置等待时间。";
        }

        private async void BtnStart_Click(object sender, RoutedEventArgs e)
        {
            if (CbFlows.SelectedItem is not FlowItem flow) return;
            if (_dirty && !await SaveWaitsAsync(showResult: false)) return;
            var ok = await CoreApi.RunAsync(() => CoreApi.AutoStart(flow.Id, out var detail)
                ? ""
                : detail);
            TbResult.Text = string.IsNullOrEmpty(ok) ? $"已启动 {flow.Id}。" : "启动被拒：" + ok;
            await RefreshAsync();
        }

        private async void BtnStop_Click(object sender, RoutedEventArgs e)
        {
            CoreApi.AutoStop();
            TbResult.Text = "已请求停止，等收尾完成。";
            await RefreshAsync();
        }

        private async Task RefreshAsync()
        {
            var state = await CoreApi.RunAsync(CoreApi.AutoState);
            if (state is null) return;
            var phase = "";
            var step = 0;
            var stepCount = 0;
            var stepName = "";
            var runFlow = "";
            long elapsed = 0;
            if (state.Value.TryGetProperty("run", out var run) && run.ValueKind == JsonValueKind.Object)
            {
                phase = run.TryGetProperty("phase", out var p) ? p.GetString() ?? "" : "";
                runFlow = run.TryGetProperty("flowId", out var rf) ? rf.GetString() ?? "" : "";
                step = run.TryGetProperty("step", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt32() : 0;
                stepCount = run.TryGetProperty("stepCount", out var sc) && sc.ValueKind == JsonValueKind.Number ? sc.GetInt32() : 0;
                stepName = run.TryGetProperty("stepName", out var sn) ? sn.GetString() ?? "" : "";
                elapsed = run.TryGetProperty("elapsedMs", out var el) && el.ValueKind == JsonValueKind.Number ? (long)el.GetDouble() : 0;
            }

            var running = phase == "Running" || phase == "Stopping";
            BtnStart.IsEnabled = !running;
            BtnSave.IsEnabled = !running;
            BtnReset.IsEnabled = !running;
            TbProgress.Text = running
                ? $"{runFlow} 运行中  {step}/{stepCount}  {stepName}  已 {(elapsed / 1000.0):F1} s"
                : phase switch
                {
                    "Done" => $"{runFlow} 已完成（数据 CSV 已收尾；报告请到报告页手动生成）",
                    "Stopped" => $"{runFlow} 已停止",
                    "FatalStop" => $"{runFlow} 强制停止（收尾未完成，请人工确认设备状态）",
                    _ => "空闲"
                };
            if (!running && _dirty == false) { /* keep grid as is */ }
        }
    }
}
