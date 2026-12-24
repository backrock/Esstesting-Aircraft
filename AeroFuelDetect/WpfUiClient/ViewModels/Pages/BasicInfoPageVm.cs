// =============================================================================
// BasicInfoPageVm：只给“基本信息”页（PageBasicInfo）用的两个只读引用。
//
//   为什么要有这层：1B 一页要同时绑两块内容 —— 十项测试基本信息（Env.BasicInfo）
//   和九个试验边界条件（AppHost.Current.Cond.BC1..BC9）。原来 1B 的 DataContext
//   直接就是 EnvironmentViewModel，没有 Cond 这一支；这里不做转发层，只挂两个
//   引用，避免为了一个页面把 EnvironmentViewModel 塞进来一堆无关字段。
//
//   数据本身仍只有一份：BasicInfo 就是 AppHost.Current.Env.BasicInfo 那个对象，
//   Cond 就是 AppHost.Current.Cond 那个对象，和样品测试 / 两页校准共用同一个实例，
//   所以这里改了值，别的页刷新后看到的就是新值。
// =============================================================================

namespace WpfAppUI.ViewModels.Pages
{
    public sealed class BasicInfoPageVm
    {
        public BasicInfo BasicInfo { get; }
        public ConditionsViewModel Cond { get; }

        public BasicInfoPageVm(BasicInfo basicInfo, ConditionsViewModel cond)
        {
            BasicInfo = basicInfo;
            Cond = cond;
        }
    }
}
