// =============================================================================
// 分段判据（原 CoreBridge.cs 的“记录范围”部分，2026-12-14 拆出）
//
// 记录范围＝三个试验位置上的燃烧保温段，不是整条流程：
//   MAIN 第 5 步温度段、第 8 步热流段、第 11 步样品段，以及第 14/17 步回到
//   热流位/温度位后的燃烧保温段（同一位置的试验还没结束，仍要记）。
//   预热、切位置、等 DM0018 到位、开始/停止这些步骤一概不记。
//   校准子流程则是定位到位后的燃烧计时段（第 5 步）。
// 判据只看步骤自带的 Segment（非空＝试验段），不看流程名、不看步号、不看中文步骤名。
// =============================================================================
using WpfAppUI.Services;

namespace WpfAppUI.Interop
{
    internal sealed class SegmentTracker
    {
        /// <summary>关火/回原点后锁住，直到下一次 START_TEST。</summary>
        internal bool Closed { get; private set; }

        internal void OnRunStarted() => Closed = false;
        internal void Close() => Closed = true;

        /// <summary>当前是否落在试验段（步骤自己带段名才算）。</summary>
        internal static bool InSegment(TestFlowSnapshot flow) => flow.Segment is not null;

        /// <summary>这一次快照该不该往表里记行：在跑 + 未关火 + 流程处于 Running + 处在试验段。</summary>
        internal bool ShouldRecord(bool running, TestFlowSnapshot flow)
            => running && !Closed && flow.Phase == TestFlowPhase.Running && InSegment(flow);
    }
}
