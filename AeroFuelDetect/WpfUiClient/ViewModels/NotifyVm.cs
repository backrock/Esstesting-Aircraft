using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace WpfAppUI.ViewModels
{
    /// <summary>
    /// 所有 VM / 数据模型的公共基类：Set 只在值真的变了才发通知。
    /// 每个对象只管自己的状态，互相之间不转发、不聚合。
    /// </summary>
    public abstract class NotifyVm : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        protected void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        /// <summary>
        /// 整批值被外部改过（例如 ini 载入）：按“全部属性都变了”刷新一次绑定，
        /// 免得每个模型自己维护一张属性名清单。
        /// </summary>
        public void RaiseAll() => OnPropertyChanged(string.Empty);

        protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
        {
            if (Equals(field, value)) return false;
            field = value;
            OnPropertyChanged(name);
            return true;
        }
    }
}
