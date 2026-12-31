// =============================================================================
// ExpHeadService：把 UiExpHeadControl（试验页头卡）接到当前试验的实时数据上
//
//   页头卡本身是纯视图控件：只吃依赖属性、点击只抛 TabClicked，不读任何业务状态。
//   接线的事放这里，三页（信息 / 定位 / 运行）共用一份，页面里只写两行：
//       _head = ExpHeadService.Attach(ExpHead, _item, "info");
//       ExpHead.TabClicked += (_, tab) => ExpHeadService.Navigate(this, tab, _item, "PageBasicInfo");
//
//   填的值全部只读，不改任何业务状态：
//     样品号   ← AppHost.BasicInfo.SampleName（基本信息页手填的那个）
//     （页头不再显示 item 的类型标签：item 是旧工程多套样品分组名，与样品名称重复，2026-12-24 去掉）
//     副标题   ← 检测依据 · 检测日期（没填时给一句提示）
//     状态     ← Engine.IsBusy（运行中 / 待机）
//     已用时 / 剩余 ← Status.ElapsedText / RemainingText（与状态栏同一口径）
//
//   已用时每秒在变、状态会随流程开始/结束变，所以挂一个 1.5 s 的 DispatcherTimer
//   轮询刷新（值没变时依赖属性 Set 会自动跳过，不重绘）。页面 Unloaded 时 Dispose。
// =============================================================================
using System;
using System.Collections.Generic;
using System.Windows.Controls;

using WpfAppUI.Localization;
using WpfAppUI.Navigation;

using WpfAppUI.Model;
namespace WpfAppUI.Control
{
    public sealed class ExpHeadService : IDisposable
    {
        private readonly UiExpHeadControl _head;
        private readonly string _item;
        private readonly EventHandler _onLangChange;
        private IDisposable? _tick;

        private ExpHeadService(UiExpHeadControl head, string item)
        {
            _head = head;
            _item = item;
            _onLangChange = (_, _) => Refresh();
        }

        /// <summary>接上页头卡：填初值、亮当前页签、开始轮询与语言订阅。</summary>
        public static ExpHeadService Attach(UiExpHeadControl head, string item, string activeTab)
        {
            var binder = new ExpHeadService(head, item);
            head.ActiveTab = activeTab;
            binder.Refresh();
            // 1 秒心跳走全局 TickService：样品名称等是操作员刚填的值，页头要尽快跟上（值不变时 Set 自动跳过，不重绘）。
            binder._tick = Services.TickService.Current.Subscribe(binder.Refresh);
            Lang.Changed += binder._onLangChange;
            return binder;
        }

        public void Dispose()
        {
            Lang.Changed -= _onLangChange;
            _tick?.Dispose();
            _tick = null;
        }

        private void Refresh()
        {
            var host = AppHost.Current;
            if (host is null) return;

            var basic = host.BasicInfo;
            var status = host.Status;

            var name = (basic.SampleName ?? "").Trim();
            _head.SampleNo = name.Length == 0
                ? Lang.Pick("（未填样品名称）", "(sample name empty)")
                : name;

            // 副标题：检测依据 · 检测日期（两项都没填就提示去信息页填）。
            var parts = new List<string>(2);
            var basis = (basic.TestBasis ?? "").Trim();
            if (basis.Length > 0) parts.Add(basis);
            var date = (basic.TestDate ?? "").Trim();
            if (date.Length > 0) parts.Add(date);
            _head.SubTitle = parts.Count == 0
                ? Lang.Pick("基本信息未填（在“基本信息”页补）", "Basic info empty (fill it on the Info page)")
                : string.Join(" · ", parts);

            var running = host.Engine.IsBusy;
            _head.StateText = running ? Lang.Pick("运行中", "Running") : Lang.Pick("待机", "Idle");
            _head.StateKind = running ? "ok" : "none";

            _head.Elapsed = status.ElapsedText;
            _head.Remain = status.RemainingText;
        }

        // ---------------- 页签 → 路由 ----------------

        /// <summary>页签对应的路由（结果页已在批 2-B-4 接入）。</summary>
        public static string ViewOfTab(string tab) => tab switch
        {
            "info" => "PageBasicInfo",
            "loc" => "PageLocation",
            "run" => "PageSampleRun",
            "result" => "PageResult",
            _ => ""
        };

        /// <summary>点页头页签：切到本组对应页；点自己这页不动；结果页还没做只提示。</summary>
        public static void Navigate(Page from, string tab, string item, string selfView, string? runId = null)
        {
            var view = ViewOfTab(tab);
            if (string.IsNullOrEmpty(view))
            {
                var msg = Lang.Pick("结果页还没改造好（下一批接入）。", "Result page is not built yet (next batch).");
                AppHost.Current.Status.AppendLog(msg);
                AppHost.Current.Nav.Host?.ShowMessage(msg);
                return;
            }
            if (string.Equals(view, selfView, StringComparison.Ordinal)) return;
            // 试验进行中不给进结果页（用户 2026-12-30 口径）：结果页是按试验实例取数的，
            // 本轮还在跑的时候进去看到的是半轮数或上一轮的数，容易误判；
            // 页头「结果」页签是进结果页的公共入口，在这里拦一道，等 IsBusy 落下（停止/结束）才放行。
            if (string.Equals(view, "PageResult", StringComparison.Ordinal) && AppHost.Current.Engine.IsBusy)
            {
                var busyText = Lang.Pick("试验运行中不能查看结果，等试验停止结束后再进。",
                                         "Result page is locked while a test is running.");
                AppHost.Current.Status.AppendLog(busyText);
                AppHost.Current.Nav.Host?.ShowMessage(busyText);
                return;
            }
            var query = "item=" + item + (string.IsNullOrEmpty(runId) ? "" : "&run=" + runId);
            AppHost.Current.Nav.Go(from, view, query);
        }
    }
}