# WpfAppUI 完整实现说明

> 实现现状（2026-11-27）：上述三条业务页已接线到 `CommonLib.dll` → `CppService.exe`，并新增曲线页 `Views/PageTrend.xaml`（压力/温度/流量，量程与时间窗可配）。实际通信走 `IpcBusInterop` 直连命名管道 `msgbus`，`Interop/PluginInterop.cs` 的 `IPlugin/IBroadcast` 抽象保留但未启用。细节见上级目录 `Doc/实现说明-CppService与WPF.md`。

> 
> 需求要点

1. 复刻原反编译 C# WinForms 全部窗体业务页面：`AForm4`、`Form1D`、`Form1C`；
2. **全部使用 WPF 原生标准控件，无第三方自定义控件**；两套主题 Light / Dark，`ThemeHelper.ApplyTheme()`切换；
3. MVVM 模式；**没有任何串口、没有 IO 文件操作**；全部指令 / 数据通过 CommonLib C# 互操作插件接口与 `ManagerSvc` 通信；
4. UI 布局重新整理美化对齐，不照搬老 VB 丑陋布局，但**业务控件、业务字段、按钮功能 100% 对齐老系统**；
5. 项目结构：
WpfAppUI/
├─App.xaml / App.xaml.cs
├─ThemeHelper.cs
├─Themes/
│   ├─LightTheme.xaml
│   └─DarkTheme.xaml
├─MainWindow.xaml / MainWindow.xaml.cs
├─ViewModels/
│   └─MainViewModel.cs
├─Views/
│   ├─PageStatus.xaml        //原AForm4
│   ├─PageStatus.xaml.cs
│   ├─PageOperation.xaml     //原Form1D
│   ├─PageOperation.xaml.cs
│   ├─PageLocation.xaml      //原Form1C
│   └─PageLocation.xaml.cs
└─Interop/
    └─PluginInterop.cs

