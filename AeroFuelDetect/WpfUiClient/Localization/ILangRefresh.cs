namespace WpfAppUI.Localization
{
    /// <summary>
    /// 语言切换后需要“重算代码生成文本”的页面/控件实现这个接口。
    /// Lang.Apply 只翻 XAML 字面量（TextBlock.Text / Content / Header ...），
    /// 由代码拼出来、或来自 ViewModel 属性的文字它管不到，必须在这里重刷。
    /// </summary>
    public interface ILangRefresh
    {
        void RefreshLang();
    }
}
