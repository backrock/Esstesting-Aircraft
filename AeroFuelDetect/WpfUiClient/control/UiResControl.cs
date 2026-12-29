// =============================================================================
// UiResControl：代码里手搓界面元素（列表行、日志行、胶囊）时取主题令牌的唯一入口。
//
// 原来 PageReportList / PageRunList / PageStatus 各写了一份 BrushOr、两份 MonoFont，
// 语义完全一样：先按令牌键找，找不到用兜底色，避免一个主题键缺失就把整页画成白屏。
// 现在收成一处；Mono 还顺手缓存了 FontFamily —— 原来每建一行都 new 一个，表格重扫时
// 是成百上千个对象。
// =============================================================================
using System.Windows;
using System.Windows.Media;

namespace WpfAppUI.Control
{
    internal static class UiResControl
    {
        private static FontFamily? _mono;

        /// <summary>令牌取色；缺键时返回兜底色（不抛异常、不白屏）。</summary>
        public static Brush Brush(string key, Color fallback)
            => Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);

        /// <summary>已备好兜底画刷的版本（兜底不是新建 SolidColorBrush 时用这个，免得白造对象）。</summary>
        public static Brush Brush(string key, Brush fallback)
            => Application.Current?.TryFindResource(key) as Brush ?? fallback;

        /// <summary>不关心兜底长相时的版本：主题没加载就退灰，不崩。</summary>
        public static Brush Brush(string key) => Brush(key, Brushes.Gray);

        /// <summary>等宽字体：读主题令牌 Font.Mono.Family，缺键时退到 Consolas + 雅黑。</summary>
        public static FontFamily Mono
            => _mono ??= Application.Current?.TryFindResource("Font.Mono.Family") as FontFamily
                         ?? new FontFamily("Consolas, Microsoft YaHei UI");
    }
}
